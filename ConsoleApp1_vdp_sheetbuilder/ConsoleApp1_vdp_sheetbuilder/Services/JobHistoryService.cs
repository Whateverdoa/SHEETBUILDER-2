using Microsoft.EntityFrameworkCore;
using ConsoleApp1_vdp_sheetbuilder.Data;
using ConsoleApp1_vdp_sheetbuilder.Data.Entities;
using ConsoleApp1_vdp_sheetbuilder.Models;

namespace ConsoleApp1_vdp_sheetbuilder.Services;

public interface IJobHistoryService
{
    Task<JobHistoryEntity> CreateJobAsync(string jobId, string? fileName, long fileSizeBytes, int rotationAngle, string order);
    Task UpdateJobProgressAsync(string jobId, ProcessingProgress progress);
    Task CompleteJobAsync(string jobId, PdfProcessingResponse result);
    Task FailJobAsync(string jobId, string errorMessage);
    Task<JobHistoryEntity?> GetJobAsync(string jobId);
    Task<List<JobHistoryEntity>> GetJobsInRangeAsync(DateTime startDate, DateTime endDate);
    Task<DailyStatsEntity> CalculateDailyStatsAsync(DateOnly date);
    Task RecordCleanupAsync(int filesDeleted, long bytesFreed, int filesScanned);
}

public class JobHistoryService : IJobHistoryService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<JobHistoryService> _logger;

    public JobHistoryService(IServiceScopeFactory scopeFactory, ILogger<JobHistoryService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<JobHistoryEntity> CreateJobAsync(string jobId, string? fileName, long fileSizeBytes, int rotationAngle, string order)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();

        var entity = new JobHistoryEntity
        {
            JobId = jobId,
            OriginalFileName = fileName,
            StartTime = DateTime.UtcNow,
            Status = "Processing",
            InputFileSizeBytes = fileSizeBytes,
            RotationAngle = rotationAngle,
            Order = order
        };

        db.JobHistory.Add(entity);
        await db.SaveChangesAsync();

        _logger.LogDebug("Created job history record for {JobId}", jobId);
        return entity;
    }

    public async Task UpdateJobProgressAsync(string jobId, ProcessingProgress progress)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();

        var entity = await db.JobHistory.FirstOrDefaultAsync(j => j.JobId == jobId);
        if (entity == null) return;

        entity.InputPages = progress.TotalPages;
        entity.PagesPerSecond = progress.PagesPerSecond;

        if (progress.Performance != null)
        {
            entity.PeakMemoryUsageMB = Math.Max(entity.PeakMemoryUsageMB, progress.Performance.MemoryUsageMB);
            entity.CacheHitCount = progress.Performance.CacheHitCount;
            entity.CacheMissCount = progress.Performance.CacheMissCount;
        }

        await db.SaveChangesAsync();
    }

    public async Task CompleteJobAsync(string jobId, PdfProcessingResponse result)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();

        var entity = await db.JobHistory.FirstOrDefaultAsync(j => j.JobId == jobId);
        if (entity == null) return;

        entity.Status = "Completed";
        entity.EndTime = DateTime.UtcNow;
        entity.InputPages = result.InputPages;
        entity.OutputSheets = result.OutputPages;
        entity.ProcessingTimeSeconds = result.ProcessingTimeSpan.TotalSeconds;
        entity.PagesPerSecond = result.InputPages / Math.Max(0.001, result.ProcessingTimeSpan.TotalSeconds);

        await db.SaveChangesAsync();
        _logger.LogInformation("Job {JobId} completed and recorded to history", jobId);
    }

    public async Task FailJobAsync(string jobId, string errorMessage)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();

        var entity = await db.JobHistory.FirstOrDefaultAsync(j => j.JobId == jobId);
        if (entity == null) return;

        entity.Status = "Failed";
        entity.EndTime = DateTime.UtcNow;
        entity.ErrorMessage = errorMessage.Length > 1000 ? errorMessage[..1000] : errorMessage;

        await db.SaveChangesAsync();
        _logger.LogWarning("Job {JobId} failed and recorded to history: {Error}", jobId, errorMessage);
    }

    public async Task<JobHistoryEntity?> GetJobAsync(string jobId)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();
        return await db.JobHistory.FirstOrDefaultAsync(j => j.JobId == jobId);
    }

    public async Task<List<JobHistoryEntity>> GetJobsInRangeAsync(DateTime startDate, DateTime endDate)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();

        return await db.JobHistory
            .Where(j => j.StartTime >= startDate && j.StartTime < endDate)
            .OrderBy(j => j.StartTime)
            .ToListAsync();
    }

    public async Task<DailyStatsEntity> CalculateDailyStatsAsync(DateOnly date)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();

        var startUtc = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var endUtc = date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        var jobs = await db.JobHistory
            .Where(j => j.StartTime >= startUtc && j.StartTime < endUtc)
            .ToListAsync();

        var stats = new DailyStatsEntity
        {
            Date = date,
            TotalJobs = jobs.Count,
            SuccessfulJobs = jobs.Count(j => j.Status == "Completed"),
            FailedJobs = jobs.Count(j => j.Status == "Failed"),
            TotalInputPages = jobs.Sum(j => (long)j.InputPages),
            TotalOutputSheets = jobs.Sum(j => (long)j.OutputSheets),
            TotalInputBytes = jobs.Sum(j => j.InputFileSizeBytes),
            TotalOutputBytes = jobs.Sum(j => j.OutputFileSizeBytes),
            TotalProcessingTimeSeconds = jobs.Sum(j => j.ProcessingTimeSeconds),
            AveragePagesPerSecond = jobs.Count > 0 ? jobs.Average(j => j.PagesPerSecond) : 0,
            PeakMemoryUsageMB = jobs.Count > 0 ? jobs.Max(j => j.PeakMemoryUsageMB) : 0,
            AverageCacheHitRatio = jobs.Count > 0 ? jobs.Average(j => j.CacheHitRatio) : 0
        };

        // Upsert daily stats
        var existing = await db.DailyStats.FirstOrDefaultAsync(d => d.Date == date);
        if (existing != null)
        {
            db.Entry(existing).CurrentValues.SetValues(stats);
            stats = existing;
        }
        else
        {
            db.DailyStats.Add(stats);
        }

        await db.SaveChangesAsync();
        return stats;
    }

    public async Task RecordCleanupAsync(int filesDeleted, long bytesFreed, int filesScanned)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();

        var record = new CleanupHistoryEntity
        {
            CleanupTime = DateTime.UtcNow,
            FilesDeleted = filesDeleted,
            BytesFreed = bytesFreed,
            FilesScanned = filesScanned
        };

        db.CleanupHistory.Add(record);
        await db.SaveChangesAsync();
    }
}
