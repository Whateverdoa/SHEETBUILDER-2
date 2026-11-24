using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ConsoleApp1_vdp_sheetbuilder.Data.Entities;

/// <summary>
/// An operator's confirmation that a barcode (symbology + value) is fixed artwork for one customer/format scope
/// (see CermScope). Unique per (Scope, Symbology, Value); Scope compares case-insensitively (COLLATE NOCASE).
/// </summary>
[Table("FixedBarcodeConfirmation")]
public class FixedBarcodeConfirmationEntity
{
    [Key]
    public int Id { get; set; }

    [Required]
    [MaxLength(500)]
    public string Scope { get; set; } = string.Empty;

    [Required]
    [MaxLength(50)]
    public string Symbology { get; set; } = string.Empty;

    [Required]
    [MaxLength(1000)]
    public string Value { get; set; } = string.Empty;

    [Required]
    [MaxLength(200)]
    public string ConfirmedBy { get; set; } = string.Empty;

    [Required]
    [MaxLength(2000)]
    public string Reason { get; set; } = string.Empty;

    [Required]
    [MaxLength(50)]
    public string JobId { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string? CsvPath { get; set; }

    public DateTime ConfirmedAt { get; set; }
}
