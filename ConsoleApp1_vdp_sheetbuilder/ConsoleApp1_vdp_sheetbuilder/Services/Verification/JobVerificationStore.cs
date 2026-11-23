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
}

public class JobVerificationStore : IJobVerificationStore
{
    public const int MinOverrideReasonLength = 10;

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
        e.ReportJson = JsonSerializer.Serialize(report, Json);
        e.CreatedAt = DateTime.UtcNow;
        e.OverrideReason = null;
        e.OverrideAt = null;
        await _db.SaveChangesAsync();
    }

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
}
