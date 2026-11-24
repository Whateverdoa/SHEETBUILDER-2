using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ConsoleApp1_vdp_sheetbuilder.Data.Entities;
using ConsoleApp1_vdp_sheetbuilder.Models;
using ConsoleApp1_vdp_sheetbuilder.Services;
using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using ConsoleApp1_vdp_sheetbuilder.Tests.Infrastructure;
using iText.Barcodes;
using iText.IO.Font.Constants;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

/// <summary>
/// Verification inside the job: after imposition the uploaded VDP PDF is checked against its CSV;
/// a mismatch ends the job as VerificationFailed with a locked download (sheets are still produced).
/// </summary>
public sealed class VerificationPipelineTests : IDisposable
{
    private const int Pages = 4;
    private const int Lanes = 2;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _work = Path.Combine(Path.GetTempPath(), "verify-pipeline-" + Guid.NewGuid().ToString("N"));
    private readonly string _cermRoot;

    public VerificationPipelineTests()
    {
        _cermRoot = Path.Combine(_work, "cerm");
        Directory.CreateDirectory(Path.Combine(_cermRoot, "Klant", "Formaat", "J1", "csv"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { }
    }

    // ---------- fixtures ----------

    private static string V(int row, int lane) => $"D{lane}64{row:D4}";

    /// <summary>VDP PDF: page r has, per lane k (left to right), a Code 128 and the printed value.
    /// valueOf(r, k) decides what is printed in lane k of page r.</summary>
    private static void WriteVdpPdf(string path, Func<int, int, string> valueOf)
    {
        using var doc = new PdfDocument(new PdfWriter(path));
        var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
        for (var r = 1; r <= Pages; r++)
        {
            var page = doc.AddNewPage(new iText.Kernel.Geom.PageSize(595, 200));
            var canvas = new PdfCanvas(page);
            for (var k = 1; k <= Lanes; k++)
            {
                var x = 40 + (k - 1) * 280;
                var value = valueOf(r, k);
                var bc = new Barcode128(doc);
                bc.SetCode(value); bc.SetCodeType(Barcode128.CODE128); bc.SetBarHeight(50); bc.SetX(1.4f); bc.SetFont(null);
                canvas.AddXObjectAt(bc.CreateFormXObject(ColorConstants.BLACK, null, doc), x, 90);
                canvas.BeginText().SetFontAndSize(font, 12).MoveText(x, 60).ShowText(value).EndText();
            }
        }
    }

    private string WriteCsv(string name = "J1_vdp1.csv")
    {
        var sb = new StringBuilder("Kolom_1,pdf_1,omschrijving_1,Kolom_2,pdf_2,omschrijving_2\n");
        for (var r = 1; r <= Pages; r++)
            sb.Append($"{V(r, 1)},leeg.pdf,rol 1,{V(r, 2)},leeg.pdf,rol 2\n");
        var path = Path.Combine(_cermRoot, "Klant", "Formaat", "J1", "csv", name);
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    private string MatchingPdf(string name = "J1_vdp1.pdf")
    {
        var path = Path.Combine(_work, name);
        WriteVdpPdf(path, V);
        return path;
    }

    /// <summary>Lane 2 carries Kolom_1: the classic wrong-link error.</summary>
    private string MislinkedPdf(string name = "J1_vdp1.pdf")
    {
        var path = Path.Combine(_work, name);
        WriteVdpPdf(path, (r, k) => V(r, 1));
        return path;
    }

    // ---------- direct service harness ----------

    private sealed class MemoryStore : IJobVerificationStore
    {
        public Dictionary<string, (string? CsvPath, string Output, VerificationReport Report)> Saved { get; } = new();
        public Task SaveAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report)
        {
            Saved[jobId] = (csvPath, outputFileName, report);
            return Task.CompletedTask;
        }
        public Task<JobVerificationEntity?> GetByJobAsync(string jobId) => Task.FromResult<JobVerificationEntity?>(null);
        public Task<JobVerificationEntity?> GetByOutputFileAsync(string outputFileName) => Task.FromResult<JobVerificationEntity?>(null);
        public Task<bool> OverrideAsync(string jobId, string reason) => Task.FromResult(false);
        public Task<IReadOnlyList<FixedBarcodeApproval>> GetApprovalsAsync(string scope) =>
            Task.FromResult<IReadOnlyList<FixedBarcodeApproval>>(Array.Empty<FixedBarcodeApproval>());
        public Task<ConfirmFixedResult> ConfirmFixedBarcodesAsync(string jobId, string scope, string name, string reason) =>
            Task.FromResult(new ConfirmFixedResult(ConfirmFixedStatus.NotFound, null));
    }

    private sealed class WatchingFactory : IPageInspectorFactory
    {
        private readonly PdfPageInspectorFactory _real = new();
        public List<bool> SourceExistedOnOpen { get; } = new();
        public IPageInspector Open(string pdfPath)
        {
            SourceExistedOnOpen.Add(File.Exists(pdfPath));
            return _real.Open(pdfPath);
        }
    }

    private sealed class RecordingProgress : IProgressService
    {
        private readonly ProgressService _inner = new(NullLogger<ProgressService>.Instance);
        public List<ProcessingStage> Stages { get; } = new();
        public List<ProcessingProgress> Updates { get; } = new();
        public string CreateJob() => _inner.CreateJob();
        public void UpdateProgress(string jobId, ProcessingProgress progress)
        {
            Updates.Add(new ProcessingProgress { Stage = progress.Stage, PercentageComplete = progress.PercentageComplete });
            _inner.UpdateProgress(jobId, progress);
        }
        public void UpdateStage(string jobId, ProcessingStage stage, string operation = "")
        {
            Stages.Add(stage);
            _inner.UpdateStage(jobId, stage, operation);
        }
        public void CompleteJob(string jobId, PdfProcessingResponse result) => _inner.CompleteJob(jobId, result);
        public void BlockJob(string jobId, PdfProcessingResponse result) => _inner.BlockJob(jobId, result);
        public void FailJob(string jobId, string errorMessage) => _inner.FailJob(jobId, errorMessage);
        public JobStatus? GetJobStatus(string jobId) => _inner.GetJobStatus(jobId);
        public IAsyncEnumerable<ProcessingProgress> SubscribeToProgress(string jobId, CancellationToken cancellationToken) =>
            _inner.SubscribeToProgress(jobId, cancellationToken);
        public void CleanupOldJobs() => _inner.CleanupOldJobs();
    }

    private sealed class ThrowingStore : IJobVerificationStore
    {
        public Task SaveAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report) =>
            throw new InvalidOperationException("database is down");
        public Task<JobVerificationEntity?> GetByJobAsync(string jobId) => Task.FromResult<JobVerificationEntity?>(null);
        public Task<JobVerificationEntity?> GetByOutputFileAsync(string outputFileName) => Task.FromResult<JobVerificationEntity?>(null);
        public Task<bool> OverrideAsync(string jobId, string reason) => Task.FromResult(false);
        public Task<IReadOnlyList<FixedBarcodeApproval>> GetApprovalsAsync(string scope) =>
            Task.FromResult<IReadOnlyList<FixedBarcodeApproval>>(Array.Empty<FixedBarcodeApproval>());
        public Task<ConfirmFixedResult> ConfirmFixedBarcodesAsync(string jobId, string scope, string name, string reason) =>
            Task.FromResult(new ConfirmFixedResult(ConfirmFixedStatus.NotFound, null));
    }

    private sealed class ThrowingInspectors : IPageInspectorFactory
    {
        public IPageInspector Open(string pdfPath) => throw new InvalidOperationException("renderer crashed");
    }

    private PdfProcessingService Service(IPageInspectorFactory factory, IJobVerificationStore store) =>
        new(new JobFileStorage(_work), new ITextImpositionEngine(), NullLogger<PdfProcessingService>.Instance,
            factory, store, Options.Create(new VerificationOptions { CermRoot = _cermRoot }));

    // ---------- HTTP harness ----------

    private SheetBuilderWebApplicationFactory App(Action<IServiceCollection>? services = null) => new(new Dictionary<string, string?>
    {
        ["Verification:CermRoot"] = _cermRoot,
        ["Verification:DefaultMode"] = "Quick",
    }, services);

    private static MultipartFormDataContent Form(string pdfPath, string fileName, string? csvPath, string? mode = null)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(File.ReadAllBytes(pdfPath));
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        content.Add(file, "pdfFile", fileName);
        content.Add(new StringContent("0"), "rotationAngle");
        content.Add(new StringContent("Norm"), "order");
        if (csvPath != null) content.Add(new StringContent(csvPath), "csvPath");
        if (mode != null) content.Add(new StringContent(mode), "verificationMode");
        return content;
    }

