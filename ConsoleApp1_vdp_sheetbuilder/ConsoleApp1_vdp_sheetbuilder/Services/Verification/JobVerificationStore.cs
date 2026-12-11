using System.Text.Json;
using System.Text.Json.Serialization;
using ConsoleApp1_vdp_sheetbuilder.Data;
using ConsoleApp1_vdp_sheetbuilder.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

public interface IJobVerificationStore
{
    Task SaveAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report);
    Task<JobVerificationEntity?> GetByJobAsync(string jobId);
    Task<JobVerificationEntity?> GetByOutputFileAsync(string outputFileName);
    Task<bool> OverrideAsync(string jobId, string reason);
    Task<IReadOnlyList<FixedBarcodeApproval>> GetApprovalsAsync(string scope);
    Task<ConfirmFixedResult> ConfirmFixedBarcodesAsync(string jobId, string scope, string name, string reason);
}

public enum ConfirmFixedStatus { Released, ConfirmedStillBlocked, NotFound, NotBlocked, AlreadyOverridden, NothingToConfirm, Invalid }

public record ConfirmFixedResult(ConfirmFixedStatus Status, VerificationReport? Report);

public class JobVerificationStore : IJobVerificationStore
{
    public const int MinOverrideReasonLength = 10;
    public const int MinConfirmNameLength = 2;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SheetBuilderDbContext _db;

    public JobVerificationStore(SheetBuilderDbContext db) => _db = db;

