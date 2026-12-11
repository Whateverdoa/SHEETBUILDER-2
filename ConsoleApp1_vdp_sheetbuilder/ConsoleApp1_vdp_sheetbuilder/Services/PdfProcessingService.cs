using System.Diagnostics;
using ConsoleApp1_vdp_sheetbuilder.Models;
using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using Microsoft.Extensions.Options;

namespace ConsoleApp1_vdp_sheetbuilder.Services
{
    public interface IPdfProcessingService
    {
        // csvSource: who chose csvPath ("lookup" or "operator", see Shadow.CsvSources); only Shadow uses it.
        Task<PdfProcessingResponse> ProcessPdfAsync(IFormFile pdfFile, int rotationAngle, string order,
            string? csvPath, VerificationMode mode, string? csvSource = null);
        Task<PdfProcessingResponse> ProcessPdfWithProgress(IFormFile pdfFile, int rotationAngle, string order, string jobId,
            IProgressService progressService, string? csvPath, VerificationMode mode, string? csvSource = null);
        Task<PdfProcessingResponse> ProcessPdfWithProgressFromPath(string sourceFilePath, string originalFileName, int rotationAngle,
            string order, string jobId, IProgressService progressService, string? csvPath, VerificationMode mode,
            string? csvSource = null);
    }

    /// <summary>
    /// Orchestrates a SheetBuilder job: file handling, progress, and response. The layout comes from
    /// <see cref="ImpositionPlanner"/>; the PDF work is done by the configured <see cref="IImpositionEngine"/>.
    /// After imposition the uploaded PDF is verified against its CSV (when one is given and the mode is not Off)
    /// and the result is stored; a Blocked outcome sets <see cref="PdfProcessingResponse.DownloadLocked"/>.
    /// <paramref name="csvPath"/> arguments are expected to be resolved and confined to CermRoot by the caller.
    /// </summary>
    public class PdfProcessingService : IPdfProcessingService
    {
        private readonly JobFileStorage _storage;
        private readonly IImpositionEngine _engine;
        private readonly ILogger<PdfProcessingService> _logger;
        private readonly IPageInspectorFactory _inspectors;
        private readonly IJobVerificationStore _verificationStore;
        private readonly VerificationOptions _verification;
        private readonly Shadow.ShadowSpool? _shadow;

        public PdfProcessingService(JobFileStorage storage, IImpositionEngine engine, ILogger<PdfProcessingService> logger,
            IPageInspectorFactory inspectors, IJobVerificationStore verificationStore, IOptions<VerificationOptions> verification,
            Shadow.ShadowSpool? shadow = null)
        {
            _shadow = shadow;
            _storage = storage;
            _engine = engine;
            _logger = logger;
            _inspectors = inspectors;
            _verificationStore = verificationStore;
            _verification = verification.Value;
        }

        public async Task<PdfProcessingResponse> ProcessPdfAsync(IFormFile pdfFile, int rotationAngle, string order,
            string? csvPath, VerificationMode mode, string? csvSource = null)
        {
            var sourceFilePath = await SaveUploadAsync(pdfFile);
            var jobId = Guid.NewGuid().ToString("N")[..12];
            return await ImposeAsync(sourceFilePath, pdfFile.FileName, rotationAngle, order, jobId, progress: null,
                csvPath, mode, "PDF processed and optimized successfully!", csvSource);
        }

        public async Task<PdfProcessingResponse> ProcessPdfWithProgress(IFormFile pdfFile, int rotationAngle, string order, string jobId,
            IProgressService progressService, string? csvPath, VerificationMode mode, string? csvSource = null)
        {
            var sourceFilePath = await SaveUploadAsync(pdfFile);
            return await ImposeAsync(sourceFilePath, pdfFile.FileName, rotationAngle, order, jobId, new JobProgress(progressService, jobId),
                csvPath, mode, "PDF processed and optimized successfully with real-time progress!", csvSource);
        }

