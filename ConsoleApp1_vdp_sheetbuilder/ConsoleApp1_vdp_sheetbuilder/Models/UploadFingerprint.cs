using System.Security.Cryptography;
using System.Text;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Models
{
    /// <summary>
    /// Lightweight fingerprint to identify equivalent uploads (same file + parameters, including the CSV and
    /// check mode, so a re-run with another CSV or mode is never answered with an earlier result).
    /// </summary>
    public readonly record struct UploadFingerprint(
        string FileName, long FileSizeBytes, int RotationAngle, string Order, string CsvPath, VerificationMode Mode,
        VerificationPolicy Policy = VerificationPolicy.Enforce)
    {
        public static UploadFingerprint From(string fileName, long fileSizeBytes, int rotationAngle, string order,
            string? csvPath = null, VerificationMode mode = VerificationMode.Off, VerificationPolicy policy = VerificationPolicy.Enforce)
        {
            var normalizedOrder = string.IsNullOrWhiteSpace(order)
                ? string.Empty
                : order.Trim().ToUpperInvariant();
            var normalizedName = fileName?.Trim() ?? string.Empty;

            return new UploadFingerprint(normalizedName, fileSizeBytes, rotationAngle, normalizedOrder,
                csvPath?.Trim() ?? string.Empty, mode, policy);
        }

        public string ToDeterministicKey()
        {
            // Use SHA256 to avoid storing very long filenames directly in dictionaries/logs.
            var payload = $"{FileName}\n{FileSizeBytes}\n{RotationAngle}\n{Order}\n{CsvPath}\n{Mode}\n{Policy}";
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(payload));
            return Convert.ToHexString(hash);
        }

        public override string ToString()
        {
            var csv = CsvPath.Length == 0 ? "no CSV" : Path.GetFileName(CsvPath);
            return $"{FileName} ({FileSizeBytes} bytes, {RotationAngle}°, {Order}, {csv}, {Mode})";
        }
    }
}
