using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ConsoleApp1_vdp_sheetbuilder.Data.Entities;

[Table("DailyStats")]
public class DailyStatsEntity
{
    [Key]
    public int Id { get; set; }

    public DateOnly Date { get; set; }

    public int TotalJobs { get; set; }
    public int SuccessfulJobs { get; set; }
    public int FailedJobs { get; set; }

    public long TotalInputPages { get; set; }
    public long TotalOutputSheets { get; set; }

    public long TotalInputBytes { get; set; }
    public long TotalOutputBytes { get; set; }

    public double TotalProcessingTimeSeconds { get; set; }
    public double AveragePagesPerSecond { get; set; }

    public long PeakMemoryUsageMB { get; set; }
    public double AverageCacheHitRatio { get; set; }

    public DateTime CalculatedAt { get; set; } = DateTime.UtcNow;
}