        public Task<PdfProcessingResponse> ProcessPdfWithProgressFromPath(string sourceFilePath, string originalFileName, int rotationAngle,
            string order, string jobId, IProgressService progressService, string? csvPath, VerificationMode mode,
            string? csvSource = null)
        {
            return ImposeAsync(sourceFilePath, originalFileName, rotationAngle, order, jobId, new JobProgress(progressService, jobId),
                csvPath, mode, "PDF processed and optimized successfully with real-time progress!", csvSource);
        }

        private async Task<string> SaveUploadAsync(IFormFile pdfFile)
        {
            var uploadsDir = _storage.EnsureCreated();
            var sourceFilePath = UploadPaths.ForUpload(uploadsDir, pdfFile.FileName);
            using var stream = new FileStream(sourceFilePath, FileMode.Create, FileAccess.Write);
            await pdfFile.CopyToAsync(stream);
            return sourceFilePath;
        }

        /// <summary>
        /// Imposes the source next to itself as {name}_A{rotation}_{ORDER}.pdf, verifies the source against the CSV,
        /// then deletes the source.
        /// </summary>
        private async Task<PdfProcessingResponse> ImposeAsync(string sourceFilePath, string originalFileName, int rotationAngle,
            string order, string jobId, JobProgress? progress, string? csvPath, VerificationMode mode, string successMessage,
            string? csvSource)
        {
            var stopwatch = Stopwatch.StartNew();
            var response = new PdfProcessingResponse();
            string? outputFilePath = null;
            mode = VerificationModes.Normalize(mode);

            try
            {
                progress?.Stage(ProcessingStage.Initializing, "Setting up processing environment...");

                bool reverseOrder = order.Equals("Rev", StringComparison.OrdinalIgnoreCase);
                string postfix = $"A{rotationAngle}_{order.ToUpper()}";
                string directory = Path.GetDirectoryName(sourceFilePath)!;
                outputFilePath = Path.Combine(directory,
                    $"{Path.GetFileNameWithoutExtension(sourceFilePath)}_{postfix}{Path.GetExtension(sourceFilePath)}");

                progress?.Stage(ProcessingStage.PreparingDimensions, "Analyzing document structure...");
                _logger.LogInformation("Opening source PDF document with {Engine} engine: {SourceFilePath}", _engine.Name, sourceFilePath);

                using (var source = _engine.OpenSource(sourceFilePath))
                {
                    int totalPages = source.PageBoxes.Count;
                    var plan = ImpositionPlanner.Create(source.PageBoxes, rotationAngle, reverseOrder);
                    _logger.LogInformation("Source document has {TotalPages} pages → {Sheets} sheets, standard sheet height {HeightMm:F1}mm",
                        totalPages, plan.Sheets.Count, plan.Sheets.Count > 0 ? plan.Sheets[0].Height * 25.4 / 72 : 0);

                    progress?.Stage(ProcessingStage.ProcessingPages, "Processing pages with optimized performance...");
                    int reportInterval = Math.Max(10, totalPages / 50);
                    int nextReport = 0;

                    source.Impose(plan, outputFilePath, (sheetsDone, pagesPlaced) =>
                    {
                        if (progress != null && pagesPlaced >= nextReport)
                        {
                            nextReport = pagesPlaced + reportInterval;
                            progress.Pages(pagesPlaced, totalPages, sheetsDone, stopwatch.Elapsed);
                        }
                    });

                    progress?.Stage(ProcessingStage.OptimizingOutput, "Finalizing optimized PDF output...");
                    var seconds = stopwatch.Elapsed.TotalSeconds;
                    _logger.LogInformation("✅ Optimized processing complete: {TotalPages} pages → {OutputPages} sheets in {ProcessingTime:F1}s ({Speed:F1} pages/sec)",
                        totalPages, plan.Sheets.Count, seconds, totalPages / seconds);

                    response.InputPages = totalPages;
                    response.OutputPages = plan.Sheets.Count;
                }

                var cleanFileName = $"{Path.GetFileNameWithoutExtension(originalFileName)}_{postfix}{Path.GetExtension(originalFileName)}";

                // The source must still exist here: verification reads the uploaded VDP PDF, not the sheets.
                // Shadow (default): no inline check; the job is unlocked and the source goes to the background worker.
                var shadow = _verification.Policy == VerificationPolicy.Shadow;
                var report = shadow
                    ? new VerificationReport(VerificationOutcome.NotChecked,
                        "Not checked here: verified in the background (Shadow, advisory only)", mode, 0, response.InputPages, 0,
                        Array.Empty<LaneFinding>(), Array.Empty<RowProblem>())
                    { NotCheckedReason = NotCheckedReasons.Shadow, CsvPath = RelativeCsvPath(csvPath) }
                    : Verify(sourceFilePath, response.InputPages, csvPath, mode, progress,
                        await LoadApprovalsAsync(jobId, csvPath, mode)) with { CsvPath = RelativeCsvPath(csvPath) };
                // The record is keyed by job and names the physical output: clean names repeat across jobs.
                var storedFileName = Path.GetFileName(outputFilePath);
                await StoreAsync(jobId, csvPath, storedFileName, report);
                response.JobId = jobId;
                response.Verification = report;
                response.StoredFileName = storedFileName;
                response.DownloadLocked = report.Outcome == VerificationOutcome.Blocked;
                if (shadow) StageForShadow(jobId, sourceFilePath, originalFileName, csvPath, csvSource);

                progress?.Stage(ProcessingStage.Finalizing, "Preparing download and cleanup...");

                response.Success = true;
                response.Message = successMessage;
                response.OutputFileName = cleanFileName;
                response.DownloadUrl = response.DownloadLocked ? null : PdfProcessingResponse.JobDownloadUrl(jobId);
                _logger.LogInformation("PDF with custom-sized pages created successfully! Output file: {OutputFilePath}", outputFilePath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing PDF");
                response.Success = false;
                response.Message = $"Error processing PDF: {ex.Message}";
                progress?.Fail(ex.Message);
                // A failed job leaves no output behind, so a missing verification record never means
                // "blocked but unrecorded" (the download lock treats no record as not blocked).
                if (outputFilePath != null) SafeDeleteFile(outputFilePath, "output of failed job");
            }
            finally
            {
                stopwatch.Stop();
                response.ProcessingTimeSpan = stopwatch.Elapsed;
                SafeDeleteFile(sourceFilePath, "source file");
            }

            return response;
        }

        /// <summary>
        /// Hands the uploaded PDF to the Shadow worker once the output is registered. Never fails the job: a full spool
        /// or a staging error is recorded for the coverage report and the source is cleaned up as usual.
        /// </summary>
        private void StageForShadow(string jobId, string sourceFilePath, string originalFileName, string? csvPath, string? csvSource)
        {
            if (_shadow is null)
            {
                _logger.LogWarning("Shadow policy without a Shadow spool: job {JobId} is not verified in the background", jobId);
                return;
            }
            try
            {
                var staged = _shadow.Stage(jobId, sourceFilePath, originalFileName, csvPath, VerificationPolicy.Shadow, csvSource);
                _logger.LogInformation("Shadow job {JobId}: {Staged}", jobId, staged);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Shadow job {JobId}: staging failed; the job itself is unaffected", jobId);
                try { _shadow.RecordFailedStage(jobId, originalFileName, ex.Message); }
                catch (Exception inner) { _logger.LogError(inner, "Shadow job {JobId}: could not record the staging failure", jobId); }
            }
        }

        // Reports name the CSV relative to CermRoot so no absolute server path reaches the browser.
        private string? RelativeCsvPath(string? csvPath)
        {
            if (string.IsNullOrWhiteSpace(csvPath)) return null;
            var root = _verification.CermRoot;
            if (!string.IsNullOrWhiteSpace(root))
            {
                var relative = Path.GetRelativePath(root, csvPath);
                if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                    return relative.Replace('\\', '/');
            }
            return Path.GetFileName(csvPath);
        }

        /// <summary>
        /// The fixed-barcode approvals of the job's customer/format scope. When they cannot be read the job is
        /// verified without any (fail closed: an unconfirmed fixed barcode then blocks).
        /// </summary>
        private async Task<IReadOnlyCollection<FixedBarcodeApproval>> LoadApprovalsAsync(string jobId, string? csvPath, VerificationMode mode)
        {
            if (mode == VerificationMode.Off || string.IsNullOrWhiteSpace(csvPath)) return Array.Empty<FixedBarcodeApproval>();
            var scope = CermScope.For(_verification.CermRoot, csvPath, jobId);
            try
            {
                return await _verificationStore.GetApprovalsAsync(scope);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fixed-barcode approvals for {Scope} could not be read; verifying job {JobId} without them",
                    scope, jobId);
                return Array.Empty<FixedBarcodeApproval>();
            }
        }

