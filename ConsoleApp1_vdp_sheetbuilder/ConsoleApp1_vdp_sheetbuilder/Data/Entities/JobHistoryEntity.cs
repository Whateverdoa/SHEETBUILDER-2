using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ConsoleApp1_vdp_sheetbuilder.Data.Entities;

[Table("JobHistory")]
public class JobHistoryEntity
{
    [Key]
    public int Id { get; set; }

    [Required]
    [MaxLength(50)]
    public string JobId { get; set; } = string.Empty;

    [MaxLength(255)]
    public string? OriginalFileName { get; set; }

    public DateTime StartTime { get; set; }
    public DateTime? EndTime { get; set; }

    [MaxLength(50)]
    public string Status { get; set; } = "Pending"; // Pending, Processing, Completed, Failed

    public int InputPages { get; set; }
    public int OutputSheets { get; set; }

    public long InputFileSizeBytes { get; set; }
    public long OutputFileSizeBytes { get; set; }

    public double ProcessingTimeSeconds { get; set; }
    public double PagesPerSecond { get; set; }

    // Performance metrics
    public long PeakMemoryUsageMB { get; set; }
    public int CacheHitCount { get; set; }
    public int CacheMissCount { get; set; }

    [NotMapped]
    public double CacheHitRatio => CacheHitCount + CacheMissCount > 0
        ? (double)CacheHitCount / (CacheHitCount + CacheMissCount) * 100
        : 0;

    // Processing parameters
    public int RotationAngle { get; set; }

    [MaxLength(10)]
    public string Order { get; set; } = "Std"; // Std or Rev

    // Error tracking
    [MaxLength(1000)]
    public string? ErrorMessage { get; set; }

    // Audit
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
