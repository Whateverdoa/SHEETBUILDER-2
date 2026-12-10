using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ConsoleApp1_vdp_sheetbuilder.Controllers;
using ConsoleApp1_vdp_sheetbuilder.Data.Entities;
using ConsoleApp1_vdp_sheetbuilder.Models;
using ConsoleApp1_vdp_sheetbuilder.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests;

public class DownloadFileTests
{
    private const string OriginalName = "sample_A180_REV.pdf";

    [Fact]
    public async Task DownloadJob_ServesThatJobsStoredFile_UnderCleanName()
    {
        var storage = CreateTempStorage();
        try
        {
            var storedPath = Store(storage, out var storedName);
            Store(storage, out _); // another job, same clean name
            var store = new StubStore { Record = Record("j1", storedName, "Passed") };

            var result = await CreateController(storage, store).DownloadJob("j1");

            var physicalFile = Assert.IsType<PhysicalFileResult>(result);
            Assert.Equal(storedPath, physicalFile.FileName);
            Assert.Equal(OriginalName, physicalFile.FileDownloadName);
            Assert.Equal("application/pdf", physicalFile.ContentType);
        }
        finally
        {
            Cleanup(storage);
        }
    }

    [Fact]
    public async Task DownloadJob_Blocked_Returns423_UntilOverride()
    {
        var storage = CreateTempStorage();
        try
        {
            Store(storage, out var storedName);
            var record = Record("j1", storedName, "Blocked");
            var store = new StubStore { Record = record };

            var result = await CreateController(storage, store).DownloadJob("j1");

            var locked = Assert.IsType<ObjectResult>(result);
            Assert.Equal(423, locked.StatusCode);
            Assert.Contains("2 wrong barcodes", System.Text.Json.JsonSerializer.Serialize(locked.Value));

            record.OverrideAt = DateTime.UtcNow;
            Assert.IsType<PhysicalFileResult>(await CreateController(storage, store).DownloadJob("j1"));
        }
        finally
        {
            Cleanup(storage);
        }
    }

    [Fact]
    public async Task DownloadJob_StoreUnreadable_Returns503()
    {
        var storage = CreateTempStorage();
        try
        {
            Store(storage, out _);

            var result = await CreateController(storage, new StubStore { Throw = true }).DownloadJob("j1");

            Assert.Equal(503, Assert.IsType<ObjectResult>(result).StatusCode);
        }
        finally
        {
            Cleanup(storage);
        }
    }

    [Fact]
    public async Task DownloadJob_NoRecordNoResult_Returns404()
    {
        var storage = CreateTempStorage();
        try
        {
            Store(storage, out _);

            var result = await CreateController(storage).DownloadJob("j1");

            Assert.IsType<NotFoundObjectResult>(result);
        }
        finally
        {
            Cleanup(storage);
        }
    }

    [Fact]
    public void LegacyFilenameRoute_IsGone()
    {
        Assert.Null(typeof(PdfController).GetMethod("DownloadFile"));
    }

    private static JobVerificationEntity Record(string jobId, string storedName, string outcome) => new()
    {
        JobId = jobId, OutputFileName = storedName, Outcome = outcome,
        ReportJson = "{\"headline\":\"2 wrong barcodes\"}"
    };

    [Fact]
    public void Storage_InsideWebRoot_IsRefused()
    {
        var web = Path.Combine(Path.GetTempPath(), "sheetbuilder-tests", Guid.NewGuid().ToString("N"), "wwwroot");
        Assert.Throws<InvalidOperationException>(() =>
            JobFileStorage.Create(new FileStorageOptions { StorageDirectory = Path.Combine(web, "uploads") }, "/app", web));
        var ok = JobFileStorage.Create(new FileStorageOptions(), "/app", web);
        Assert.Equal(Path.GetFullPath("/app/Data/files"), ok.Root);
    }

    private static string Store(string storage, out string storedName)
    {
        storedName = $"{Guid.NewGuid()}_{OriginalName}";
        var storedPath = Path.Combine(storage, storedName);
        File.WriteAllText(storedPath, "test");
        return storedPath;
    }

    private static string CreateTempStorage()
    {
        var storage = Path.Combine(Path.GetTempPath(), "sheetbuilder-tests", Guid.NewGuid().ToString("N"), "files");
        Directory.CreateDirectory(storage);
        return storage;
    }

    private static void Cleanup(string storage)
    {
        var basePath = Path.GetDirectoryName(storage);
        if (!string.IsNullOrEmpty(basePath) && Directory.Exists(basePath))
        {
            Directory.Delete(basePath, recursive: true);
        }
    }

    private static PdfController CreateController(string storage, IJobVerificationStore? store = null)
    {
        var controller = new PdfController(
            new StubPdfProcessingService(),
            new StubProgressService(),
            new StubUploadReliabilityService(),
            new StubJobHistoryService(),
            NullLogger<PdfController>.Instance,
            new JobFileStorage(storage),
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            store ?? new StubStore(),
            Options.Create(new VerificationOptions()));

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };

        return controller;
    }

    private sealed class StubStore : IJobVerificationStore
    {
        public JobVerificationEntity? Record { get; init; }
        public bool Throw { get; init; }

        public Task SaveAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report) => Task.CompletedTask;
        public Task<JobVerificationEntity?> GetByJobAsync(string jobId) =>
            Throw ? throw new InvalidOperationException("db down") : Task.FromResult(Record?.JobId == jobId ? Record : null);
        public Task<JobVerificationEntity?> GetByOutputFileAsync(string outputFileName)
        {
            if (Throw) throw new InvalidOperationException("db down");
            return Task.FromResult(Record?.OutputFileName == outputFileName ? Record : null);
        }
        public Task<bool> OverrideAsync(string jobId, string reason) => Task.FromResult(false);
        public Task<IReadOnlyList<FixedBarcodeApproval>> GetApprovalsAsync(string scope) =>
            Task.FromResult<IReadOnlyList<FixedBarcodeApproval>>(Array.Empty<FixedBarcodeApproval>());
        public Task<ConfirmFixedResult> ConfirmFixedBarcodesAsync(string jobId, string scope, string name, string reason) =>
            Task.FromResult(new ConfirmFixedResult(ConfirmFixedStatus.NotFound, null));
    }

    private sealed class StubPdfProcessingService : IPdfProcessingService
    {
        public Task<PdfProcessingResponse> ProcessPdfAsync(IFormFile pdfFile, int rotationAngle, string order, string? csvPath, VerificationMode mode, string? csvSource = null) => throw new NotImplementedException();
        public Task<PdfProcessingResponse> ProcessPdfWithProgress(IFormFile pdfFile, int rotationAngle, string order, string jobId, IProgressService progressService, string? csvPath, VerificationMode mode, string? csvSource = null) => throw new NotImplementedException();
        public Task<PdfProcessingResponse> ProcessPdfWithProgressFromPath(string sourceFilePath, string originalFileName, int rotationAngle, string order, string jobId, IProgressService progressService, string? csvPath, VerificationMode mode, string? csvSource = null) => throw new NotImplementedException();
    }

    private sealed class StubProgressService : IProgressService
    {
        public string CreateJob() => throw new NotImplementedException();
        public void UpdateProgress(string jobId, ProcessingProgress progress) => throw new NotImplementedException();
        public void UpdateStage(string jobId, ProcessingStage stage, string operation = "") => throw new NotImplementedException();
        public void CompleteJob(string jobId, PdfProcessingResponse result) => throw new NotImplementedException();
        public void BlockJob(string jobId, PdfProcessingResponse result) => throw new NotImplementedException();
        public void FailJob(string jobId, string errorMessage) => throw new NotImplementedException();
        public JobStatus? GetJobStatus(string jobId) => null;
        public IAsyncEnumerable<ProcessingProgress> SubscribeToProgress(string jobId, CancellationToken cancellationToken) => throw new NotImplementedException();
        public void CleanupOldJobs() => throw new NotImplementedException();
    }

    private sealed class StubUploadReliabilityService : IUploadReliabilityService
    {
        public UploadReliabilityOptions Options { get; } = new();

        public JobRegistrationOutcome RegisterOrResolveJob(UploadFingerprint fingerprint, Func<string> jobFactory) => throw new NotImplementedException();
        public void MarkJobCompleted(UploadFingerprint fingerprint, string jobId, PdfProcessingResponse result) => throw new NotImplementedException();
        public void MarkJobFailed(UploadFingerprint fingerprint, string jobId, string? error = null) => throw new NotImplementedException();
        public bool ShouldBlockLegacyEndpoint(long fileSizeBytes) => throw new NotImplementedException();
    }

    private sealed class StubJobHistoryService : IJobHistoryService
    {
        public Task<Data.Entities.JobHistoryEntity> CreateJobAsync(string jobId, string? fileName, long fileSizeBytes, int rotationAngle, string order) => Task.FromResult(new Data.Entities.JobHistoryEntity());
        public Task UpdateJobProgressAsync(string jobId, ProcessingProgress progress) => Task.CompletedTask;
        public Task CompleteJobAsync(string jobId, PdfProcessingResponse result) => Task.CompletedTask;
        public Task FailJobAsync(string jobId, string errorMessage) => Task.CompletedTask;
        public Task<Data.Entities.JobHistoryEntity?> GetJobAsync(string jobId) => Task.FromResult<Data.Entities.JobHistoryEntity?>(null);
        public Task<List<Data.Entities.JobHistoryEntity>> GetJobsInRangeAsync(DateTime startDate, DateTime endDate) => Task.FromResult(new List<Data.Entities.JobHistoryEntity>());
        public Task<Data.Entities.DailyStatsEntity> CalculateDailyStatsAsync(DateOnly date) => Task.FromResult(new Data.Entities.DailyStatsEntity());
        public Task RecordCleanupAsync(int filesDeleted, long bytesFreed, int filesScanned) => Task.CompletedTask;
    }
}
