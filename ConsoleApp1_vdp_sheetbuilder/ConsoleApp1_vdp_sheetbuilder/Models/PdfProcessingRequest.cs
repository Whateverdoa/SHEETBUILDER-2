using System.ComponentModel.DataAnnotations;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Models
{
    public class PdfProcessingRequest
    {
        [Required]
        public IFormFile PdfFile { get; set; } = null!;

        [Range(0, 360)]
        public int RotationAngle { get; set; } = 180;

        [Required]
        [RegularExpression("^(Norm|Rev)$", ErrorMessage = "Order must be either 'Norm' or 'Rev'")]
        public string Order { get; set; } = "Rev";

        /// <summary>CSV to verify against: absolute, or relative to Verification:CermRoot. Must lie inside CermRoot.</summary>
        public string? CsvPath { get; set; }

        /// <summary>
        /// Who chose <see cref="CsvPath"/>: "lookup" (the upload screen located it by name; Shadow confirms it by
        /// content) or "operator" (picked by hand). Missing or anything else means "operator" (older clients).
        /// </summary>
        public string? CsvSource { get; set; }

        /// <summary>Check mode for this job; null means Verification:DefaultMode.</summary>
        public VerificationMode? VerificationMode { get; set; }

        public bool ReverseOrder => Order.Equals("Rev", StringComparison.OrdinalIgnoreCase);
    }
}