        private VerificationReport Verify(string sourceFilePath, int pdfPages, string? csvPath, VerificationMode mode,
            JobProgress? progress, IReadOnlyCollection<FixedBarcodeApproval> approvals)
        {
            VerificationReport Ended(VerificationOutcome outcome, string headline, int csvRows = 0, string? reason = null) =>
                new(outcome, headline, mode, csvRows, pdfPages, 0, Array.Empty<LaneFinding>(), Array.Empty<RowProblem>())
                    { NotCheckedReason = reason };

            if (mode == VerificationMode.Off)
                return Ended(VerificationOutcome.NotChecked, "Not checked: verification is off", reason: NotCheckedReasons.Off);
            if (string.IsNullOrWhiteSpace(csvPath))
                return Ended(VerificationOutcome.NotChecked, "Not checked: no CSV chosen", reason: NotCheckedReasons.NoCsv);

            progress?.Stage(ProcessingStage.Verifying, $"Checking barcodes against {Path.GetFileName(csvPath)}...");

            VerificationCsv csv;
            try
            {
                var read = VerificationCsv.Read(csvPath);
                if (read.Csv is null)
                {
                    // Readable, but not a layout the check understands: say so instead of blocking (decision D2).
                    _logger.LogInformation("Verification CSV layout not supported ({Reason}): {CsvPath}", read.ReasonCode, csvPath);
                    return Ended(VerificationOutcome.NotChecked, read.Headline!, reason: read.ReasonCode);
                }
                csv = read.Csv;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                // An operator-chosen CSV that cannot be read must not pass silently as "not checked".
                _logger.LogWarning(ex, "Verification CSV could not be read: {CsvPath}", csvPath);
                return Ended(VerificationOutcome.Blocked, $"CSV could not be read: {ex.Message}");
            }

            try
            {
                var stopwatch = Stopwatch.StartNew();
                var report = CsvVerifier.Verify(csv, () => _inspectors.Open(sourceFilePath), mode, _verification,
                    (done, total) => progress?.Verifying(done, total, stopwatch.Elapsed),
                    Math.Max(1, _verification.MaxDegreeOfParallelism), approvals);
                _logger.LogInformation("🔎 Verification {Outcome} in {Seconds:F1}s ({Mode}, {Rows} rows): {Headline}",
                    report.Outcome, stopwatch.Elapsed.TotalSeconds, mode, report.RowsChecked, report.Headline);
                return report;
            }
            catch (Exception ex)
            {
                // Fail closed: a check that could not run must not look like a pass.
                _logger.LogError(ex, "Verification could not run for {CsvPath}", csvPath);
                return Ended(VerificationOutcome.Blocked, $"Verification could not run: {ex.Message}", csv.RowCount);
            }
        }

