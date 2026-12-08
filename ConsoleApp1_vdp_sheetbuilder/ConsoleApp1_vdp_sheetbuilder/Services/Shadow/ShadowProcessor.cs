using System.Text.RegularExpressions;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using Microsoft.Extensions.Options;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Shadow;

/// <summary>
/// Runs one Shadow job at a time, outside the request path: finds the CSV (the one the operator chose, else a unique
/// match on Cerm), snapshots it privately, verifies the staged PDF in Rolls mode and publishes the advisory result.
/// An unreachable Cerm share is retried with a growing delay; everything else ends the job (Completed, Skipped or
/// Failed). Nothing here touches the job's own record or download.
/// </summary>
public sealed class ShadowProcessor
{
    private static readonly Regex CermOrder = new(@"^(?:[A-Z]-?)?[0-9]{5,8}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly ShadowSpool _spool;
    private readonly VerificationOptions _verification;
    private readonly ShadowOptions _options;
    private readonly IPageInspectorFactory _inspectors;
    private readonly CermJobIndex _index;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ShadowProcessor> _logger;
    private readonly TimeProvider _clock;

    public ShadowProcessor(ShadowSpool spool, IOptions<VerificationOptions> verification, IOptions<ShadowOptions> options,
        IPageInspectorFactory inspectors, CermJobIndex index, IServiceScopeFactory scopes, ILogger<ShadowProcessor> logger,
        TimeProvider? clock = null)
    {
        _spool = spool;
        _verification = verification.Value;
        _options = options.Value;
        _inspectors = inspectors;
        _index = index;
        _scopes = scopes;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private sealed class TransientException : Exception
    {
        public TransientException(string reason, string message) : base(message) => Reason = reason;
        public string Reason { get; }
    }

    /// <summary>Processes the next ready job. False when there was none.</summary>
    public async Task<bool> ProcessOnceAsync(CancellationToken ct)
    {
        var claim = _spool.TryClaimNext();
        if (claim is null) return false;
        var m = claim.Manifest;
        try
        {
            // Off the caller's thread: RunAsync is synchronous share I/O and PDF work (it must never hold up
            // host startup or a request thread).
            var result = await Task.Run(() => RunAsync(m, ct), ct);
            if (!_spool.Publish(claim, result))
                _logger.LogWarning("Shadow job {JobId}: claim expired before publishing; a newer attempt owns it", m.JobId);
            else
                _logger.LogInformation("Shadow job {JobId}: {Status} {Outcome} {Reason}", m.JobId, result.Status, result.Outcome, result.ReasonCode);
        }
        catch (TransientException ex)
        {
            if (m.Attempts + 1 >= _options.MaxAttempts)
            {
                _spool.Publish(claim, ShadowResult.Failed(m with { Attempts = m.Attempts + 1 }, ex.Reason, ex.Message, _clock.GetUtcNow()));
                _logger.LogWarning("Shadow job {JobId}: {Reason} after {Attempts} attempts", m.JobId, ex.Reason, m.Attempts + 1);
            }
            else
            {
                var delay = TimeSpan.FromSeconds(Math.Max(0, _options.RetryDelaySeconds) * Math.Pow(2, m.Attempts));
                _spool.Requeue(claim, delay, ex.Reason);
                _logger.LogInformation("Shadow job {JobId}: {Reason}, retry in {Delay}", m.JobId, ex.Reason, delay);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _spool.Requeue(claim, TimeSpan.Zero, "cancelled"); // shutting down: resume after restart
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Shadow job {JobId}: verification could not run", m.JobId);
            _spool.Publish(claim, ShadowResult.Failed(m, "verifier-error", ex.Message, _clock.GetUtcNow()));
        }
        return true;
    }

    private async Task<ShadowResult> RunAsync(ShadowManifest m, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var pdf = _spool.InputPdf(m.JobId);
        if (!File.Exists(pdf)) return ShadowResult.Failed(m, "input-missing", "The staged PDF is gone.", now);

        var root = _verification.CermRoot;
        string csv;
        if (m.CsvPath is { } chosen)
        {
            if (!Directory.Exists(root)) throw new TransientException("cerm-unavailable", $"Cerm folder not available: {root}");
            if (CermBrowser.ResolveCsvPath(root, chosen) is not { } resolved)
                return ShadowResult.Skipped(m, "csv-invalid", "The chosen CSV is not a .csv inside the Cerm folder.", now);
            if (!File.Exists(resolved)) return ShadowResult.Skipped(m, "csv-missing", "The chosen CSV no longer exists.", now);
            csv = resolved;
        }
        else
        {
            var lookup = await Task.Run(() => CsvLocator.Locate(m.FileName, _verification, _index, ct), ct);
            if (lookup.Status == "found" && lookup.CsvPath is { } found && CermBrowser.ResolveCsvPath(root, found) is { } inRoot)
                csv = inRoot;
            else if (lookup.Status == "ambiguous")
                return ShadowResult.Skipped(m, "csv-ambiguous", lookup.Message, now);
            else if (CsvLocator.IsUnavailable(lookup))
                throw new TransientException("cerm-unavailable", lookup.Message);
            else
                return ShadowResult.Skipped(m, "csv-not-found", lookup.Message, now);
        }

        // Verify a private snapshot: the share may change while the job runs.
        var snapshot = _spool.InputCsv(m.JobId);
        File.Copy(csv, snapshot, overwrite: true);
        var relative = Path.GetRelativePath(root, csv).Replace('\\', '/');

        VerificationReport Ended(VerificationOutcome outcome, string headline, string? reason = null) =>
            new VerificationReport(outcome, headline, VerificationMode.Rolls, 0, 0, 0, Array.Empty<LaneFinding>(),
                Array.Empty<RowProblem>()) { NotCheckedReason = reason, CsvPath = relative };

        CsvReadResult read;
        try
        {
            read = VerificationCsv.Read(snapshot,
                includeDfNaarCsvData: _options.DfNaarCsvEnabled && m.Policy == VerificationPolicy.Shadow);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return ShadowResult.Completed(m, Ended(VerificationOutcome.Blocked, $"CSV could not be read: {e.Message}"), _clock.GetUtcNow());
        }
        if (read.DfNaarCsv is { } dfNaarCsv)
        {
            ct.ThrowIfCancellationRequested();
            using var pages = _inspectors.Open(pdf);
            var advisory = DfNaarCsvVerifier.Verify(dfNaarCsv, pages, OrderNumberFrom(relative), _verification, ct)
                with { CsvPath = relative };
            return ShadowResult.Completed(m, advisory, _clock.GetUtcNow());
        }
        if (read.Csv is null)
            return ShadowResult.Completed(m, Ended(VerificationOutcome.NotChecked, read.Headline!, read.ReasonCode), _clock.GetUtcNow());

        IReadOnlyCollection<FixedBarcodeApproval> approvals;
        try
        {
            using var scope = _scopes.CreateScope();
            approvals = await scope.ServiceProvider.GetRequiredService<IJobVerificationStore>()
                .GetApprovalsAsync(CermScope.For(root, csv, m.JobId));
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Shadow job {JobId}: fixed-barcode approvals unreadable; verifying without", m.JobId);
            approvals = Array.Empty<FixedBarcodeApproval>();
        }

        ct.ThrowIfCancellationRequested();
        var report = CsvVerifier.Verify(read.Csv, () => _inspectors.Open(pdf), VerificationMode.Rolls, _verification,
            maxDegreeOfParallelism: 1, approvals: approvals) with { CsvPath = relative };
        return ShadowResult.Completed(m, report, _clock.GetUtcNow());
    }

    private static string? OrderNumberFrom(string csvPath)
    {
        var segments = csvPath.Split('/');
        if (segments.Length != 5 || !segments[3].Equals("csv", StringComparison.OrdinalIgnoreCase))
            return null;
        var number = segments[2].Split('_', 2)[0];
        return CermOrder.IsMatch(number) ? number : null;
    }
}

/// <summary>The Shadow background loop: one job at a time, expired claims back to the queue, hourly cleanup.</summary>
public sealed class ShadowWorker : BackgroundService
{
    private readonly ShadowProcessor _processor;
    private readonly ShadowSpool _spool;
    private readonly ShadowOptions _options;
    private readonly ILogger<ShadowWorker> _logger;

    public ShadowWorker(ShadowProcessor processor, ShadowSpool spool, IOptions<ShadowOptions> options, ILogger<ShadowWorker> logger)
    {
        _processor = processor;
        _spool = spool;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Hosted services start before the web server and run ExecuteAsync synchronously until its first await:
        // yield first, so queued work left by the previous run never delays startup.
        await Task.Yield();
        if (!_options.WorkerEnabled)
        {
            _logger.LogInformation("Shadow worker paused (Shadow:WorkerEnabled=false)");
            return;
        }
        var nextCleanup = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _spool.ReclaimExpired();
                while (!stoppingToken.IsCancellationRequested && await _processor.ProcessOnceAsync(stoppingToken)) { }
                if (DateTimeOffset.UtcNow >= nextCleanup)
                {
                    _spool.Cleanup();
                    nextCleanup = DateTimeOffset.UtcNow.AddHours(1);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Shadow worker loop error");
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.PollSeconds)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
