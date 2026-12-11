using Microsoft.AspNetCore.Mvc;
using ConsoleApp1_vdp_sheetbuilder.Data.Entities;
using ConsoleApp1_vdp_sheetbuilder.Models;
using ConsoleApp1_vdp_sheetbuilder.Services;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text;
using System.IO;
using System.Linq;

namespace ConsoleApp1_vdp_sheetbuilder.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class PdfController : ControllerBase
    {
        private readonly IPdfProcessingService _pdfProcessingService;
        private readonly IProgressService _progressService;
        private readonly IUploadReliabilityService _uploadReliabilityService;
        private readonly IJobHistoryService _jobHistoryService;
        private readonly ILogger<PdfController> _logger;
        private readonly JobFileStorage _storage;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IJobVerificationStore _verificationStore;
        private readonly VerificationOptions _verification;

        public PdfController(
            IPdfProcessingService pdfProcessingService,
            IProgressService progressService,
            IUploadReliabilityService uploadReliabilityService,
            IJobHistoryService jobHistoryService,
            ILogger<PdfController> logger,
            JobFileStorage storage,
            IServiceScopeFactory scopeFactory,
            IJobVerificationStore verificationStore,
            IOptions<VerificationOptions> verification)
        {
            _pdfProcessingService = pdfProcessingService;
            _progressService = progressService;
            _uploadReliabilityService = uploadReliabilityService;
            _jobHistoryService = jobHistoryService;
            _logger = logger;
            _storage = storage;
            _scopeFactory = scopeFactory;
            _verificationStore = verificationStore;
            _verification = verification.Value;
        }

        /// <summary>
        /// Resolves the request's check mode (default from config) and CSV path. The CSV path must resolve inside
        /// CermRoot and end in .csv; otherwise an error message is returned (the caller answers 400).
        /// </summary>
        private string? ResolveVerification(PdfProcessingRequest request, out string? csvPath, out VerificationMode mode)
        {
            // Legacy Quick/Full (old browsers, old config) run as Rolls.
            mode = VerificationModes.Normalize(request.VerificationMode ?? _verification.DefaultMode);
            csvPath = null;
            if (string.IsNullOrWhiteSpace(request.CsvPath)) return null;

            csvPath = CermBrowser.ResolveCsvPath(_verification.CermRoot, request.CsvPath);
            return csvPath == null ? "CSV path must be a .csv file inside the Cerm folder" : null;
        }

        /// <summary>
        /// Process a PDF file for VDP sheet building
        /// WARNING: For files larger than 200MB or 10,000+ pages, use /process-with-progress instead
        /// </summary>
        /// <param name="request">PDF processing request containing file and parameters</param>
        /// <returns>Processing result with download URL</returns>
        [HttpPost("process")]
        public async Task<ActionResult<PdfProcessingResponse>> ProcessPdf([FromForm] PdfProcessingRequest request)
        {
            try
            {
                if (request.PdfFile == null || request.PdfFile.Length == 0)
                {
                    return BadRequest(new PdfProcessingResponse
                    {
                        Success = false,
                        Message = "No PDF file provided"
                    });
                }

                if (!request.PdfFile.ContentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase))
                {
                    return BadRequest(new PdfProcessingResponse
                    {
                        Success = false,
                        Message = "File must be a PDF"
                    });
                }

                var fileLengthBytes = request.PdfFile.Length;
                if (fileLengthBytes <= 0 && Request.Headers.ContentLength.HasValue)
                {
                    fileLengthBytes = Math.Max(fileLengthBytes, Request.Headers.ContentLength.Value);
                }

                if (_uploadReliabilityService.ShouldBlockLegacyEndpoint(fileLengthBytes))
                {
                    var thresholdMb = _uploadReliabilityService.Options.LargeFileThresholdMb;
                    _logger.LogWarning("Rejecting legacy upload for {FileName} ({SizeMB:F1}MB); files above {Threshold}MB must use progress endpoint",
                        request.PdfFile.FileName, fileLengthBytes / 1024.0 / 1024.0, thresholdMb);

                    return Conflict(new
                    {
                        success = false,
                        message = $"Files larger than {thresholdMb}MB must use /api/pdf/process-with-progress",
                        requiredEndpoint = "/api/pdf/process-with-progress"
                    });
                }

                var csvError = ResolveVerification(request, out var csvPath, out var mode);
                if (csvError != null)
                {
                    return BadRequest(new PdfProcessingResponse { Success = false, Message = csvError });
                }

                _logger.LogInformation("Processing PDF: {FileName} ({SizeMB:F1}MB), Rotation: {Rotation}, Order: {Order}, Verification: {Mode}",
                    request.PdfFile.FileName, fileLengthBytes / 1024.0 / 1024.0, request.RotationAngle, request.Order, mode);

                var result = await _pdfProcessingService.ProcessPdfAsync(
                    request.PdfFile,
                    request.RotationAngle,
                    request.Order,
                    csvPath,
                    mode,
                    request.CsvSource);

                if (result.Success)
                {
                    return Ok(result);
                }
                else
                {
                    return BadRequest(result);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing PDF request");
                return StatusCode(500, new PdfProcessingResponse
                {
                    Success = false,
                    Message = "Internal server error occurred while processing the PDF"
                });
            }
        }

        /// <summary>
        /// Start PDF processing with progress tracking
        /// </summary>
        /// <param name="request">PDF processing request</param>
        /// <returns>Job ID for progress tracking</returns>
        [HttpPost("process-with-progress")]
        public async Task<ActionResult<object>> ProcessPdfWithProgress([FromForm] PdfProcessingRequest request)
        {
            UploadFingerprint? fingerprint = null;
            string jobId = string.Empty;

            try
            {
                if (request.PdfFile == null || request.PdfFile.Length == 0)
                {
                    return BadRequest(new { success = false, message = "No PDF file provided" });
                }

                if (!request.PdfFile.ContentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase))
                {
                    return BadRequest(new { success = false, message = "File must be a PDF" });
                }

                var csvError = ResolveVerification(request, out var csvPath, out var mode);
                if (csvError != null)
                {
                    return BadRequest(new { success = false, message = csvError });
                }

                fingerprint = UploadFingerprint.From(
                    request.PdfFile.FileName,
                    request.PdfFile.Length,
                    request.RotationAngle,
                    request.Order,
                    csvPath,
                    mode,
                    _verification.Policy);

                var registration = _uploadReliabilityService.RegisterOrResolveJob(fingerprint.Value, () => _progressService.CreateJob());

                if (registration.State == JobRegistrationState.DuplicateActive)
                {
                    var existingJob = _progressService.GetJobStatus(registration.JobId);
                    return Ok(new
                    {
                        success = true,
                        jobId = registration.JobId,
                        duplicateOf = true,
                        stage = existingJob?.Stage.ToString(),
                        message = "Existing job is still processing"
                    });
                }

                if (registration.State == JobRegistrationState.DuplicateCompleted && registration.CompletedResult != null)
                {
                    var cached = registration.CompletedResult;
                    var stage = ProcessingStage.Completed;
                    if (IsBlockedResult(cached))
                    {
                        // Never hand back a blocked result as complete; the lock and the report follow the stored
                        // record (an override or confirmation made since then, which is never overwritten here).
                        // A copy is returned so the cached result itself is never changed.
                        bool locked;
                        (cached, locked) = await FromStoreAsync(registration.JobId, cached);
                        stage = locked ? ProcessingStage.VerificationFailed : ProcessingStage.Completed;
                    }

                    return Ok(new
                    {
                        success = true,
                        jobId = registration.JobId,
                        duplicateOf = true,
                        stage = stage.ToString(),
                        result = cached
                    });
                }

                jobId = registration.JobId;
                _logger.LogInformation("🚀 Starting PDF processing with progress tracking: {FileName} (Job: {JobId})",
                    request.PdfFile.FileName, jobId);

                // Create job history record
                await _jobHistoryService.CreateJobAsync(
                    jobId,
                    request.PdfFile.FileName,
                    request.PdfFile.Length,
                    request.RotationAngle,
                    request.Order);

                string sourceFilePath;

                try
                {
                    var uploadsDir = _storage.EnsureCreated();

                    sourceFilePath = UploadPaths.ForUpload(uploadsDir, request.PdfFile.FileName);
                    using (var fileStream = new FileStream(sourceFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        await request.PdfFile.CopyToAsync(fileStream);
                    }
                }
                catch (Exception ex)
                {
                    if (fingerprint.HasValue)
                    {
                        _uploadReliabilityService.MarkJobFailed(fingerprint.Value, jobId, "Failed to save uploaded file");
                    }
                    _logger.LogError(ex, "Failed to persist uploaded file to disk for job {JobId}", jobId);
                    return StatusCode(500, new { success = false, message = "Failed to save uploaded file" });
                }

                var csvSource = request.CsvSource;
                var originalFileName = request.PdfFile.FileName;
                var rotationAngle = request.RotationAngle;
                var order = request.Order;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        // The request scope is gone by now: scoped services (DbContext) come from a fresh scope.
                        using var scope = _scopeFactory.CreateScope();
                        var processing = scope.ServiceProvider.GetRequiredService<IPdfProcessingService>();
                        var result = await processing.ProcessPdfWithProgressFromPath(
                            sourceFilePath,
                            originalFileName,
                            rotationAngle,
                            order,
                            jobId,
                            _progressService,
                            csvPath,
                            mode,
                            csvSource);

                        if (!result.Success)
                        {
                            // The service already reported the failure; do not overwrite it with Completed or cache it.
                            _progressService.FailJob(jobId, result.Message ?? "Processing failed");
                            if (fingerprint.HasValue)
                            {
                                _uploadReliabilityService.MarkJobFailed(fingerprint.Value, jobId, result.Message);
                            }
                            return;
                        }

                        if (result.DownloadLocked)
                        {
                            _progressService.BlockJob(jobId, result);
                        }
                        else
                        {
                            _progressService.CompleteJob(jobId, result);
                        }
                        if (fingerprint.HasValue)
                        {
                            _uploadReliabilityService.MarkJobCompleted(fingerprint.Value, jobId, result);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Background processing failed for job {JobId}", jobId);
                        // The service normally deletes the upload; if it never ran (e.g. scope resolution failed), do it here.
                        DeleteUpload(sourceFilePath);
                        _progressService.FailJob(jobId, ex.Message);
                        if (fingerprint.HasValue)
                        {
                            _uploadReliabilityService.MarkJobFailed(fingerprint.Value, jobId, ex.Message);
                        }
                    }
                });

                return Ok(new { success = true, jobId });
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrEmpty(jobId) && fingerprint.HasValue)
                {
                    _uploadReliabilityService.MarkJobFailed(fingerprint.Value, jobId, ex.Message);
                }

                _logger.LogError(ex, "Error starting PDF processing with progress");
                return StatusCode(500, new { success = false, message = "Failed to start processing" });
            }
        }

        private void DeleteUpload(string path)
        {
            try
            {
                if (System.IO.File.Exists(path))
                {
                    System.IO.File.Delete(path);
                    _logger.LogInformation("🗑️ Deleted upload of failed job: {FileName}", Path.GetFileName(path));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "⚠️ Failed to delete upload of failed job: {FilePath}", path);
            }
        }

        private static bool IsBlockedResult(PdfProcessingResponse result) =>
            result.DownloadLocked || result.Verification?.Outcome == VerificationOutcome.Blocked;

        /// <summary>
        /// For a job whose result was blocked: a copy of the cached result whose lock follows the stored record.
        /// Locked unless the record is no longer locked (an override, or a fixed-barcode confirmation that released
        /// it); no record or an unreadable store keeps it locked (fail closed). The copy carries the stored report,
        /// which is newer than the cached one after a confirmation; when the report alone cannot be read, the cached
        /// one is kept (the lock still follows the record).
        /// </summary>
        private async Task<(PdfProcessingResponse Result, bool Locked)> FromStoreAsync(string jobId, PdfProcessingResponse cached)
        {
            JobVerificationEntity? stored;
            try
            {
                stored = await _verificationStore.GetByJobAsync(jobId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not read verification record for job {JobId}; keeping it locked", jobId);
                return (cached.WithLock(true), true);
            }
            if (stored is null) return (cached.WithLock(true), true);

            var locked = IsLocked(stored);
            var result = cached.WithLock(locked);
            try
            {
                result.Verification = JobVerificationStore.ReadReport(stored);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stored verification report of job {JobId} cannot be read; showing the cached one", jobId);
            }
            return (result, locked);
        }

        [HttpGet("progress/{jobId}")]
        public async Task<IActionResult> GetProgress(string jobId)
        {
            var job = _progressService.GetJobStatus(jobId);
            if (job == null)
            {
                return NotFound(new { success = false, message = "Job not found" });
            }

            Response.Headers["Content-Type"] = "text/event-stream";
            Response.Headers["Cache-Control"] = "no-cache";
            Response.Headers["Connection"] = "keep-alive";
            Response.Headers["Access-Control-Allow-Origin"] = "*";

            var cancellationToken = HttpContext.RequestAborted;

            try
            {
                await foreach (var progress in _progressService.SubscribeToProgress(jobId, cancellationToken))
                {
                    var json = JsonSerializer.Serialize(progress, new JsonSerializerOptions
                    {
                        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                    });

                    var data = $"data: {json}\n\n";
                    var bytes = Encoding.UTF8.GetBytes(data);

                    await Response.Body.WriteAsync(bytes, cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);

                    // Check if processing is complete
                    if (Enum.TryParse<ProcessingStage>(progress.Stage, out var stage) && ProgressService.IsFinal(stage))
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Progress stream cancelled for job {JobId}", jobId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error streaming progress for job {JobId}", jobId);
            }

            return new EmptyResult();
        }

        /// <summary>
        /// Get job status and result
        /// </summary>
        /// <param name="jobId">Job ID</param>
        /// <returns>Job status</returns>
        [HttpGet("status/{jobId}")]
        public async Task<ActionResult<object>> GetJobStatus(string jobId)
        {
            var job = _progressService.GetJobStatus(jobId);
            if (job == null)
            {
                return NotFound(new { success = false, message = "Job not found" });
            }

            // A blocked result's lock state and report come from the store (an override or a fixed-barcode
            // confirmation changes them), never from the cache.
            var result = job.Result;
            var stage = job.Stage;
            if (result != null && IsBlockedResult(result))
            {
                bool locked;
                (result, locked) = await FromStoreAsync(jobId, result);
                if (!locked && stage == ProcessingStage.VerificationFailed) stage = ProcessingStage.Completed;
            }

            return Ok(new
            {
                success = true,
                jobId = job.JobId,
                stage = stage.ToString(),
                startTime = job.StartTime,
                endTime = job.EndTime,
                progress = job.Progress,
                result,
                error = job.ErrorMessage
            });
        }

        /// <summary>
        /// Download a job's output: the only download route (the former name-based /download/{filename} route
        /// is gone; it could serve an output mid-verification). Clean names repeat across jobs (same input,
        /// rotation and order), so the lock and the file are both resolved per job.
        /// 423 while verification blocks the job (until an override), 503 when the lock cannot be checked.
        /// </summary>
        [HttpGet("jobs/{jobId}/download")]
        public async Task<ActionResult> DownloadJob(string jobId)
        {
            JobVerificationEntity? record;
            try
            {
                record = await _verificationStore.GetByJobAsync(jobId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not read verification record for job {JobId}; download refused", jobId);
                return StoreUnavailable();
            }

            if (record != null && IsLocked(record))
            {
                return Locked(record);
            }

            var storedName = record?.OutputFileName;
            if (storedName == null)
            {
                // No record: storing a non-blocked result failed (a blocked one that cannot be stored fails the job
                // and deletes its output). The in-memory result still names the file, if it was not blocked.
                var result = _progressService.GetJobStatus(jobId)?.Result;
                if (result is { Success: true } && !IsBlockedResult(result))
                {
                    storedName = result.StoredFileName;
                }
            }

            var filePath = string.IsNullOrEmpty(storedName) ? null : _storage.PathOf(storedName);
            if (filePath == null || !System.IO.File.Exists(filePath))
            {
                return NotFound(new { success = false, message = "File not found or no longer available" });
            }

            return PhysicalFile(filePath, "application/pdf", GetCleanFilename(Path.GetFileName(filePath)), enableRangeProcessing: true);
        }

        private static bool IsLocked(JobVerificationEntity record) =>
            record.Outcome == nameof(VerificationOutcome.Blocked) && record.OverrideAt == null;

        private ObjectResult Locked(JobVerificationEntity record) =>
            StatusCode(StatusCodes.Status423Locked, new { success = false, locked = true, headline = HeadlineOf(record) });

        private ObjectResult StoreUnavailable() =>
            StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                success = false,
                message = "Verification records cannot be read right now; the download stays locked. Try again later."
            });

        private static string HeadlineOf(JobVerificationEntity record)
        {
            try
            {
                using var doc = JsonDocument.Parse(record.ReportJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("headline", out var headline)
                    && headline.ValueKind == JsonValueKind.String)
                {
                    return headline.GetString()!;
                }
            }
            catch (JsonException)
            {
                // fall through to the generic headline
            }
            return "Verification blocked this job";
        }

        private string GetCleanFilename(string guidFilename)
        {
            // Remove GUID prefix from filename
            // Format: {GUID}_{originalname}_A90_REV.pdf -> {originalname}_A90_REV.pdf
            var parts = guidFilename.Split('_', 2);
            return parts.Length > 1 ? parts[1] : guidFilename;
        }

        /// <summary>
        /// Get API health status
        /// </summary>
        /// <returns>Health status</returns>
        [HttpGet("health")]
        public ActionResult<object> Health()
        {
            return Ok(new
            {
                Status = "Healthy",
                Timestamp = DateTime.UtcNow,
                Service = "VDP Sheet Builder API with Performance Optimization"
            });
        }
    }
}