        /// <summary>
        /// Stores the report. A job that already has an override is never re-saved (its audit trail is kept).
        /// A Blocked report that cannot be stored fails the job, since the download lock depends on the store.
        /// </summary>
        private async Task StoreAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report)
        {
            try
            {
                var existing = await _verificationStore.GetByJobAsync(jobId);
                if (existing?.OverrideAt != null)
                {
                    _logger.LogWarning("Job {JobId} already has a verification override; stored result kept", jobId);
                    return;
                }
                await _verificationStore.SaveAsync(jobId, csvPath, outputFileName, report);
            }
            catch (Exception ex) when (report.Outcome != VerificationOutcome.Blocked)
            {
                _logger.LogError(ex, "Could not store verification result ({Outcome}) for job {JobId}", report.Outcome, jobId);
            }
        }

        private void SafeDeleteFile(string filePath, string fileType)
        {
            try
            {
                if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
                {
                    File.Delete(filePath);
                    _logger.LogDebug("🗑️ Deleted {FileType}: {FileName}", fileType, Path.GetFileName(filePath));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "⚠️ Failed to delete {FileType}: {FilePath}", fileType, filePath);
            }
        }

        /// <summary>Thin adapter from imposition progress to the job's progress feed.</summary>
        private sealed class JobProgress
        {
            private readonly IProgressService _service;
            private readonly string _jobId;
            private readonly long _memoryAtStart = GC.GetTotalMemory(false);

