using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Shadow;

/// <summary>Settings of the Shadow verification (config section "Shadow").</summary>
public class ShadowOptions
{
    /// <summary>Token the read API requires in X-Shadow-Token. Empty: the API refuses every request.</summary>
    public string ApiToken { get; set; } = string.Empty;
    /// <summary>False pauses the background worker (tests drive <see cref="ShadowProcessor"/> themselves).</summary>
    public bool WorkerEnabled { get; set; } = true;
    /// <summary>Opt in to the advisory df_naar_csv roll checks in the Shadow worker.</summary>
    public bool DfNaarCsvEnabled { get; set; }
    public int PollSeconds { get; set; } = 5;
    /// <summary>A claim older than this is taken to belong to a crashed worker and is put back in the queue.</summary>
    public int LeaseMinutes { get; set; } = 30;
    /// <summary>Attempts for a job whose CSV lookup hits an unreachable Cerm share, then Failed.</summary>
    public int MaxAttempts { get; set; } = 3;
    /// <summary>First retry delay; it doubles per attempt.</summary>
    public int RetryDelaySeconds { get; set; } = 60;
    /// <summary>Jobs waiting or running at most; beyond this new jobs are Skipped (spool-full).</summary>
    public int MaxQueued { get; set; } = 50;
    public int RetentionDays { get; set; } = 14;
    /// <summary>A job that ended in csv-content-mismatch keeps its input PDF this long, so an operator can recheck it.</summary>
    public int KeepMismatchInputHours { get; set; } = 72;
}

public enum ShadowStageResult { Staged, SpoolFull, Failed }

/// <summary>Who chose the CSV sent with an upload (form field csvSource).</summary>
public static class CsvSources
{
    /// <summary>The upload screen located the CSV itself (by name): Shadow treats it as a name pick.</summary>
    public const string Lookup = "lookup";
    /// <summary>The operator picked the CSV; also the value for a missing or unknown source.</summary>
    public const string Operator = "operator";

    public static string Normalize(string? source) =>
        string.Equals(source?.Trim(), Lookup, StringComparison.OrdinalIgnoreCase) ? Lookup : Operator;
}

/// <summary>A queued job: the input staged at imposition and what is known about its CSV.</summary>
public sealed record ShadowManifest(
    string JobId, string FileName, string? CsvPath, VerificationPolicy Policy, DateTimeOffset CreatedAt,
    int Attempts = 0, DateTimeOffset? NotBefore = null, string? ClaimToken = null, DateTimeOffset? ClaimedAt = null,
    string? LastReason = null)
{
    /// <summary>
    /// Who chose <see cref="CsvPath"/> (<see cref="CsvSources"/>). Null (manifests written before this field) and
    /// unknown values mean operator.
    /// </summary>
    public string? CsvSource { get; init; }
}

/// <summary>A worker's hold on one job; only the holder of the current token can publish its result.</summary>
public sealed record ShadowClaim(ShadowManifest Manifest);

/// <summary>The terminal record of a Shadow job. Status: Completed (with an advisory outcome), Skipped or Failed.</summary>
public sealed record ShadowResult(
    string JobId, string FileName, string Status, string? Outcome, string? Headline, string? ReasonCode, string? Message,
    string? CsvPath, DateTimeOffset CreatedAt, DateTimeOffset FinishedAt, int Attempts, string? ReportJson)
{
    public static ShadowResult Completed(ShadowManifest m, VerificationReport report, DateTimeOffset now) =>
        new(m.JobId, m.FileName, "Completed", report.Outcome.ToString(), report.Headline,
            report.NotCheckedReason ?? report.BlockReason, null,
            report.CsvPath, m.CreatedAt, now, m.Attempts, JobVerificationStore.WriteReport(report));

    public static ShadowResult Skipped(ShadowManifest m, string reason, string message, DateTimeOffset now) =>
        new(m.JobId, m.FileName, "Skipped", null, null, reason, message, null, m.CreatedAt, now, m.Attempts, null);

    public static ShadowResult Failed(ShadowManifest m, string reason, string message, DateTimeOffset now) =>
        new(m.JobId, m.FileName, "Failed", null, null, reason, message, null, m.CreatedAt, now, m.Attempts, null);
}