    public async Task SaveAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report)
    {
        var e = await _db.JobVerification.FirstOrDefaultAsync(v => v.JobId == jobId);
        if (e == null)
        {
            e = new JobVerificationEntity { JobId = jobId };
            _db.JobVerification.Add(e);
        }

        e.OutputFileName = outputFileName;
        e.CsvPath = csvPath;
        e.Mode = report.Mode.ToString();
        e.CsvRows = report.CsvRows;
        e.PdfPages = report.PdfPages;
        e.RowsChecked = report.RowsChecked;
        e.BarcodesOk = report.Lanes.Sum(l => l.Ok);
        e.BarcodesWrong = report.Lanes.Sum(l => l.Wrong);
        e.BarcodesNotRead = report.Lanes.Sum(l => l.NotRead);
        e.TextWrong = report.Lanes.Sum(l => l.TextWrong);
        e.Outcome = report.Outcome.ToString();
        e.ReportJson = WriteReport(report);
        e.CreatedAt = DateTime.UtcNow;
        e.OverrideReason = null;
        e.OverrideAt = null;
        await _db.SaveChangesAsync();
    }

    /// <summary>A stored record's report, read the way it was written; throws when it cannot be read.</summary>
    /// <summary>The stored form of a report (camelCase, enums as names); <see cref="ReadReport"/> reads it back.</summary>
    public static string WriteReport(VerificationReport report) => JsonSerializer.Serialize(report, Json);

    /// <summary>A report from its stored JSON form (see <see cref="WriteReport"/>).</summary>
    public static VerificationReport ReportFromJson(string json) =>
        JsonSerializer.Deserialize<VerificationReport>(json, Json) ?? throw new InvalidDataException("Empty report JSON.");

    public static VerificationReport ReadReport(JobVerificationEntity record) =>
        JsonSerializer.Deserialize<VerificationReport>(record.ReportJson, Json)
        ?? throw new InvalidOperationException($"verification report of job {record.JobId} is empty");

    public Task<JobVerificationEntity?> GetByJobAsync(string jobId) =>
        _db.JobVerification.AsNoTracking().FirstOrDefaultAsync(v => v.JobId == jobId);

    public Task<JobVerificationEntity?> GetByOutputFileAsync(string outputFileName) =>
        _db.JobVerification.AsNoTracking().OrderByDescending(v => v.CreatedAt)
            .FirstOrDefaultAsync(v => v.OutputFileName == outputFileName);

    public async Task<bool> OverrideAsync(string jobId, string reason)
    {
        reason = (reason ?? string.Empty).Trim();
        if (reason.Length < MinOverrideReasonLength) return false;

        // One conditional UPDATE: of two concurrent overrides exactly one matches the row (OverrideAt still null).
        var now = DateTime.UtcNow;
        var changed = await _db.JobVerification
            .Where(v => v.JobId == jobId && v.Outcome == nameof(VerificationOutcome.Blocked) && v.OverrideAt == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(v => v.OverrideReason, reason)
                .SetProperty(v => v.OverrideAt, now));
        return changed == 1;
    }

    /// <summary>The approvals of a scope, which is used exactly as given (not trimmed); a blank scope has none.</summary>
    public async Task<IReadOnlyList<FixedBarcodeApproval>> GetApprovalsAsync(string scope)
    {
        if (string.IsNullOrWhiteSpace(scope)) return Array.Empty<FixedBarcodeApproval>();
        return await _db.FixedBarcodeConfirmation.AsNoTracking()
            .Where(c => c.Scope == scope) // column is COLLATE NOCASE: case-insensitive
            .OrderBy(c => c.ConfirmedAt).ThenBy(c => c.Id)
            .Select(c => new FixedBarcodeApproval(c.Symbology, c.Value, c.ConfirmedBy, c.ConfirmedAt))
            .ToListAsync();
    }

    /// <summary>
    /// Confirms every unconfirmed fixed barcode of a blocked, not overridden job as fixed artwork for the scope, in
    /// one transaction: one approval row per barcode (an existing approval in the scope is kept, not replaced), the
    /// report's findings marked confirmed with notes added, and, when the fixed barcodes were the only blocking
    /// reason, the job released to <see cref="VerificationReport.OutcomeIfFixedConfirmed"/>. The record is updated
    /// only if it is still exactly the one read (Blocked, not overridden, same report); otherwise everything rolls
    /// back and the result is NotBlocked. The store trusts <paramref name="scope"/>: callers must derive it from the
    /// job's own record (<see cref="CermScope.For"/>), never from a request.
    /// </summary>
    public async Task<ConfirmFixedResult> ConfirmFixedBarcodesAsync(string jobId, string scope, string name, string reason)
    {
        name = (name ?? string.Empty).Trim();
        reason = (reason ?? string.Empty).Trim();
        // The scope is stored exactly as given (as GetApprovalsAsync reads it); only a blank one is refused.
        if (name.Length < MinConfirmNameLength || reason.Length < MinOverrideReasonLength || string.IsNullOrWhiteSpace(scope))
            return new ConfirmFixedResult(ConfirmFixedStatus.Invalid, null);

        await using var tx = await _db.Database.BeginTransactionAsync();

        var e = await _db.JobVerification.AsNoTracking().FirstOrDefaultAsync(v => v.JobId == jobId);
        if (e == null) return new ConfirmFixedResult(ConfirmFixedStatus.NotFound, null);
        if (e.OverrideAt != null) return new ConfirmFixedResult(ConfirmFixedStatus.AlreadyOverridden, null);
        if (e.Outcome != nameof(VerificationOutcome.Blocked)) return new ConfirmFixedResult(ConfirmFixedStatus.NotBlocked, null);

        var readJson = e.ReportJson;
        var report = ReadReport(e);
        if (!report.FixedBarcodes.Any(f => f.ConfirmedBy is null))
            return new ConfirmFixedResult(ConfirmFixedStatus.NothingToConfirm, report);

        var now = DateTime.UtcNow;
        foreach (var f in report.FixedBarcodes.Where(f => f.ConfirmedBy is null))
        {
            await _db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT OR IGNORE INTO ""FixedBarcodeConfirmation""
    (""Scope"", ""Symbology"", ""Value"", ""ConfirmedBy"", ""Reason"", ""JobId"", ""CsvPath"", ""ConfirmedAt"")
VALUES ({scope}, {f.Symbology}, {f.Value}, {name}, {reason}, {jobId}, {e.CsvPath}, {now})");
        }

        // Name whoever confirmed each barcode first in this scope (this confirmation or an earlier one).
        var approvals = await GetApprovalsAsync(scope);
        var notes = report.Notes.ToList();
        var findings = report.FixedBarcodes.Select(f =>
        {
            if (f.ConfirmedBy is not null) return f;
            var approval = approvals.FirstOrDefault(a => string.Equals(a.Symbology, f.Symbology, StringComparison.Ordinal)
                                                         && string.Equals(a.Value, f.Value, StringComparison.Ordinal))
                           ?? throw new InvalidOperationException(
                               $"fixed barcode {f.Symbology} '{f.Value}' has no confirmation in scope {scope} after storing it");
            var note = FixedBarcodeNote.Confirmed(f.Symbology, f.Value, approval.ConfirmedBy, approval.ConfirmedAt);
            if (!notes.Contains(note)) notes.Add(note);
            return f with { ConfirmedBy = approval.ConfirmedBy, ConfirmedAt = approval.ConfirmedAt, Message = note };
        }).ToList();

        // Released only when the fixed barcodes were the only blocking reason. The note stays in Notes; the
        // headline is exactly the one the job would have had with the approvals already in place: when it stays
        // blocked, its other reasons without the "is this fixed artwork?" question (reports stored before
        // HeadlineWithoutFixed existed keep their headline).
        var release = report.OutcomeIfFixedConfirmed is not null && report.HeadlineIfFixedConfirmed is not null;
        var updated = report with
        {
            Outcome = release ? report.OutcomeIfFixedConfirmed!.Value : report.Outcome,
            Headline = release ? report.HeadlineIfFixedConfirmed! : report.HeadlineWithoutFixed ?? report.Headline,
            FixedBarcodes = findings,
            Notes = notes,
            OutcomeIfFixedConfirmed = null,
            HeadlineIfFixedConfirmed = null,
            HeadlineWithoutFixed = null,
        };
        var updatedJson = JsonSerializer.Serialize(updated, Json);
        var updatedOutcome = updated.Outcome.ToString();

        var changed = await _db.JobVerification
            .Where(v => v.JobId == jobId && v.Outcome == nameof(VerificationOutcome.Blocked) && v.OverrideAt == null
                        && v.ReportJson == readJson)
            .ExecuteUpdateAsync(set => set
                .SetProperty(v => v.Outcome, updatedOutcome)
                .SetProperty(v => v.ReportJson, updatedJson));
        if (changed != 1)
        {
            await tx.RollbackAsync();
            return new ConfirmFixedResult(ConfirmFixedStatus.NotBlocked, null);
        }

        await tx.CommitAsync();
        return new ConfirmFixedResult(release ? ConfirmFixedStatus.Released : ConfirmFixedStatus.ConfirmedStillBlocked, updated);
    }
}