            public JobProgress(IProgressService service, string jobId)
            {
                _service = service;
                _jobId = jobId;
            }

            public void Stage(ProcessingStage stage, string message) => _service.UpdateStage(_jobId, stage, message);

            public void Fail(string message) => _service.FailJob(_jobId, message);

            /// <summary>Verification progress, mapped to 90–99 % after the imposition's 10–90 %.</summary>
            public void Verifying(int rowsDone, int rowsTotal, TimeSpan elapsed)
            {
                var perSecond = rowsDone / Math.Max(elapsed.TotalSeconds, 0.001);
                _service.UpdateProgress(_jobId, new ProcessingProgress
                {
                    JobId = _jobId,
                    Stage = nameof(ProcessingStage.Verifying),
                    CurrentPage = rowsDone,
                    TotalPages = rowsTotal,
                    PercentageComplete = 90 + (rowsDone * 9f / Math.Max(rowsTotal, 1)),
                    PagesPerSecond = perSecond,
                    EstimatedTimeRemaining = TimeSpan.FromSeconds((rowsTotal - rowsDone) / Math.Max(perSecond, 0.1)),
                    ElapsedTime = elapsed,
                    CurrentOperation = $"Checking barcodes (row {rowsDone} of {rowsTotal})"
                });
            }

            public void Pages(int pagesPlaced, int totalPages, int sheetsDone, TimeSpan elapsed)
            {
                var pagesPerSecond = pagesPlaced / Math.Max(elapsed.TotalSeconds, 0.001);
                var etaSeconds = (totalPages - pagesPlaced) / Math.Max(pagesPerSecond, 0.1);
                _service.UpdateProgress(_jobId, new ProcessingProgress
                {
                    JobId = _jobId,
                    Stage = "ProcessingPages",
                    CurrentPage = pagesPlaced,
                    TotalPages = totalPages,
                    PercentageComplete = 10 + (pagesPlaced * 80 / Math.Max(totalPages, 1)),
                    PagesPerSecond = pagesPerSecond,
                    EstimatedTimeRemaining = TimeSpan.FromSeconds(etaSeconds),
                    ElapsedTime = elapsed,
                    CurrentOperation = $"Processing pages (Sheet {sheetsDone})",
                    Performance = new PerformanceMetrics
                    {
                        MemoryUsageMB = (GC.GetTotalMemory(false) - _memoryAtStart) / 1024 / 1024,
                        CacheMissCount = pagesPlaced, // every page is copied exactly once
                        SheetsGenerated = sheetsDone
                    }
                });
            }
        }
    }
}
