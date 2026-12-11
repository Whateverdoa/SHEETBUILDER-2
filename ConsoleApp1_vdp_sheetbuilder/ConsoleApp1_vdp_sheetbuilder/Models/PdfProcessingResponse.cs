using System.Text.Json.Serialization;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Models
{
    public class PdfProcessingResponse
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public string? OutputFileName { get; set; }
        public string? DownloadUrl { get; set; }

        [JsonIgnore]
        public TimeSpan ProcessingTimeSpan { get; set; }

        [JsonPropertyName("processingTime")]
        public string ProcessingTime => ProcessingTimeSpan.ToString(@"hh\:mm\:ss\.fff");

        public int InputPages { get; set; }
        public int OutputPages { get; set; }

        /// <summary>Job the verification result is stored under (needed for an override).</summary>
        public string? JobId { get; set; }

        /// <summary>CSV check of the uploaded PDF; null only when processing failed before it ran.</summary>
        public VerificationReport? Verification { get; set; }

        /// <summary>True when verification blocked the job: the download stays locked until an override.</summary>
        public bool DownloadLocked { get; set; }

        /// <summary>Physical name of the output in job storage ({guid}_{clean name}); server side only.</summary>
        [JsonIgnore]
        public string? StoredFileName { get; set; }

        /// <summary>The only download route for a job's output (keyed per job: clean names are not unique).</summary>
        public static string JobDownloadUrl(string jobId) => $"/api/pdf/jobs/{Uri.EscapeDataString(jobId)}/download";

        /// <summary>Copy with the given lock state: a locked result never carries a download URL.</summary>
        public PdfProcessingResponse WithLock(bool locked)
        {
            var copy = (PdfProcessingResponse)MemberwiseClone();
            copy.DownloadLocked = locked;
            copy.DownloadUrl = locked || string.IsNullOrEmpty(JobId) ? null : JobDownloadUrl(JobId);
            return copy;
        }
    }
}