    private sealed class StatusDto
    {
        public bool Success { get; set; }
        public string? JobId { get; set; }
        public string? Stage { get; set; }
        public bool DuplicateOf { get; set; }
        public PdfProcessingResponse? Result { get; set; }
        public string? Error { get; set; }
    }

    private static async Task<StatusDto> StartAsync(HttpClient client, MultipartFormDataContent form)
    {
        using var response = await client.PostAsync("/api/pdf/process-with-progress", form);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<StatusDto>(Json))!;
    }

    private static async Task<StatusDto> WaitForEndAsync(HttpClient client, string jobId)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var status = (await client.GetFromJsonAsync<StatusDto>($"/api/pdf/status/{jobId}", Json))!;
            if (status.Stage is "Completed" or "VerificationFailed" or "Failed") return status;
            await Task.Delay(100);
        }
        throw new TimeoutException("Job did not finish.");
    }

    private static async Task<JobVerificationEntity?> Stored(SheetBuilderWebApplicationFactory app, string jobId)
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IJobVerificationStore>().GetByJobAsync(jobId);
    }

    // ---------- tests ----------

    [Fact]
    public async Task Blocked_JobEndsVerificationFailed_SheetsStillProduced()
    {
        var csv = WriteCsv();
        await using var app = App();
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MislinkedPdf(), "J1_vdp1.pdf", csv));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("VerificationFailed", end.Stage);
        Assert.NotNull(end.Result);
        Assert.True(end.Result!.Success);
        Assert.True(end.Result.DownloadLocked);
        Assert.Equal(VerificationOutcome.Blocked, end.Result.Verification!.Outcome);
        Assert.Equal(Pages, end.Result.InputPages);

        var output = Directory.EnumerateFiles(app.StoragePath, "*J1_vdp1_A0_NORM.pdf").SingleOrDefault();
        Assert.NotNull(output);

        var stored = await Stored(app, start.JobId!);
        Assert.NotNull(stored);
        Assert.Equal("Blocked", stored!.Outcome);
        Assert.Equal(csv, stored.CsvPath);
        // The report names the CSV relative to CermRoot, never the absolute server path.
        Assert.Equal("Klant/Formaat/J1/csv/J1_vdp1.csv", end.Result.Verification.CsvPath);
    }

    [Fact]
    public async Task NoCsv_ReportHasNoCsvPath()
    {
        await using var app = App();
        using var client = app.CreateClient();
        var start = await StartAsync(client, Form(MatchingPdf(), "J1_vdp1.pdf", null));
        var end = await WaitForEndAsync(client, start.JobId!);
        Assert.Null(end.Result!.Verification!.CsvPath);
    }

    [Fact]
    public async Task Passed_JobCompletesWithReport()
    {
        var csv = WriteCsv();
        await using var app = App();
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MatchingPdf(), "J1_vdp1.pdf", csv));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("Completed", end.Stage);
        Assert.False(end.Result!.DownloadLocked);
        Assert.Equal(VerificationOutcome.Passed, end.Result.Verification!.Outcome);
        Assert.Equal(VerificationMode.Rolls, end.Result.Verification.Mode);
        Assert.Equal(Pages, end.Result.Verification.RowsChecked);
        Assert.Equal("Passed", (await Stored(app, start.JobId!))!.Outcome);
    }

    [Fact]
    public async Task NoCsv_NotChecked_NotLocked()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MislinkedPdf(), "J1_vdp1.pdf", csvPath: null));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("Completed", end.Stage);
        Assert.False(end.Result!.DownloadLocked);
        Assert.Equal(VerificationOutcome.NotChecked, end.Result.Verification!.Outcome);
        Assert.Equal("NotChecked", (await Stored(app, start.JobId!))!.Outcome);
    }

    [Fact]
    public async Task ModeOff_NotChecked_EvenWithCsv()
    {
        var csv = WriteCsv();
        var store = new MemoryStore();
        var progress = new ProgressService(NullLogger<ProgressService>.Instance);
        var jobId = progress.CreateJob();
        var source = MislinkedPdf();

        var result = await Service(new PdfPageInspectorFactory(), store)
            .ProcessPdfWithProgressFromPath(source, "J1_vdp1.pdf", 0, "Norm", jobId, progress, csv, VerificationMode.Off);

        Assert.False(result.DownloadLocked);
        Assert.Equal(VerificationOutcome.NotChecked, result.Verification!.Outcome);
        Assert.Equal(VerificationOutcome.NotChecked, store.Saved[jobId].Report.Outcome);
    }

    [Fact]
    public async Task SourceDeletedOnlyAfterVerification()
    {
        var csv = WriteCsv();
        var factory = new WatchingFactory();
        var progress = new ProgressService(NullLogger<ProgressService>.Instance);
        var jobId = progress.CreateJob();
        var source = MatchingPdf();

        var result = await Service(factory, new MemoryStore())
            .ProcessPdfWithProgressFromPath(source, "J1_vdp1.pdf", 0, "Norm", jobId, progress, csv, VerificationMode.Rolls);

        Assert.True(result.Success, result.Message);
        Assert.NotEmpty(factory.SourceExistedOnOpen);
        Assert.All(factory.SourceExistedOnOpen, Assert.True);
        Assert.False(File.Exists(source));
    }

    [Fact]
    public async Task Progress_ReportsVerifyingStage()
    {
        var csv = WriteCsv();
        var progress = new RecordingProgress();
        var jobId = progress.CreateJob();

        await Service(new PdfPageInspectorFactory(), new MemoryStore())
            .ProcessPdfWithProgressFromPath(MatchingPdf(), "J1_vdp1.pdf", 0, "Norm", jobId, progress, csv, VerificationMode.Rolls);

        Assert.Contains(ProcessingStage.Verifying, progress.Stages);
        var verifying = progress.Updates.Where(u => u.Stage == "Verifying" && u.PercentageComplete > 0).ToList();
        Assert.NotEmpty(verifying);
        Assert.All(verifying, u => Assert.InRange(u.PercentageComplete, 90f, 99f));
        Assert.Equal(99f, verifying[^1].PercentageComplete);
    }

    [Fact]
    public async Task UnreadableCsv_IsBlocked()
    {
        var bad = Path.Combine(_cermRoot, "Klant", "Formaat", "J1", "csv", "bad.csv");
        File.WriteAllText(bad, "a,b,c\n1,2,3\n");
        var store = new MemoryStore();
        var progress = new ProgressService(NullLogger<ProgressService>.Instance);
        var jobId = progress.CreateJob();

        var result = await Service(new PdfPageInspectorFactory(), store)
            .ProcessPdfWithProgressFromPath(MatchingPdf(), "J1_vdp1.pdf", 0, "Norm", jobId, progress, bad, VerificationMode.Rolls);

        Assert.True(result.Success);
        Assert.True(result.DownloadLocked);
        Assert.Equal(VerificationOutcome.Blocked, result.Verification!.Outcome);
        Assert.StartsWith("CSV could not be read: ", result.Verification.Headline);
        Assert.Equal(VerificationOutcome.Blocked, store.Saved[jobId].Report.Outcome);
    }

    [Fact]
    public void Fingerprint_DiffersByCsvAndMode()
    {
        var a = UploadFingerprint.From("x.pdf", 10, 0, "Norm", "/c/a.csv", VerificationMode.Rolls);
        var sameAgain = UploadFingerprint.From("x.pdf", 10, 0, "Norm", "/c/a.csv", VerificationMode.Rolls);
        var otherCsv = UploadFingerprint.From("x.pdf", 10, 0, "Norm", "/c/b.csv", VerificationMode.Rolls);
        var otherMode = UploadFingerprint.From("x.pdf", 10, 0, "Norm", "/c/a.csv", VerificationMode.Off);
        var noCsv = UploadFingerprint.From("x.pdf", 10, 0, "Norm", null, VerificationMode.Rolls);

        Assert.Equal(a.ToDeterministicKey(), sameAgain.ToDeterministicKey());
        Assert.NotEqual(a.ToDeterministicKey(), otherCsv.ToDeterministicKey());
        Assert.NotEqual(a.ToDeterministicKey(), otherMode.ToDeterministicKey());
        Assert.NotEqual(a.ToDeterministicKey(), noCsv.ToDeterministicKey());
    }

    [Fact]
    public async Task DuplicateOfBlockedJob_IsNotReturnedAsCompleted()
    {
        var csv = WriteCsv();
        var pdf = MislinkedPdf();
        await using var app = App();
        using var client = app.CreateClient();

        var first = await StartAsync(client, Form(pdf, "J1_vdp1.pdf", csv));
        await WaitForEndAsync(client, first.JobId!);

        var again = await StartAsync(client, Form(pdf, "J1_vdp1.pdf", csv));

        Assert.True(again.DuplicateOf);
        Assert.Equal(first.JobId, again.JobId);
        Assert.Equal("VerificationFailed", again.Stage);
        Assert.True(again.Result!.DownloadLocked);
        Assert.Equal(VerificationOutcome.Blocked, again.Result.Verification!.Outcome);
    }

    [Fact]
    public async Task DuplicateOfOverriddenJob_ReturnsStoredOverrideAndKeepsIt()
    {
        var csv = WriteCsv();
        var pdf = MislinkedPdf();
        await using var app = App();
        using var client = app.CreateClient();

        var first = await StartAsync(client, Form(pdf, "J1_vdp1.pdf", csv));
        await WaitForEndAsync(client, first.JobId!);
        using (var scope = app.Services.CreateScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<IJobVerificationStore>()
                .OverrideAsync(first.JobId!, "Checked by hand - Mike"));

        var again = await StartAsync(client, Form(pdf, "J1_vdp1.pdf", csv));

        Assert.Equal("VerificationFailed", again.Stage);
        Assert.False(again.Result!.DownloadLocked);
        var stored = await Stored(app, first.JobId!);
        Assert.Equal("Checked by hand - Mike", stored!.OverrideReason);
    }

    [Fact]
    public async Task SyncProcessEndpoint_AlsoVerifies()
    {
        var csv = WriteCsv();
        await using var app = App();
        using var client = app.CreateClient();

        using var response = await client.PostAsync("/api/pdf/process", Form(MislinkedPdf(), "J1_vdp1.pdf", csv, "Quick"));
        response.EnsureSuccessStatusCode();
        var payload = (await response.Content.ReadFromJsonAsync<PdfProcessingResponse>(Json))!;

        Assert.True(payload.Success);
        Assert.True(payload.DownloadLocked);
        Assert.Equal(VerificationOutcome.Blocked, payload.Verification!.Outcome);
        Assert.False(string.IsNullOrEmpty(payload.JobId));
        Assert.Equal("Blocked", (await Stored(app, payload.JobId!))!.Outcome);
    }

    [Theory]
    [InlineData("/api/pdf/process")]
    [InlineData("/api/pdf/process-with-progress")]
    public async Task CsvOutsideCermRoot_Returns400(string endpoint)
    {
        var outside = Path.Combine(_work, "outside.csv");
        File.WriteAllText(outside, "Kolom_1,pdf_1,omschrijving_1\n1,a,b\n");
        await using var app = App();
        using var client = app.CreateClient();

        foreach (var csvPath in new[] { outside, "../outside.csv", "Klant/Formaat/J1/csv/../../../../../outside.csv", "Klant/notes.txt" })
        {
            using var response = await client.PostAsync(endpoint, Form(MatchingPdf(), "J1_vdp1.pdf", csvPath));
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{csvPath}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
    }

    [Fact]
    public async Task RelativeCsvPath_ResolvesInsideCermRoot()
    {
        WriteCsv();
        await using var app = App();
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MatchingPdf(), "J1_vdp1.pdf", "Klant/Formaat/J1/csv/J1_vdp1.csv"));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("Completed", end.Stage);
        Assert.Equal(VerificationOutcome.Passed, end.Result!.Verification!.Outcome);
    }

    [Fact]
    public async Task BlockedReportNotStored_JobFails_AndOutputIsDeleted()
    {
        var csv = WriteCsv();
        var progress = new ProgressService(NullLogger<ProgressService>.Instance);
        var jobId = progress.CreateJob();
        var source = MislinkedPdf();
        var output = Path.Combine(_work, "J1_vdp1_A0_NORM.pdf");

        var result = await Service(new PdfPageInspectorFactory(), new ThrowingStore())
            .ProcessPdfWithProgressFromPath(source, "J1_vdp1.pdf", 0, "Norm", jobId, progress, csv, VerificationMode.Rolls);

        Assert.False(result.Success);
        Assert.Null(result.DownloadUrl);
        Assert.Equal(ProcessingStage.Failed, progress.GetJobStatus(jobId)!.Stage);
        Assert.False(File.Exists(output), "imposed output must not survive a failed job");
        Assert.False(File.Exists(source));
    }

    [Fact]
    public async Task BlockedReportNotStored_OverHttp_JobFailsWithoutOutput()
    {
        var csv = WriteCsv();
        await using var app = App(s => s.AddScoped<IJobVerificationStore, ThrowingStore>());
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MislinkedPdf(), "J1_vdp1.pdf", csv));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("Failed", end.Stage);
        Assert.Null(end.Result?.DownloadUrl);
        Assert.Empty(Directory.EnumerateFiles(app.StoragePath));
    }

    [Fact]
    public async Task BackgroundScopeFailure_DeletesUploadedSource()
    {
        // Controllers (request scopes) still get a real service; only the background job's resolution fails.
        await using var app = App(s => s.AddScoped<IPdfProcessingService>(sp =>
            Environment.StackTrace.Contains("ControllerFactoryProvider")
                ? ActivatorUtilities.CreateInstance<PdfProcessingService>(sp)
                : throw new InvalidOperationException("cannot build service")));
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MatchingPdf(), "J1_vdp1.pdf", csvPath: null));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("Failed", end.Stage);
        Assert.Empty(Directory.EnumerateFiles(app.StoragePath));
    }

    [Fact]
    public async Task InspectorCrash_IsBlocked_JobVerificationFailed()
    {
        var csv = WriteCsv();
        await using var app = App(s => s.AddSingleton<IPageInspectorFactory, ThrowingInspectors>());
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MatchingPdf(), "J1_vdp1.pdf", csv));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("VerificationFailed", end.Stage);
        Assert.True(end.Result!.DownloadLocked);
        Assert.Equal(VerificationOutcome.Blocked, end.Result.Verification!.Outcome);
        Assert.StartsWith("Verification could not run: ", end.Result.Verification.Headline);
        Assert.Equal("Blocked", (await Stored(app, start.JobId!))!.Outcome);
    }
}
