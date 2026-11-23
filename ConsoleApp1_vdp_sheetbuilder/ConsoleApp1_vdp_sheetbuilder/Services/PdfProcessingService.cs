using System.Diagnostics;
using ConsoleApp1_vdp_sheetbuilder.Models;
using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;

namespace ConsoleApp1_vdp_sheetbuilder.Services
{
    public interface IPdfProcessingService
    {
        Task<PdfProcessingResponse> ProcessPdfAsync(IFormFile pdfFile, int rotationAngle, string order);
        Task<PdfProcessingResponse> ProcessPdfWithProgress(IFormFile pdfFile, int rotationAngle, string order, string jobId, IProgressService progressService);
        Task<PdfProcessingResponse> ProcessPdfWithProgressFromPath(string sourceFilePath, string originalFileName, int rotationAngle, string order, string jobId, IProgressService progressService);
    }

    /// <summary>
    /// Orchestrates a SheetBuilder job: file handling, progress, and response. The layout comes from
    /// <see cref="ImpositionPlanner"/>; the PDF work is done by the configured <see cref="IImpositionEngine"/>.
    /// </summary>
    public class PdfProcessingService : IPdfProcessingService
    {
        private readonly IWebHostEnvironment _environment;
        private readonly IImpositionEngine _engine;
        private readonly ILogger<PdfProcessingService> _logger;

        public PdfProcessingService(IWebHostEnvironment environment, IImpositionEngine engine, ILogger<PdfProcessingService> logger)
        {
            _environment = environment;
            _engine = engine;
            _logger = logger;
        }

        public async Task<PdfProcessingResponse> ProcessPdfAsync(IFormFile pdfFile, int rotationAngle, string order)
        {
            var sourceFilePath = await SaveUploadAsync(pdfFile);
            return Impose(sourceFilePath, pdfFile.FileName, rotationAngle, order, progress: null,
                "PDF processed and optimized successfully!");
        }

        public async Task<PdfProcessingResponse> ProcessPdfWithProgress(IFormFile pdfFile, int rotationAngle, string order, string jobId, IProgressService progressService)
        {
            var sourceFilePath = await SaveUploadAsync(pdfFile);
            return Impose(sourceFilePath, pdfFile.FileName, rotationAngle, order, new JobProgress(progressService, jobId),
                "PDF processed and optimized successfully with real-time progress!");
        }

        public Task<PdfProcessingResponse> ProcessPdfWithProgressFromPath(
            string sourceFilePath, string originalFileName, int rotationAngle, string order, string jobId, IProgressService progressService)
        {
            return Task.FromResult(Impose(sourceFilePath, originalFileName, rotationAngle, order, new JobProgress(progressService, jobId),
                "PDF processed and optimized successfully with real-time progress!"));
        }

        private async Task<string> SaveUploadAsync(IFormFile pdfFile)
        {
            var uploadsDir = Path.Combine(_environment.WebRootPath, "uploads");
            Directory.CreateDirectory(uploadsDir);
            var sourceFilePath = Path.Combine(uploadsDir, $"{Guid.NewGuid()}_{pdfFile.FileName}");
            using var stream = new FileStream(sourceFilePath, FileMode.Create, FileAccess.Write);
            await pdfFile.CopyToAsync(stream);
            return sourceFilePath;
        }

        /// <summary>Imposes the source next to itself as {name}_A{rotation}_{ORDER}.pdf, then deletes the source.</summary>
        private PdfProcessingResponse Impose(string sourceFilePath, string originalFileName, int rotationAngle, string order,
            JobProgress? progress, string successMessage)
        {
            var stopwatch = Stopwatch.StartNew();
            var response = new PdfProcessingResponse();

            try
            {
                progress?.Stage(ProcessingStage.Initializing, "Setting up processing environment...");

                bool reverseOrder = order.Equals("Rev", StringComparison.OrdinalIgnoreCase);
                string postfix = $"A{rotationAngle}_{order.ToUpper()}";
                string directory = Path.GetDirectoryName(sourceFilePath)!;
                string outputFilePath = Path.Combine(directory,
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

                progress?.Stage(ProcessingStage.Finalizing, "Preparing download and cleanup...");

                var cleanFileName = $"{Path.GetFileNameWithoutExtension(originalFileName)}_{postfix}{Path.GetExtension(originalFileName)}";
                response.Success = true;
                response.Message = successMessage;
                response.OutputFileName = cleanFileName;
                response.DownloadUrl = $"/api/pdf/download/{Uri.EscapeDataString(cleanFileName)}";
                _logger.LogInformation("PDF with custom-sized pages created successfully! Output file: {OutputFilePath}", outputFilePath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing PDF");
                response.Success = false;
                response.Message = $"Error processing PDF: {ex.Message}";
                progress?.Fail(ex.Message);
            }
            finally
            {
                stopwatch.Stop();
                response.ProcessingTimeSpan = stopwatch.Elapsed;
                SafeDeleteFile(sourceFilePath, "source file");
            }

            return response;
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
