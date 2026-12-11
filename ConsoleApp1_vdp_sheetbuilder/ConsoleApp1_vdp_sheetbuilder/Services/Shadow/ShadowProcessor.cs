using System.Text.RegularExpressions;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using Microsoft.Extensions.Options;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Shadow;

/// <summary>
/// Runs one Shadow job at a time, outside the request path: finds the CSV (the one the operator chose; else the one
/// the upload screen located, or a match on Cerm, confirmed by content (R4)), snapshots it privately, verifies the staged PDF in Rolls mode and publishes the advisory result.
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
        string Rel(string full) => Path.GetRelativePath(root, full).Replace('\\', '/');

        string csv;
        CsvChoice choice;
        var unconfirmed = false;                 // picked by name or folder, R4 unavailable: a Blocked is downgraded
        ContentSample? mismatch = null;          // R4 rejected the name pick: D1 when the full check could use the CSV
        string? uploaded = null;                 // the CSV sent with the upload, resolved inside the Cerm root
        if (m.CsvPath is { } chosen)
        {
            if (!Directory.Exists(root)) throw new TransientException("cerm-unavailable", $"Cerm folder not available: {root}");
            if (CermBrowser.ResolveCsvPath(root, chosen) is not { } resolved)
                return ShadowResult.Skipped(m, "csv-invalid", "The chosen CSV is not a .csv inside the Cerm folder.", now);
            if (!File.Exists(resolved)) return ShadowResult.Skipped(m, "csv-missing", "The chosen CSV no longer exists.", now);
            uploaded = resolved;
        }

        if (uploaded is not null && CsvSources.Normalize(m.CsvSource) == CsvSources.Operator)
        {
            // The operator's own choice (at upload or on a recheck): verified as given, no content check.
            csv = uploaded;
            var rel = Rel(uploaded);
            choice = new CsvChoice("operator",
                new[] { new CsvCandidate(rel, 0, CsvNameTokens.ParseCsv(Path.GetFileName(rel)).Run) },
                Array.Empty<ContentSample>(), null, null);
        }
        else
        {
            var lookup = await Task.Run(() => CsvLocator.Locate(m.FileName, _verification, _index, ct), ct);
            var located = lookup.Status == "found" && lookup.CsvPath is { } found ? CermBrowser.ResolveCsvPath(root, found) : null;
            string? namePick;
            string lookupChosenBy;
            if (uploaded is not null)
            {
                // The upload screen located this CSV by name: it is the name pick, whatever Locate says now; the
                // scored list (for R4 and the report) comes from Locate, with the pick first.
                namePick = uploaded;
                lookupChosenBy = located == uploaded ? lookup.ChosenBy ?? "name" : "name";
                var uploadedRel = Rel(uploaded);
                var pick = lookup.Scored.FirstOrDefault(c => c.Path == uploadedRel)
                           ?? new CsvCandidate(uploadedRel, 0, CsvNameTokens.ParseCsv(Path.GetFileName(uploadedRel)).Run);
                lookup = lookup with { Scored = lookup.Scored.Where(c => c.Path != uploadedRel).Prepend(pick).ToList() };
            }
            else
            {
                namePick = located;
                if (namePick is null && lookup.Status != "ambiguous")
                {
                    if (CsvLocator.IsUnavailable(lookup)) throw new TransientException("cerm-unavailable", lookup.Message);
                    return ShadowResult.Skipped(m, "csv-not-found", lookup.Message, now);
                }
                lookupChosenBy = lookup.ChosenBy ?? "name";
            }

            // df_naar_csv CSVs stay on their own advisory path: R4 was not tuned on their per-roll markers.
            var skipContent = !_verification.ContentPickEnabled
                              || (namePick is not null
                                  ? IsDfNaarCsv(namePick)
                                  : lookup.Scored.Count > 0 && lookup.Scored.All(c =>
                                      CermBrowser.ResolveCsvPath(root, c.Path) is { } full && IsDfNaarCsv(full)));
            if (skipContent)
            {
                if (namePick is null) return ShadowResult.Skipped(m, "csv-ambiguous", lookup.Message, now);
                csv = namePick;
                choice = new CsvChoice(lookupChosenBy, lookup.Scored, Array.Empty<ContentSample>(), null, null);
            }
            else
            {
                // R4 candidates: the name pick first, then the other scored CSVs; only paths inside the Cerm root.
                var candidates = new List<(string RelativePath, string AbsolutePath)>();
                if (namePick is not null) candidates.Add((Rel(namePick), namePick));
                foreach (var c in lookup.Scored)
                    if (CermBrowser.ResolveCsvPath(root, c.Path) is { } full && candidates.All(x => x.AbsolutePath != full))
                        candidates.Add((Rel(full), full));

                ct.ThrowIfCancellationRequested();
                var content = MatchContent(m, pdf, candidates, ct);
                var pickRel = namePick is null ? null : Rel(namePick);
                CsvChoice Choice(string by, string? pointedTo = null) =>
                    new(by, lookup.Scored, content.Samples, pointedTo, null);
                string Listed(IEnumerable<string> paths) => string.Join(", ", paths);

                switch (content.Verdict)
                {
                    case ContentVerdict.Confirmed when candidates.FirstOrDefault(c => c.RelativePath == content.CsvPath) is { AbsolutePath: not null } hit:
                        csv = hit.AbsolutePath;
                        choice = hit.RelativePath == pickRel ? Choice("name+content") : Choice("content", pickRel);
                        break;
                    case ContentVerdict.Ambiguous when namePick is not null
                                                       && content.Samples.FirstOrDefault(x => x.CsvPath == pickRel) is { } own
                                                       && Passes(own):
                        // The name pick holds the PDF's content; a sibling that does too does not make it wrong.
                        csv = namePick;
                        choice = Choice("name+content");
                        break;
                    case ContentVerdict.Ambiguous:
                        return ShadowResult.Skipped(m, "csv-ambiguous",
                            "Several candidate CSVs match this PDF: " +
                            Listed(content.Samples.Where(Passes).Select(x => x.CsvPath)) + ".", now);
                    case ContentVerdict.Combined:
                    {
                        var runs = Listed(content.Samples.Where(x => x.PagesMatched.Count > 0).Select(x => x.CsvPath));
                        return ShadowResult.Completed(m, Ended(VerificationOutcome.NotChecked,
                                $"Not checked: this PDF holds several runs ({runs})", NotCheckedReasons.CombinedPdf, null)
                            with { CsvChoice = Choice("content") }, _clock.GetUtcNow());
                    }
                    case ContentVerdict.Mismatch when namePick is not null
                                                      && content.Samples.FirstOrDefault(x => x.CsvPath == pickRel) is { } picked:
                        csv = namePick;
                        choice = Choice(lookupChosenBy);
                        mismatch = picked;
                        break;
                    case ContentVerdict.Mismatch when namePick is null:
                        return ShadowResult.Skipped(m, "csv-not-found",
                            $"None of the {content.Samples.Count} candidate CSVs matches this PDF. " +
                            $"Candidates: {Listed(content.Samples.Select(x => x.CsvPath))}.", now);
                    default:
                        // Unavailable (or a verdict without usable evidence on the pick): the name pick is verified
                        // unconfirmed; without one, nothing can be chosen.
                        if (namePick is null) return ShadowResult.Skipped(m, "csv-ambiguous", lookup.Message, now);
                        csv = namePick;
                        choice = Choice(lookupChosenBy);
                        unconfirmed = true;
                        break;
                }
            }
        }

        // Verify a private snapshot: the share may change while the job runs.
        var snapshot = _spool.InputCsv(m.JobId);
        File.Copy(csv, snapshot, overwrite: true);
        var relative = Rel(csv);

        // Every report carries the choice; a Blocked on an unconfirmed pick is downgraded (safety rule).
        ShadowResult Done(VerificationReport report)
        {
            report = report with { CsvChoice = choice };
            if (unconfirmed && report.Outcome == VerificationOutcome.Blocked)
                report = report with
                {
                    Outcome = VerificationOutcome.NotChecked,
                    Headline = $"Not checked: the CSV picked by {choice.ChosenBy} could not be confirmed by its content",
                    NotCheckedReason = NotCheckedReasons.CsvUnconfirmed,
                    Notes = report.Notes.Append(report.Headline).ToList(),
                    OutcomeIfFixedConfirmed = null,
                    HeadlineIfFixedConfirmed = null,
                    HeadlineWithoutFixed = null,
                };
            return ShadowResult.Completed(m, report, _clock.GetUtcNow());
        }

        CsvReadResult? read = null;
        Exception? unreadable = null;
        try
        {
            read = VerificationCsv.Read(snapshot,
                includeDfNaarCsvData: _options.DfNaarCsvEnabled && m.Policy == VerificationPolicy.Shadow);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            unreadable = e;
        }

        if (mismatch is { } sample)
        {
            if (read?.Csv is not null)
            {
                // D1: the full check is not run on a CSV the content rejected.
                var message = CsvChoiceMessages.Mismatch(choice, sample, m.FileName);
                choice = choice with { OperatorMessage = message };
                return Done(Ended(VerificationOutcome.Blocked, CsvChoiceMessages.MismatchWhat, null, relative)
                    with { BlockReason = BlockReasons.CsvContentMismatch });
            }
            // A CSV the full check cannot use (unreadable, unrecognised or df_naar_csv layout) never gets the D1
            // block: it keeps the result it would have had, with the content evidence as a note.
            var note = $"Content check did not match the picked CSV ({sample.Matched} of {sample.Sampled} sampled values).";
            var result = unreadable is not null
                ? Ended(VerificationOutcome.Blocked, $"CSV could not be read: {unreadable.Message}", null, relative)
                : DfNaarCsvOrNotChecked(read!, relative);
            return Done(result with { Notes = result.Notes.Append(note).ToList() });
        }

        if (unreadable is not null)
            return Done(Ended(VerificationOutcome.Blocked, $"CSV could not be read: {unreadable.Message}", null, relative));
        if (read!.Csv is null)
            return Done(DfNaarCsvOrNotChecked(read, relative));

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
        return Done(report);

        VerificationReport DfNaarCsvOrNotChecked(CsvReadResult r, string csvPath)
        {
            if (r.DfNaarCsv is { } dfNaarCsv)
            {
                ct.ThrowIfCancellationRequested();
                using var pages = _inspectors.Open(pdf);
                return DfNaarCsvVerifier.Verify(dfNaarCsv, pages, OrderNumberFrom(csvPath), _verification, ct)
                    with { CsvPath = csvPath };
            }
            return Ended(VerificationOutcome.NotChecked, r.Headline!, r.ReasonCode, csvPath);
        }
    }

    private static VerificationReport Ended(VerificationOutcome outcome, string headline, string? reason, string? csvPath) =>
        new(outcome, headline, VerificationMode.Rolls, 0, 0, 0, Array.Empty<LaneFinding>(), Array.Empty<RowProblem>())
        { NotCheckedReason = reason, CsvPath = csvPath };

    /// <summary>True when the CSV reads as df_naar_csv layout; an unreadable CSV is not (R4 and the full check decide).</summary>
    private static bool IsDfNaarCsv(string path)
    {
        try
        {
            return VerificationCsv.Read(path).Layout == CsvLayout.DfNaarCsv;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool Passes(ContentSample s) => s.Sampled > 0 && (double)s.Matched / s.Sampled >= _verification.ContentMatchThreshold;

    /// <summary>
    /// R4 on the staged PDF. Any failure other than cancellation (the PDF cannot be opened or read, a candidate CSV
    /// throws while loading) counts as Unavailable: the content check is advisory evidence, never a reason to fail.
    /// </summary>
    private ContentMatchResult MatchContent(ShadowManifest m, string pdf,
        IReadOnlyList<(string RelativePath, string AbsolutePath)> candidates, CancellationToken ct)
    {
        var unavailable = new ContentMatchResult(ContentVerdict.Unavailable, null, Array.Empty<ContentSample>());
        if (candidates.Count == 0) return unavailable;
        try
        {
            using var pages = _inspectors.Open(pdf);
            return CsvContentMatcher.Match(pages, candidates, _verification, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Shadow job {JobId}: content check unavailable", m.JobId);
            return unavailable;
        }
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