/// <summary>A job as the read API lists it (no source files, no CSV values).</summary>
public sealed record ShadowEntry(
    string JobId, string FileName, string Status, string? Outcome, bool WouldBlock, string? Headline, string? ReasonCode,
    string? Message, string? CsvPath, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt, int Attempts);

/// <summary>
/// Durable filesystem queue of Shadow jobs under one folder (on the job-storage filesystem, so staging is a move):
/// queue/ (ready manifests), running/ (claimed), results/ (terminal records), inputs/ (staged PDFs and CSV snapshots).
/// Every state change is a write to a temporary file followed by a rename, so a reader never sees half a record and
/// a crash leaves either the old or the new state. Claims are a rename from queue/ to running/: only one worker wins.
/// </summary>
public sealed class ShadowSpool
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ShadowOptions _options;
    private readonly TimeProvider _clock;

    public ShadowSpool(string root, ShadowOptions options, TimeProvider? clock = null)
    {
        Root = Path.GetFullPath(root);
        _options = options;
        _clock = clock ?? TimeProvider.System;
    }

    public string Root { get; }
    private string Queue => Path.Combine(Root, "queue");
    private string Running => Path.Combine(Root, "running");
    private string Results => Path.Combine(Root, "results");
    private string Inputs => Path.Combine(Root, "inputs");

    public string InputPdf(string jobId) => Path.Combine(Inputs, Safe(jobId) + ".pdf");
    public string InputCsv(string jobId) => Path.Combine(Inputs, Safe(jobId) + ".csv");
    private string QueueFile(string jobId) => Path.Combine(Queue, Safe(jobId) + ".json");
    private string RunningFile(string jobId) => Path.Combine(Running, Safe(jobId) + ".json");
    private string ResultFile(string jobId) => Path.Combine(Results, Safe(jobId) + ".json");

    // Job ids are generated GUID strings; anything else is reduced to a file-name-safe form.
    private static string Safe(string jobId) =>
        new(jobId.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());

    private DateTimeOffset Now => _clock.GetUtcNow();

    private void EnsureFolders()
    {
        foreach (var dir in new[] { Queue, Running, Results, Inputs }) Directory.CreateDirectory(dir);
    }

    /// <summary>
    /// Hands a finished job to the Shadow worker: moves the uploaded PDF into the spool (it would otherwise be deleted)
    /// and publishes a ready manifest. A full spool records the job as Skipped and leaves the source to its caller.
    /// </summary>
    public ShadowStageResult Stage(string jobId, string sourcePdf, string fileName, string? csvPath, VerificationPolicy policy,
        string? csvSource = null)
    {
        EnsureFolders();
        var manifest = new ShadowManifest(jobId, fileName, csvPath, policy, Now)
        {
            CsvSource = csvPath is null ? null : CsvSources.Normalize(csvSource)
        };
        var active = Directory.EnumerateFiles(Queue, "*.json").Count() + Directory.EnumerateFiles(Running, "*.json").Count();
        if (active >= _options.MaxQueued)
        {
            WriteAtomic(ResultFile(jobId), ShadowResult.Skipped(manifest, "spool-full",
                $"{active} jobs already waiting (limit {_options.MaxQueued})", Now));
            return ShadowStageResult.SpoolFull;
        }
        File.Move(sourcePdf, InputPdf(jobId));
        WriteAtomic(QueueFile(jobId), manifest);
        return ShadowStageResult.Staged;
    }

    /// <summary>Records a job that never reached the queue (staging failed) so coverage reports show it.</summary>
    public void RecordFailedStage(string jobId, string fileName, string message)
    {
        EnsureFolders();
        WriteAtomic(ResultFile(jobId), ShadowResult.Failed(
            new ShadowManifest(jobId, fileName, null, VerificationPolicy.Shadow, Now), "stage-failed", message, Now));
    }

    /// <summary>Claims the oldest ready job (its retry delay passed), or null. Exclusive across workers.</summary>
    public ShadowClaim? TryClaimNext()
    {
        EnsureFolders();
        var ready = Directory.EnumerateFiles(Queue, "*.json")
            .Select(f => (File: f, Manifest: TryRead<ShadowManifest>(f)))
            .Where(x => x.Manifest is not null && (x.Manifest.NotBefore is null || x.Manifest.NotBefore <= Now))
            .OrderBy(x => x.Manifest!.CreatedAt)
            .ToList();
        foreach (var (file, manifest) in ready)
        {
            var running = RunningFile(manifest!.JobId);
            try
            {
                File.Move(file, running); // the claim: only one mover succeeds
            }
            catch (IOException)
            {
                continue; // another worker was first
            }
            var claimed = manifest with { ClaimToken = Guid.NewGuid().ToString("N"), ClaimedAt = Now };
            WriteAtomic(running, claimed);
            return new ShadowClaim(claimed);
        }
        return null;
    }

    /// <summary>Puts a claimed job back with a delay (a transient failure); counts the attempt.</summary>
    public bool Requeue(ShadowClaim claim, TimeSpan delay, string reason)
    {
        if (!HoldsClaim(claim)) return false;
        var m = claim.Manifest;
        WriteAtomic(QueueFile(m.JobId), m with
        {
            Attempts = m.Attempts + 1, NotBefore = Now + delay, ClaimToken = null, ClaimedAt = null, LastReason = reason
        });
        TryDelete(RunningFile(m.JobId));
        return true;
    }

    /// <summary>Claims older than the lease (a worker that crashed or hung) go back to the queue. Returns how many.</summary>
    public int ReclaimExpired()
    {
        EnsureFolders();
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(Running, "*.json"))
        {
            var m = TryRead<ShadowManifest>(file);
            if (m is null) continue;
            var claimedAt = m.ClaimedAt ?? new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
            if (claimedAt + TimeSpan.FromMinutes(_options.LeaseMinutes) > Now) continue;
            var attempts = m.Attempts + 1;
            if (attempts >= _options.MaxAttempts)
            {
                // The job keeps killing or hanging its worker (native crash, out of memory): stop retrying it.
                WriteAtomic(ResultFile(m.JobId), ShadowResult.Failed(m with { Attempts = attempts }, "lease-expired",
                    $"No result after {attempts} attempts; the worker stopped or hung each time.", Now));
                TryDelete(InputPdf(m.JobId));
                TryDelete(InputCsv(m.JobId));
            }
            else
            {
                WriteAtomic(QueueFile(m.JobId), m with { Attempts = attempts, ClaimToken = null, ClaimedAt = null, LastReason = "lease-expired" });
            }
            TryDelete(file);
            count++;
        }
        return count;
    }

    /// <summary>
    /// Publishes the terminal result of a claimed job, then removes its claim and inputs. Refused (false) when the
    /// claim is no longer the current one: an expired worker must not overwrite a newer attempt.
    /// </summary>
    public bool Publish(ShadowClaim claim, ShadowResult result)
    {
        if (!HoldsClaim(claim)) return false;
        WriteAtomic(ResultFile(claim.Manifest.JobId), result);
        TryDelete(RunningFile(claim.Manifest.JobId));
        if (result.ReasonCode != MismatchReason) TryDelete(InputPdf(claim.Manifest.JobId)); // kept for a recheck
        TryDelete(InputCsv(claim.Manifest.JobId));
        return true;
    }

    private const string MismatchReason = BlockReasons.CsvContentMismatch;

    /// <summary>True when the job's input PDF was kept after a csv-content-mismatch result.</summary>
    public bool HasKeptInput(string jobId) => File.Exists(InputPdf(jobId));

    /// <summary>
    /// Queues a new manifest for a job whose input was kept, with an operator-chosen CSV (relative to the Cerm root).
    /// Its result replaces the old one. Failed: no kept input, or the job is already waiting or running.
    /// </summary>
    public ShadowStageResult Recheck(string jobId, string relativeCsv)
    {
        EnsureFolders();
        if (!HasKeptInput(jobId) || File.Exists(QueueFile(jobId)) || File.Exists(RunningFile(jobId))) return ShadowStageResult.Failed;
        var previous = TryRead<ShadowResult>(ResultFile(jobId));
        var active = Directory.EnumerateFiles(Queue, "*.json").Count() + Directory.EnumerateFiles(Running, "*.json").Count();
        if (active >= _options.MaxQueued) return ShadowStageResult.SpoolFull;
        // The job keeps its own age (reports and retention count from the upload, not the recheck).
        WriteAtomic(QueueFile(jobId), new ShadowManifest(jobId, previous?.FileName ?? jobId, relativeCsv,
            VerificationPolicy.Shadow, previous?.CreatedAt ?? Now) { CsvSource = CsvSources.Operator });
        return ShadowStageResult.Staged;
    }

    public bool IsActive(string jobId) => File.Exists(QueueFile(jobId)) || File.Exists(RunningFile(jobId));

    private bool HoldsClaim(ShadowClaim claim)
    {
        var current = TryRead<ShadowManifest>(RunningFile(claim.Manifest.JobId));
        return current?.ClaimToken is not null && current.ClaimToken == claim.Manifest.ClaimToken;
    }

    /// <summary>Removes results past retention, kept mismatch inputs past their keep time, and inputs and temporary files no record refers to (older than a day).</summary>
    public int Cleanup()
    {
        EnsureFolders();
        var removed = 0;
        var cutoff = Now - TimeSpan.FromDays(_options.RetentionDays);
        foreach (var file in Directory.EnumerateFiles(Results, "*.json"))
        {
            var r = TryRead<ShadowResult>(file);
            if (r is not null && r.FinishedAt < cutoff && TryDelete(file)) removed++;
        }
        var active = Directory.EnumerateFiles(Queue, "*.json").Concat(Directory.EnumerateFiles(Running, "*.json"))
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.Ordinal);
        var orphanAge = Now - TimeSpan.FromDays(1);
        foreach (var file in Directory.EnumerateFiles(Inputs).Concat(Directory.EnumerateFiles(Root, "*.tmp", SearchOption.AllDirectories)))
        {
            var id = Path.GetFileNameWithoutExtension(file)!;
            if (active.Contains(id)) continue;
            if (file.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                && TryRead<ShadowResult>(ResultFile(id)) is { ReasonCode: MismatchReason } kept)
            {
                // Kept for a recheck: its own, longer clock (from the result, not the file's age).
                if (kept.FinishedAt + TimeSpan.FromHours(_options.KeepMismatchInputHours) < Now && TryDelete(file)) removed++;
                continue;
            }
            if (new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero) < orphanAge && TryDelete(file)) removed++;
        }
        return removed;
    }

    /// <summary>Every known job: waiting, running or finished.</summary>
    public IReadOnlyList<ShadowEntry> List()
    {
        EnsureFolders();
        var entries = new Dictionary<string, ShadowEntry>(StringComparer.Ordinal);
        foreach (var r in Directory.EnumerateFiles(Results, "*.json").Select(TryRead<ShadowResult>).OfType<ShadowResult>())
            entries[r.JobId] = ToEntry(r);
        foreach (var (dir, status) in new[] { (Queue, "Queued"), (Running, "Running") })
            foreach (var m in Directory.EnumerateFiles(dir, "*.json").Select(TryRead<ShadowManifest>).OfType<ShadowManifest>())
                entries[m.JobId] = new ShadowEntry(m.JobId, m.FileName, status, null, false, null, m.LastReason, null, null,
                    m.CreatedAt, null, m.Attempts);
        return entries.Values.OrderByDescending(e => e.CreatedAt).ToList();
    }

    public ShadowEntry? Get(string jobId) => List().FirstOrDefault(e => e.JobId == jobId);

    /// <summary>The advisory report of a completed job (null otherwise).</summary>
    public VerificationReport? Report(string jobId)
    {
        var r = TryRead<ShadowResult>(ResultFile(jobId));
        return r?.ReportJson is { } json ? JobVerificationStore.ReportFromJson(json) : null;
    }

    private static ShadowEntry ToEntry(ShadowResult r) => new(r.JobId, r.FileName, r.Status, r.Outcome,
        r.Outcome == nameof(VerificationOutcome.Blocked), r.Headline, r.ReasonCode, r.Message, r.CsvPath, r.CreatedAt,
        r.FinishedAt, r.Attempts);

    private static void WriteAtomic<T>(string path, T value)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, path, overwrite: true);
    }

    private static T? TryRead<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

/// <summary>Who may read Shadow results: requests from this machine (loopback) carrying the configured token.</summary>
public static class ShadowAccess
{
    public const string TokenHeader = "X-Shadow-Token";

    public static bool IsAllowed(IPAddress? remote, string? token, string? configured)
    {
        if (string.IsNullOrEmpty(configured) || string.IsNullOrEmpty(token) || remote is null) return false;
        var address = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
        if (!IPAddress.IsLoopback(address)) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(configured));
    }
}
