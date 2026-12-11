using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ConsoleApp1_vdp_sheetbuilder.Data.Entities;

[Table("JobVerification")]
public class JobVerificationEntity
{
    [Key]
    public int Id { get; set; }

    [Required]
    [MaxLength(50)]
    public string JobId { get; set; } = string.Empty;

    [Required]
    [MaxLength(255)]
    public string OutputFileName { get; set; } = string.Empty;

    [MaxLength(10)]
    public string Mode { get; set; } = "Off"; // Off, Quick, Full

    [MaxLength(1000)]
    public string? CsvPath { get; set; }

    public int CsvRows { get; set; }
    public int PdfPages { get; set; }
    public int RowsChecked { get; set; }
    public int BarcodesOk { get; set; }
    public int BarcodesWrong { get; set; }
    public int BarcodesNotRead { get; set; }
    public int TextWrong { get; set; }

    [MaxLength(30)]
    public string Outcome { get; set; } = "NotChecked"; // Passed, PassedWithWarnings, Blocked, NotChecked

    public string ReportJson { get; set; } = "{}";

    [MaxLength(2000)]
    public string? OverrideReason { get; set; }
    public DateTime? OverrideAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
