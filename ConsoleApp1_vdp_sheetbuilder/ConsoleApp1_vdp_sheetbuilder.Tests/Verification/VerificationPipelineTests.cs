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
    /// <param name="fixedValue">When set, every label also carries this Code 128 above its own barcode (fixed artwork).</param>
    private static void WriteVdpPdf(string path, Func<int, int, string> valueOf, string? fixedValue = null)
    {
        using var doc = new PdfDocument(new PdfWriter(path));
        var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
        for (var r = 1; r <= Pages; r++)
        {
            var page = doc.AddNewPage(new iText.Kernel.Geom.PageSize(595, fixedValue == null ? 200 : 320));
            var canvas = new PdfCanvas(page);
            for (var k = 1; k <= Lanes; k++)
            {
                var x = 40 + (k - 1) * 280;
                var value = valueOf(r, k);
                var bc = new Barcode128(doc);
                bc.SetCode(value); bc.SetCodeType(Barcode128.CODE128); bc.SetBarHeight(50); bc.SetX(1.4f); bc.SetFont(null);
                canvas.AddXObjectAt(bc.CreateFormXObject(ColorConstants.BLACK, null, doc), x, 90);
                canvas.BeginText().SetFontAndSize(font, 12).MoveText(x, 60).ShowText(value).EndText();
                if (fixedValue != null)
                {
                    var fixedCode = new Barcode128(doc);
                    fixedCode.SetCode(fixedValue); fixedCode.SetCodeType(Barcode128.CODE128); fixedCode.SetBarHeight(50);
                    fixedCode.SetX(1.4f); fixedCode.SetFont(null);
                    canvas.AddXObjectAt(fixedCode.CreateFormXObject(ColorConstants.BLACK, null, doc), x, 220);
                }
            }
        }
    }

    private string WriteCsv(string name = "J1_vdp1.csv", string folder = "Klant/Formaat/J1/csv")
    {
        var sb = new StringBuilder("Kolom_1,pdf_1,omschrijving_1,Kolom_2,pdf_2,omschrijving_2\n");
        for (var r = 1; r <= Pages; r++)
            sb.Append($"{V(r, 1)},leeg.pdf,rol 1,{V(r, 2)},leeg.pdf,rol 2\n");
        var dir = Path.Combine(_cermRoot, folder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    private const string FixedValue = "ORD5001";

    private string FixedPdf(string name = "J1_vdp1.pdf")
    {
        var path = Path.Combine(_work, name);
        WriteVdpPdf(path, V, FixedValue);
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
            factory, store, Options.Create(new VerificationOptions { CermRoot = _cermRoot, Policy = VerificationPolicy.Enforce }));

    // ---------- HTTP harness ----------

    private SheetBuilderWebApplicationFactory App(Action<IServiceCollection>? services = null) => new(new Dictionary<string, string?>
    {
        ["Verification:CermRoot"] = _cermRoot,
        ["Verification:DefaultMode"] = "Quick",
        ["Verification:Policy"] = "Enforce",
    }, services);

    private const string ShadowToken = "shadow-test-token";

    // Shadow with a paused background worker (the test drives ShadowProcessor) and requests from loopback.
    private SheetBuilderWebApplicationFactory ShadowApp(bool loopback = true, IDictionary<string, string?>? extra = null,
        Action<IServiceCollection>? services = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Verification:CermRoot"] = _cermRoot,
            ["Verification:Policy"] = "Shadow",
            ["Shadow:ApiToken"] = ShadowToken,
            ["Shadow:WorkerEnabled"] = "false",
            ["Shadow:RetryDelaySeconds"] = "0",
        };
        foreach (var (k, v) in extra ?? new Dictionary<string, string?>()) settings[k] = v;
        return new SheetBuilderWebApplicationFactory(settings, s =>
        {
            if (loopback) s.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, LoopbackFilter>();
            services?.Invoke(s);
        });
    }

    private sealed class LoopbackFilter : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            Microsoft.AspNetCore.Builder.UseExtensions.Use(app, (Microsoft.AspNetCore.Http.HttpContext ctx, Func<Task> nxt) =>
            {
                ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
                return nxt();
            });
            next(app);
        };
    }

    private sealed class ShadowEntryDto
    {
        public string JobId { get; set; } = "";
        public string Status { get; set; } = "";
        public string? Outcome { get; set; }
        public bool WouldBlock { get; set; }
        public string? Headline { get; set; }
        public string? ReasonCode { get; set; }
        public string? Message { get; set; }
        public int Attempts { get; set; }
        public VerificationReport? Report { get; set; }
    }

    private static async Task<ShadowEntryDto?> ShadowEntry(HttpClient client, string jobId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/shadow/jobs/{jobId}");
        request.Headers.Add("X-Shadow-Token", ShadowToken);
        using var response = await client.SendAsync(request);
        return response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadFromJsonAsync<ShadowEntryDto>(Json) : null;
    }

    private static async Task<bool> ProcessShadowOnce(SheetBuilderWebApplicationFactory app) =>
        await app.Services.GetRequiredService<ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowProcessor>().ProcessOnceAsync(CancellationToken.None);

    // ---------- Shadow (decision D-B: the default policy; advisory, never changes the job or its download) ----------

    [Theory]
    [InlineData("process")]
    [InlineData("process-with-progress")]
    public async Task Shadow_RealMismatch_IsWouldBlock_AndTheJobAndDownloadStayAvailable(string endpoint)
    {
        var csv = WriteCsv();
        await using var app = ShadowApp();
        using var client = app.CreateClient();

        using var post = await client.PostAsync($"/api/pdf/{endpoint}", Form(MislinkedPdf(), "J1_vdp1.pdf", csv, "Rolls"));
        post.EnsureSuccessStatusCode();
        var body = (await post.Content.ReadFromJsonAsync<StatusDto>(Json))!;
        var jobId = body.JobId ?? body.Result?.JobId;
        Assert.NotNull(jobId);
        if (endpoint == "process-with-progress") await WaitForEndAsync(client, jobId!);

        async Task AssertDownloadable()
        {
            using var dl = await client.GetAsync($"/api/pdf/jobs/{jobId}/download");
            Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
        }
        await AssertDownloadable();                                   // before the advisory check
        Assert.Equal("NotChecked", (await Stored(app, jobId!))!.Outcome);
        Assert.Equal("Queued", (await ShadowEntry(client, jobId!))!.Status);

        Assert.True(await ProcessShadowOnce(app));

        var entry = (await ShadowEntry(client, jobId!))!;
        Assert.Equal("Completed", entry.Status);
        Assert.Equal("Blocked", entry.Outcome);
        Assert.True(entry.WouldBlock);
        await AssertDownloadable();                                   // after a genuine advisory Blocked
        Assert.Equal("NotChecked", (await Stored(app, jobId!))!.Outcome);
        if (endpoint == "process-with-progress")
            Assert.Equal("Completed", (await client.GetFromJsonAsync<StatusDto>($"/api/pdf/status/{jobId}", Json))!.Stage);
    }

    [Fact]
    public async Task Shadow_ClientSendsOff_IsStillScheduled_MissingCsvIsSkipped()
    {
        await using var app = ShadowApp();
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MatchingPdf(), "J1_vdp1.pdf", null, "Off"));
        var end = await WaitForEndAsync(client, start.JobId!);
        Assert.Equal("Completed", end.Stage);
        Assert.True(await ProcessShadowOnce(app));

        var entry = (await ShadowEntry(client, start.JobId!))!;
        Assert.Equal(("Skipped", "csv-not-found"), (entry.Status, entry.ReasonCode));
    }

    [Theory]
    [InlineData(true, "Blocked")]
    [InlineData(false, "NotChecked")]
    public async Task Shadow_DfNaarCsvOptIn_AdvisesOnMismatch_AndKeepsDownloadAvailable(bool enabled, string expected)
    {
        const string relativeCsv = "Klant/Formaat/J1/csv/J1_vdp1.csv";
        File.WriteAllText(Path.Combine(_cermRoot, relativeCsv),
            "pdf_1,omschrijving_1,Artnr_1,sluitbarcode_1,etiketnummer_1\n" +
            "sluitetiket_rol_1.pdf,Testartikel | Rol 1 | 1 etiketten,,96385074,\n" +
            "artwork.pdf,,ART,96385074,001001\n" +
            "sluitetiket_rol_1.pdf,Testartikel | Rol 1 | 1 etiketten,,96385074,\n");
        await using var app = ShadowApp(extra: new Dictionary<string, string?>
        {
            ["Shadow:DfNaarCsvEnabled"] = enabled ? "true" : "false",
        });
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MatchingPdf(), "J1_vdp1.pdf", relativeCsv, "Off"));
        Assert.Equal("Completed", (await WaitForEndAsync(client, start.JobId!)).Stage);
        using var before = await client.GetAsync($"/api/pdf/jobs/{start.JobId}/download");
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        Assert.True(await ProcessShadowOnce(app));

        var entry = (await ShadowEntry(client, start.JobId!))!;
        Assert.Equal(("Completed", expected), (entry.Status, entry.Outcome));
        Assert.Equal(enabled, entry.WouldBlock);
        using var after = await client.GetAsync($"/api/pdf/jobs/{start.JobId}/download");
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal("NotChecked", (await Stored(app, start.JobId!))!.Outcome);
    }

    [Fact]
    public async Task Shadow_CermUnavailable_IsRetried_ThenFailed_JobUnaffected()
    {
        await using var app = ShadowApp(extra: new Dictionary<string, string?>
        {
            ["Verification:CermRoot"] = _cermRoot + "-missing",
            ["Shadow:MaxAttempts"] = "2",
        });
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MatchingPdf(), "J1_vdp1.pdf", "Klant/Formaat/J1/csv/J1_vdp1.csv"));
        Assert.Equal("Completed", (await WaitForEndAsync(client, start.JobId!)).Stage);

        Assert.True(await ProcessShadowOnce(app));
        var retry = (await ShadowEntry(client, start.JobId!))!;
        Assert.Equal(("Queued", 1), (retry.Status, retry.Attempts));
        Assert.True(await ProcessShadowOnce(app));
        var failed = (await ShadowEntry(client, start.JobId!))!;
        Assert.Equal(("Failed", "cerm-unavailable"), (failed.Status, failed.ReasonCode));
    }

    [Fact]
    public async Task ShadowApi_WithoutToken_OrFromTheNetwork_IsForbidden()
    {
        await using var local = ShadowApp();
        using var client = local.CreateClient();
        using (var noToken = await client.GetAsync("/api/shadow/jobs"))
            Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);

        await using var remote = ShadowApp(loopback: false);
        using var remoteClient = remote.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/shadow/jobs");
        request.Headers.Add("X-Shadow-Token", ShadowToken);
        using (var fromNetwork = await remoteClient.SendAsync(request))
            Assert.Equal(HttpStatusCode.Forbidden, fromNetwork.StatusCode);
    }



    // ---------- Shadow CSV choice (R4 content check, safety rule, D1) ----------

    private const string Job = "A12345";
    private const string JobCsvFolder = "Klant/Formaat/A12345/csv";

    /// <summary>Values no CSV holds.</summary>
    private static string Other(int row, int lane) => $"X{lane}99{row:D4}";

    private string OtherPdf(string name)
    {
        var path = Path.Combine(_work, name);
        WriteVdpPdf(path, Other);
        return path;
    }

    /// <summary>A CSV in the A12345 job folder holding only the given rows (1-based) of <see cref="V"/>.</summary>
    private string WriteJobCsv(string name, params int[] rows) => WriteJobCsv(name, V, rows);

    private string WriteJobCsv(string name, Func<int, int, string> valueOf, params int[] rows)
    {
        var sb = new StringBuilder("Kolom_1,pdf_1,omschrijving_1,Kolom_2,pdf_2,omschrijving_2\n");
        foreach (var r in rows.Length == 0 ? Enumerable.Range(1, Pages) : rows)
            sb.Append($"{valueOf(r, 1)},leeg.pdf,rol 1,{valueOf(r, 2)},leeg.pdf,rol 2\n");
        var dir = Path.Combine(_cermRoot, JobCsvFolder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    /// <summary>The first Open (Shadow's content check) fails; later ones (the full check) read the PDF.</summary>
    private sealed class FirstOpenFailsFactory : IPageInspectorFactory
    {
        private readonly PdfPageInspectorFactory _real = new();
        private int _opens;
        public IPageInspector Open(string pdfPath) =>
            Interlocked.Increment(ref _opens) == 1 ? throw new InvalidOperationException("renderer busy") : _real.Open(pdfPath);
    }

    private async Task<(ShadowEntryDto Entry, HttpClient Client, string JobId)> RunShadowAsync(
        SheetBuilderWebApplicationFactory app, string pdf, string fileName, string? csvPath = null, string? csvSource = null)
    {
        var client = app.CreateClient();
        var start = await StartAsync(client, Form(pdf, fileName, csvPath, csvSource: csvSource));
        Assert.Equal("Completed", (await WaitForEndAsync(client, start.JobId!)).Stage);
        Assert.True(await ProcessShadowOnce(app));
        return ((await ShadowEntry(client, start.JobId!))!, client, start.JobId!);
    }

    [Fact]
    public async Task Shadow_NamePickConfirmedByContent_VerifiesWithChosenByNameContent()
    {
        WriteJobCsv($"{Job}_vdp1.csv");
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, MatchingPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf");
        using var _c = client;

        Assert.Equal(("Completed", "Passed"), (entry.Status, entry.Outcome));
        var choice = entry.Report!.CsvChoice!;
        Assert.Equal("name+content", choice.ChosenBy);
        Assert.Null(choice.NamePointedTo);
        Assert.Equal($"{JobCsvFolder}/{Job}_vdp1.csv", Assert.Single(choice.Candidates).Path);
        var sample = Assert.Single(choice.Samples);
        Assert.Equal(sample.Sampled, sample.Matched);
        Assert.Equal(Pages, entry.Report.RowsChecked);
    }

    [Fact]
    public async Task Shadow_NamePickContentMismatch_BlocksWithOperatorMessage_AndDownloadStays()
    {
        WriteJobCsv($"{Job}_vdp1.csv");
        await using var app = ShadowApp();

        var (entry, client, jobId) = await RunShadowAsync(app, OtherPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf");
        using var _c = client;

        Assert.Equal(("Completed", "Blocked"), (entry.Status, entry.Outcome));
        Assert.True(entry.WouldBlock);
        Assert.Equal("csv-content-mismatch", entry.ReasonCode);
        Assert.Equal("This PDF does not match the CSV it was most likely made from.", entry.Headline);
        var report = entry.Report!;
        Assert.Equal("csv-content-mismatch", report.BlockReason);
        Assert.Null(report.NotCheckedReason);
        Assert.Equal($"{JobCsvFolder}/{Job}_vdp1.csv", report.CsvPath);
        Assert.Equal(0, report.RowsChecked);                    // full check not run
        Assert.Empty(report.Lanes);
        var choice = report.CsvChoice!;
        Assert.Equal("name", choice.ChosenBy);
        Assert.Contains("This PDF does not match the CSV it was most likely made from.", choice.OperatorMessage);
        Assert.Contains($"Picked: {JobCsvFolder}/{Job}_vdp1.csv (name; VDP 1, ", choice.OperatorMessage);
        Assert.Contains("0 of 6 sampled values from pages 1, 2 and 4 found in this CSV.", choice.OperatorMessage);
        Assert.Contains("Choose the right CSV to check again", choice.OperatorMessage);

        using var dl = await client.GetAsync($"/api/pdf/jobs/{jobId}/download");
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
        Assert.Equal("NotChecked", (await Stored(app, jobId))!.Outcome);
    }

    private static async Task<HttpResponseMessage> Recheck(HttpClient client, string jobId, string csvPath)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/shadow/jobs/{jobId}/recheck")
        {
            Content = JsonContent.Create(new { csvPath })
        };
        request.Headers.Add("X-Shadow-Token", ShadowToken);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Recheck_WithCandidateCsv_RequeuesAndResultHasChosenByOperator()
    {
        var chosen = WriteJobCsv("chosen.csv");
        var elsewhere = Path.Combine(_cermRoot, "Klant/Formaat/Z9/csv");
        Directory.CreateDirectory(elsewhere);
        File.Move(chosen, Path.Combine(elsewhere, "chosen.csv"));   // not a sibling: the content check cannot find it
        WriteJobCsv($"{Job}_vdp1.csv", Other);                      // the name pick holds other values
        await using var app = ShadowApp();

        var (entry, client, jobId) = await RunShadowAsync(app, MatchingPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf");
        using var _c = client;
        Assert.Equal("csv-content-mismatch", entry.ReasonCode);

        using var response = await Recheck(client, jobId, "Klant/Formaat/Z9/csv/chosen.csv");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Queued", (await ShadowEntry(client, jobId))!.Status);
        Assert.True(await ProcessShadowOnce(app));
        var after = (await ShadowEntry(client, jobId))!;
        Assert.Equal(("Completed", "Passed"), (after.Status, after.Outcome));
        Assert.Equal("operator", after.Report!.CsvChoice!.ChosenBy);
        Assert.Equal("Klant/Formaat/Z9/csv/chosen.csv", after.Report.CsvPath);
        Assert.Equal(Pages, after.Report.RowsChecked);
    }

    [Fact]
    public async Task Recheck_NoKeptInput_Is404()
    {
        WriteJobCsv("chosen.csv");
        await using var app = ShadowApp();
        using var client = app.CreateClient();

        using var response = await Recheck(client, "does-not-exist", $"{JobCsvFolder}/chosen.csv");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("../x.csv")]
    [InlineData("/etc/passwd")]
    [InlineData("/etc/x.csv")]
    [InlineData("Klant/../../x.csv")]
    [InlineData("{work}/x.csv")]
    [InlineData("C/F/J/csv/x.txt")]
    [InlineData("Klant/Formaat/A12345/csv/missing.csv")]
    public async Task Recheck_PathOutsideCerm_Is400_AndNothingIsQueued(string csvPath)
    {
        // A real CSV just outside the Cerm root: "../x.csv", "Klant/../../x.csv" and the absolute path all reach
        // it, so only the containment check can refuse them.
        File.WriteAllText(Path.Combine(_work, "x.csv"), "Kolom_1,pdf_1\nX,leeg.pdf\n");
        csvPath = csvPath.Replace("{work}", _work);
        WriteJobCsv($"{Job}_vdp1.csv", Other);
        await using var app = ShadowApp();
        var (entry, client, jobId) = await RunShadowAsync(app, MatchingPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf");
        using var _c = client;
        Assert.Equal("csv-content-mismatch", entry.ReasonCode);

        using var response = await Recheck(client, jobId, csvPath);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Completed", (await ShadowEntry(client, jobId))!.Status);   // still the old result, not Queued
        Assert.False(await ProcessShadowOnce(app));
    }

    [Fact]
    public async Task Shadow_NamePickRejected_SiblingConfirmed_IsChosenByContent_NamePointedToThePick()
    {
        WriteJobCsv($"{Job}_BLAUW_vdp1.csv", Other);            // the name pick holds other values
        WriteJobCsv($"{Job}_GEEL_vdp1.csv");                    // the sibling holds the PDF's values
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, MatchingPdf($"{Job}_BLAUW_vdp1.pdf"), $"{Job}_BLAUW_vdp1.pdf");
        using var _c = client;

        Assert.Equal(("Completed", "Passed"), (entry.Status, entry.Outcome));
        var report = entry.Report!;
        Assert.Equal($"{JobCsvFolder}/{Job}_GEEL_vdp1.csv", report.CsvPath);
        Assert.Equal(Pages, report.RowsChecked);
        Assert.Equal("content", report.CsvChoice!.ChosenBy);
        Assert.Equal($"{JobCsvFolder}/{Job}_BLAUW_vdp1.csv", report.CsvChoice.NamePointedTo);
        Assert.Equal(new[] { $"{JobCsvFolder}/{Job}_BLAUW_vdp1.csv", $"{JobCsvFolder}/{Job}_GEEL_vdp1.csv" },
            report.CsvChoice.Candidates.Select(c => c.Path).ToArray());
    }

    [Fact]
    public async Task Shadow_D1Report_ListsTheSiblingCandidates()
    {
        WriteJobCsv($"{Job}_BLAUW_vdp1.csv");
        WriteJobCsv($"{Job}_GEEL_vdp1.csv");
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, OtherPdf($"{Job}_BLAUW_vdp1.pdf"), $"{Job}_BLAUW_vdp1.pdf");
        using var _c = client;

        Assert.Equal("csv-content-mismatch", entry.ReasonCode);
        var choice = entry.Report!.CsvChoice!;
        Assert.Equal("name", choice.ChosenBy);
        Assert.Equal($"{JobCsvFolder}/{Job}_BLAUW_vdp1.csv", entry.Report.CsvPath);
        Assert.Equal(new[] { $"{JobCsvFolder}/{Job}_BLAUW_vdp1.csv", $"{JobCsvFolder}/{Job}_GEEL_vdp1.csv" },
            choice.Candidates.Select(c => c.Path).ToArray());
        Assert.Equal(2, choice.Samples.Count);
        Assert.Contains("shared words BLAUW", choice.OperatorMessage);
    }

    [Fact]
    public async Task Shadow_NoNamePick_NoContentMatch_IsSkippedNotFound()
    {
        WriteJobCsv($"{Job}_vdp1.csv");
        WriteJobCsv($"{Job}_vdp2.csv");
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, OtherPdf($"{Job}.pdf"), $"{Job}.pdf");
        using var _c = client;

        Assert.Equal(("Skipped", "csv-not-found"), (entry.Status, entry.ReasonCode));
        Assert.StartsWith("None of the 2 candidate CSVs matches this PDF.", entry.Message);
    }

    [Fact]
    public async Task Shadow_SeveralCandidatesMatch_IsSkippedAmbiguous()
    {
        WriteJobCsv($"{Job}_vdp1.csv");
        WriteJobCsv($"{Job}_vdp2.csv");
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, MatchingPdf($"{Job}.pdf"), $"{Job}.pdf");
        using var _c = client;

        Assert.Equal(("Skipped", "csv-ambiguous"), (entry.Status, entry.ReasonCode));
        Assert.Contains($"{JobCsvFolder}/{Job}_vdp1.csv", entry.Message);
        Assert.Contains($"{JobCsvFolder}/{Job}_vdp2.csv", entry.Message);
    }

    [Fact]
    public async Task Shadow_NoNamePick_OneCandidateMatches_IsChosenByContent()
    {
        WriteJobCsv($"{Job}_vdp1.csv");
        WriteJobCsv($"{Job}_vdp2.csv", 1);                   // shares only row 1: below the threshold
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, MatchingPdf($"{Job}.pdf"), $"{Job}.pdf");
        using var _c = client;

        Assert.Equal(("Completed", "Passed"), (entry.Status, entry.Outcome));
        Assert.Equal("content", entry.Report!.CsvChoice!.ChosenBy);
        Assert.Null(entry.Report.CsvChoice.NamePointedTo);
        Assert.Equal($"{JobCsvFolder}/{Job}_vdp1.csv", entry.Report.CsvPath);
        Assert.Equal(2, entry.Report.CsvChoice.Candidates.Count);
    }

    [Fact]
    public async Task Shadow_ContentUnavailable_BlockedDowngradedToCsvUnconfirmed()
    {
        WriteJobCsv($"{Job}_vdp1.csv");
        await using var app = ShadowApp(services: s => s.AddSingleton<IPageInspectorFactory, FirstOpenFailsFactory>());

        var (entry, client, jobId) = await RunShadowAsync(app, MislinkedPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf");
        using var _c = client;

        Assert.Equal(("Completed", "NotChecked"), (entry.Status, entry.Outcome));
        Assert.False(entry.WouldBlock);
        Assert.Equal("csv-unconfirmed", entry.ReasonCode);
        var report = entry.Report!;
        Assert.Equal("name", report.CsvChoice!.ChosenBy);
        Assert.Empty(report.CsvChoice.Samples);
        Assert.NotEmpty(report.Notes);                          // the would-be Blocked headline is kept
        Assert.True(report.RowsChecked > 0);                    // the full check did run
        using var dl = await client.GetAsync($"/api/pdf/jobs/{jobId}/download");
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
    }

    [Fact]
    public async Task Shadow_ContentUnavailable_NoNamePick_IsSkippedAmbiguous()
    {
        WriteJobCsv($"{Job}_vdp1.csv");
        WriteJobCsv($"{Job}_vdp2.csv");
        await using var app = ShadowApp(services: s => s.AddSingleton<IPageInspectorFactory, FirstOpenFailsFactory>());

        var (entry, client, _) = await RunShadowAsync(app, MatchingPdf($"{Job}.pdf"), $"{Job}.pdf");
        using var _c = client;

        Assert.Equal(("Skipped", "csv-ambiguous"), (entry.Status, entry.ReasonCode));
    }

    [Fact]
    public async Task Shadow_CombinedPdf_IsNotCheckedCombined()
    {
        WriteJobCsv($"{Job}_vdp1.csv", 1, 2);
        WriteJobCsv($"{Job}_vdp2.csv", 3, 4);
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, MatchingPdf($"{Job}.pdf"), $"{Job}.pdf");
        using var _c = client;

        Assert.Equal(("Completed", "NotChecked", "combined-pdf"), (entry.Status, entry.Outcome, entry.ReasonCode));
        Assert.Equal($"Not checked: this PDF holds several runs ({JobCsvFolder}/{Job}_vdp1.csv, {JobCsvFolder}/{Job}_vdp2.csv)",
            entry.Headline);
        Assert.Equal(2, entry.Report!.CsvChoice!.Samples.Count);
    }

    [Fact]
    public async Task Shadow_OperatorCsv_SkipsContentPick()
    {
        WriteJobCsv($"{Job}_vdp1.csv");
        await using var app = ShadowApp();

        // A PDF no CSV holds: with R4 this would be a D1 block; the operator's choice gets the normal full check.
        var (entry, client, _) = await RunShadowAsync(app, OtherPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf",
            $"{JobCsvFolder}/{Job}_vdp1.csv");
        using var _c = client;

        Assert.Equal(("Completed", "Blocked"), (entry.Status, entry.Outcome));
        Assert.Null(entry.ReasonCode);
        var report = entry.Report!;
        Assert.Null(report.BlockReason);
        Assert.True(report.RowsChecked > 0);
        Assert.Equal("operator", report.CsvChoice!.ChosenBy);
        Assert.Empty(report.CsvChoice.Samples);
        Assert.Null(report.CsvChoice.OperatorMessage);
        Assert.Equal($"{JobCsvFolder}/{Job}_vdp1.csv", Assert.Single(report.CsvChoice.Candidates).Path);
    }

    // ---------- C1: a CSV the upload screen located itself is a name pick, not an operator choice ----------

    [Fact]
    public async Task Shadow_LookupSourcedCsv_GoesThroughContentCheck_ChosenByNameContent()
    {
        var csv = WriteJobCsv($"{Job}_vdp1.csv");
        await using var app = ShadowApp();

        // The upload screen sends the absolute path its own lookup returned.
        var (entry, client, _) = await RunShadowAsync(app, MatchingPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf", csv, "lookup");
        using var _c = client;

        Assert.Equal(("Completed", "Passed"), (entry.Status, entry.Outcome));
        var choice = entry.Report!.CsvChoice!;
        Assert.Equal("name+content", choice.ChosenBy);
        var sample = Assert.Single(choice.Samples);
        Assert.Equal(sample.Sampled, sample.Matched);
        Assert.Equal($"{JobCsvFolder}/{Job}_vdp1.csv", entry.Report.CsvPath);
        Assert.Equal(Pages, entry.Report.RowsChecked);
    }

    [Fact]
    public async Task Shadow_LookupSourcedCsv_ContentMismatch_IsD1()
    {
        var csv = WriteJobCsv($"{Job}_vdp1.csv");
        await using var app = ShadowApp();

        var (entry, client, jobId) = await RunShadowAsync(app, OtherPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf", csv, "lookup");
        using var _c = client;

        Assert.Equal(("Completed", "Blocked", "csv-content-mismatch"), (entry.Status, entry.Outcome, entry.ReasonCode));
        var report = entry.Report!;
        Assert.Equal(0, report.RowsChecked);
        Assert.Equal("name", report.CsvChoice!.ChosenBy);
        Assert.Contains($"Picked: {JobCsvFolder}/{Job}_vdp1.csv (name; VDP 1, ", report.CsvChoice.OperatorMessage);
        using var dl = await client.GetAsync($"/api/pdf/jobs/{jobId}/download");
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
    }

    [Fact]
    public async Task Shadow_LookupSourcedCsv_UnconfirmedBlocked_IsDowngraded()
    {
        var csv = WriteJobCsv($"{Job}_vdp1.csv");
        await using var app = ShadowApp(services: s => s.AddSingleton<IPageInspectorFactory, FirstOpenFailsFactory>());

        var (entry, client, _) = await RunShadowAsync(app, MislinkedPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf", csv, "lookup");
        using var _c = client;

        // The safety rule applies: a self-located CSV the content check could not confirm never blocks.
        Assert.Equal(("Completed", "NotChecked", "csv-unconfirmed"), (entry.Status, entry.Outcome, entry.ReasonCode));
        Assert.Equal("name", entry.Report!.CsvChoice!.ChosenBy);
    }

    [Fact]
    public async Task Shadow_LookupSourcedCsv_LocateNowDisagrees_UploadedPathStaysThePick()
    {
        WriteJobCsv($"{Job}_vdp1.csv", Other);                  // what Locate picks by name today
        WriteJobCsv($"{Job}_vdp2.csv");                         // what the upload screen sent
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, MatchingPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf",
            $"{JobCsvFolder}/{Job}_vdp2.csv", "lookup");
        using var _c = client;

        Assert.Equal(("Completed", "Passed"), (entry.Status, entry.Outcome));
        var report = entry.Report!;
        Assert.Equal($"{JobCsvFolder}/{Job}_vdp2.csv", report.CsvPath);
        Assert.Equal("name+content", report.CsvChoice!.ChosenBy);
        Assert.Equal($"{JobCsvFolder}/{Job}_vdp2.csv", report.CsvChoice.Candidates[0].Path);
    }

    [Theory]
    [InlineData("operator")]
    [InlineData("something-else")]
    public async Task Shadow_OperatorSourcedCsv_StaysOperator(string csvSource)
    {
        WriteJobCsv($"{Job}_vdp1.csv");
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, OtherPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf",
            $"{JobCsvFolder}/{Job}_vdp1.csv", csvSource);
        using var _c = client;

        Assert.Equal(("Completed", "Blocked"), (entry.Status, entry.Outcome));
        Assert.Null(entry.ReasonCode);
        Assert.Equal("operator", entry.Report!.CsvChoice!.ChosenBy);
        Assert.Empty(entry.Report.CsvChoice.Samples);
    }

    [Fact]
    public async Task Shadow_ContentPickOff_NamePickVerifiedAsBefore()
    {
        WriteJobCsv($"{Job}_vdp1.csv");
        await using var app = ShadowApp(extra: new Dictionary<string, string?> { ["Verification:ContentPickEnabled"] = "false" });

        var (entry, client, _) = await RunShadowAsync(app, OtherPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf");
        using var _c = client;

        Assert.Equal(("Completed", "Blocked"), (entry.Status, entry.Outcome));
        Assert.Null(entry.ReasonCode);
        Assert.Equal("name", entry.Report!.CsvChoice!.ChosenBy);
        Assert.Empty(entry.Report.CsvChoice.Samples);
    }

    private void WriteDfNaarCsv(string name)
    {
        var dir = Path.Combine(_cermRoot, JobCsvFolder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name),
            "pdf_1,omschrijving_1,Artnr_1,sluitbarcode_1,etiketnummer_1\n" +
            "sluitetiket_rol_1.pdf,Testartikel | Rol 1 | 1 etiketten,,96385074,\n" +
            "artwork.pdf,,ART,96385074,001001\n" +
            "sluitetiket_rol_1.pdf,Testartikel | Rol 1 | 1 etiketten,,96385074,\n");
    }

    [Fact]
    public async Task Shadow_DfNaarCsvPick_SkipsContentCheck_StaysOnLegacyPath()
    {
        WriteDfNaarCsv($"{Job}_vdp1.csv");
        await using var app = ShadowApp(extra: new Dictionary<string, string?> { ["Shadow:DfNaarCsvEnabled"] = "true" });

        var (entry, client, jobId) = await RunShadowAsync(app, MatchingPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf");
        using var _c = client;

        // df_naar_csv PDFs carry per-roll markers R4 was not tuned on: no content check, no note, not unconfirmed.
        Assert.Equal("Completed", entry.Status);
        Assert.NotEqual("csv-content-mismatch", entry.ReasonCode);
        Assert.NotEqual("csv-unconfirmed", entry.ReasonCode);
        var report = entry.Report!;
        Assert.Null(report.BlockReason);
        Assert.Null(report.CsvChoice!.OperatorMessage);
        Assert.Equal("name", report.CsvChoice.ChosenBy);
        Assert.Empty(report.CsvChoice.Samples);
        Assert.DoesNotContain(report.Notes, n => n.StartsWith("Content check did not match"));
        using var dl = await client.GetAsync($"/api/pdf/jobs/{jobId}/download");
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
    }

    [Fact]
    public async Task Shadow_AmbiguousLookup_AllCandidatesDfNaarCsv_StaysAmbiguous()
    {
        WriteDfNaarCsv($"{Job}_vdp1.csv");
        WriteDfNaarCsv($"{Job}_vdp2.csv");
        await using var app = ShadowApp(extra: new Dictionary<string, string?> { ["Shadow:DfNaarCsvEnabled"] = "true" });

        var (entry, client, _) = await RunShadowAsync(app, MatchingPdf($"{Job}.pdf"), $"{Job}.pdf");
        using var _c = client;

        Assert.Equal(("Skipped", "csv-ambiguous"), (entry.Status, entry.ReasonCode));
    }

    [Fact]
    public async Task Shadow_NamePickUnrecognisedLayout_ContentMismatch_IsNotD1_KeepsLayoutResultWithNote()
    {
        // Lane columns R4 can read, but no pdf_k column: the full check cannot use this CSV.
        var dir = Path.Combine(_cermRoot, JobCsvFolder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"{Job}_vdp1.csv"),
            "Kolom_1,Kolom_2\n" + string.Concat(Enumerable.Range(1, Pages).Select(r => $"{V(r, 1)},{V(r, 2)}\n")));
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, OtherPdf($"{Job}_vdp1.pdf"), $"{Job}_vdp1.pdf");
        using var _c = client;

        Assert.Equal(("Completed", "NotChecked", "csv-layout-unknown"), (entry.Status, entry.Outcome, entry.ReasonCode));
        var report = entry.Report!;
        Assert.Null(report.BlockReason);
        Assert.Null(report.CsvChoice!.OperatorMessage);
        Assert.Equal("name", report.CsvChoice.ChosenBy);
        Assert.Contains(report.Notes, n => n.StartsWith("Content check did not match the picked CSV (0 of 6 sampled values)."));
    }

    // ---------- I1: the name pick passes R4 and so does a sibling ----------

    [Fact]
    public async Task Shadow_NamePickAndSiblingBothMatch_VerifiesThePick_ChosenByNameContent()
    {
        WriteJobCsv($"{Job}_BLAUW_vdp1.csv");
        WriteJobCsv($"{Job}_GEEL_vdp1.csv");
        await using var app = ShadowApp();

        var (entry, client, _) = await RunShadowAsync(app, MatchingPdf($"{Job}_BLAUW_vdp1.pdf"), $"{Job}_BLAUW_vdp1.pdf");
        using var _c = client;

        Assert.Equal(("Completed", "Passed"), (entry.Status, entry.Outcome));
        var report = entry.Report!;
        Assert.Equal($"{JobCsvFolder}/{Job}_BLAUW_vdp1.csv", report.CsvPath);
        Assert.Equal("name+content", report.CsvChoice!.ChosenBy);
        Assert.Null(report.CsvChoice.NamePointedTo);
        Assert.Equal(2, report.CsvChoice.Samples.Count);
        Assert.Equal(Pages, report.RowsChecked);
    }

    private static MultipartFormDataContent Form(string pdfPath, string fileName, string? csvPath, string? mode = null,
        string? csvSource = null)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(File.ReadAllBytes(pdfPath));
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        content.Add(file, "pdfFile", fileName);
        content.Add(new StringContent("0"), "rotationAngle");
        content.Add(new StringContent("Norm"), "order");
        if (csvPath != null) content.Add(new StringContent(csvPath), "csvPath");
        if (mode != null) content.Add(new StringContent(mode), "verificationMode");
        if (csvSource != null) content.Add(new StringContent(csvSource), "csvSource");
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
        Directory.CreateDirectory(Path.GetDirectoryName(bad)!);
        File.WriteAllText(bad, "");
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

    [Theory]
    [InlineData("a,b,c\n1,2,3\n", NotCheckedReasons.UnknownLayout, "Not checked: CSV layout not recognised")]
    [InlineData("pdf_1,omschrijving_1,Artnr_1,sluitbarcode_1\nleeg.pdf,Thee | Rol 1 | 10 etiketten,,00000000\n",
        NotCheckedReasons.DfNaarCsv, "Not checked: df_naar_csv CSV")]
    public async Task UnsupportedLayout_IsNotChecked_NotLocked(string content, string reasonCode, string headline)
    {
        var path = Path.Combine(_cermRoot, "Klant", "Formaat", "J1", "csv", "other.csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        var store = new MemoryStore();
        var progress = new ProgressService(NullLogger<ProgressService>.Instance);
        var jobId = progress.CreateJob();

        var result = await Service(new PdfPageInspectorFactory(), store)
            .ProcessPdfWithProgressFromPath(MatchingPdf(), "J1_vdp1.pdf", 0, "Norm", jobId, progress, path, VerificationMode.Rolls);

        Assert.True(result.Success);
        Assert.False(result.DownloadLocked);
        Assert.Equal(VerificationOutcome.NotChecked, result.Verification!.Outcome);
        Assert.StartsWith(headline, result.Verification.Headline);
        Assert.Equal(reasonCode, result.Verification.NotCheckedReason);
        Assert.Equal(VerificationOutcome.NotChecked, store.Saved[jobId].Report.Outcome);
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

        // The override released the job: the duplicate reports it as completed and unlocked.
        Assert.Equal("Completed", again.Stage);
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
    // ---------- legacy modes, fixed-barcode approvals ----------

    private sealed class ConfirmDto
    {
        public bool Success { get; set; }
        public bool Released { get; set; }
        public bool DownloadLocked { get; set; }
        public string? DownloadUrl { get; set; }
        public VerificationReport? Verification { get; set; }
        public string? Message { get; set; }
    }

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient client, string jobId, object body) =>
        client.PostAsJsonAsync($"/api/verification/{jobId}/confirm-fixed", body);

    private static async Task SeedApprovalAsync(SheetBuilderWebApplicationFactory app, string scope)
    {
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<ConsoleApp1_vdp_sheetbuilder.Data.SheetBuilderDbContext>();
        db.FixedBarcodeConfirmation.Add(new FixedBarcodeConfirmationEntity
        {
            Scope = scope, Symbology = "CODE_128", Value = FixedValue, ConfirmedBy = "Mike",
            Reason = "fixed artwork on every label", JobId = "earlier", ConfirmedAt = new DateTime(2026, 11, 24, 9, 0, 0),
        });
        await db.SaveChangesAsync();
    }

    private static async Task<IReadOnlyList<FixedBarcodeApproval>> ApprovalsAsync(SheetBuilderWebApplicationFactory app, string scope)
    {
        using var s = app.Services.CreateScope();
        return await s.ServiceProvider.GetRequiredService<IJobVerificationStore>().GetApprovalsAsync(scope);
    }

    /// <summary>The real store, except that approvals cannot be read.</summary>
    private sealed class ApprovalsDownStore : IJobVerificationStore
    {
        private readonly IJobVerificationStore _inner;
        public ApprovalsDownStore(ConsoleApp1_vdp_sheetbuilder.Data.SheetBuilderDbContext db) => _inner = new JobVerificationStore(db);
        public Task SaveAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report) =>
            _inner.SaveAsync(jobId, csvPath, outputFileName, report);
        public Task<JobVerificationEntity?> GetByJobAsync(string jobId) => _inner.GetByJobAsync(jobId);
        public Task<JobVerificationEntity?> GetByOutputFileAsync(string outputFileName) => _inner.GetByOutputFileAsync(outputFileName);
        public Task<bool> OverrideAsync(string jobId, string reason) => _inner.OverrideAsync(jobId, reason);
        public Task<IReadOnlyList<FixedBarcodeApproval>> GetApprovalsAsync(string scope) =>
            throw new InvalidOperationException("approvals table is locked");
        public Task<ConfirmFixedResult> ConfirmFixedBarcodesAsync(string jobId, string scope, string name, string reason) =>
            _inner.ConfirmFixedBarcodesAsync(jobId, scope, name, reason);
    }

    [Fact]
    public async Task ProcessWithProgress_LegacyQuickMode_RunsRolls()
    {
        var csv = WriteCsv();
        await using var app = App();
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MatchingPdf(), "J1_vdp1.pdf", csv, "Quick"));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("Completed", end.Stage);
        Assert.Equal(VerificationMode.Rolls, end.Result!.Verification!.Mode);
        Assert.Equal("Rolls", (await Stored(app, start.JobId!))!.Mode);
    }

    [Fact]
    public async Task DefaultModeFullInConfig_RunsRolls()
    {
        var csv = WriteCsv();
        await using var app = new SheetBuilderWebApplicationFactory(new Dictionary<string, string?>
        {
            ["Verification:CermRoot"] = _cermRoot,
            ["Verification:DefaultMode"] = "Full",
        });
        using var client = app.CreateClient();

        var start = await StartAsync(client, Form(MatchingPdf(), "J1_vdp1.pdf", csv));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("Completed", end.Stage);
        Assert.Equal(VerificationMode.Rolls, end.Result!.Verification!.Mode);
    }

    [Fact]
    public async Task FixedBarcode_ApprovedInScope_JobPasses()
    {
        var csv = WriteCsv();
        await using var app = App();
        using var client = app.CreateClient();
        await SeedApprovalAsync(app, "klant/FORMAAT");

        var start = await StartAsync(client, Form(FixedPdf(), "J1_vdp1.pdf", csv));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("Completed", end.Stage);
        var report = end.Result!.Verification!;
        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Contains($"fixed barcode CODE_128 '{FixedValue}' confirmed by Mike on 2026-11-24", report.Notes);
        Assert.Equal("Mike", Assert.Single(report.FixedBarcodes).ConfirmedBy);
    }

    [Fact]
    public async Task FixedBarcode_Unapproved_Blocks()
    {
        var csv = WriteCsv();
        await using var app = App();
        using var client = app.CreateClient();
        await SeedApprovalAsync(app, "Klant/AnderFormaat");

        var start = await StartAsync(client, Form(FixedPdf(), "J1_vdp1.pdf", csv));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("VerificationFailed", end.Stage);
        var finding = Assert.Single(end.Result!.Verification!.FixedBarcodes);
        Assert.Null(finding.ConfirmedBy);
        Assert.Equal(VerificationOutcome.Passed, end.Result.Verification.OutcomeIfFixedConfirmed);
    }

    [Fact]
    public async Task ApprovalsUnreadable_FixedBarcodeBlocks()
    {
        var csv = WriteCsv();
        await using var app = App(s => s.AddScoped<IJobVerificationStore, ApprovalsDownStore>());
        using var client = app.CreateClient();
        await SeedApprovalAsync(app, "Klant/Formaat");

        var start = await StartAsync(client, Form(FixedPdf(), "J1_vdp1.pdf", csv));
        var end = await WaitForEndAsync(client, start.JobId!);

        Assert.Equal("VerificationFailed", end.Stage);
        Assert.True(end.Result!.DownloadLocked);
        Assert.Null(Assert.Single(end.Result.Verification!.FixedBarcodes).ConfirmedBy);
        using var download = await client.GetAsync($"/api/pdf/jobs/{start.JobId}/download");
        Assert.Equal((HttpStatusCode)423, download.StatusCode);
    }

    [Fact]
    public async Task ConfirmFixed_SecondJobSameScope_PassesWithoutAsking()
    {
        var csvA = WriteCsv();
        var csvB = WriteCsv("J2_vdp1.csv", "Klant/Formaat/J2/csv");
        await using var app = App();
        using var client = app.CreateClient();

        var a = await WaitForEndAsync(client, (await StartAsync(client, Form(FixedPdf(), "J1_vdp1.pdf", csvA))).JobId!);
        Assert.Equal("VerificationFailed", a.Stage);

        using (var confirm = await ConfirmAsync(client, a.JobId!, new { name = "Mike", reason = "fixed artwork on every label" }))
        {
            Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
            Assert.True((await confirm.Content.ReadFromJsonAsync<ConfirmDto>(Json))!.Released);
        }

        var b = await WaitForEndAsync(client, (await StartAsync(client, Form(FixedPdf("J2_vdp1.pdf"), "J2_vdp1.pdf", csvB))).JobId!);
        Assert.Equal("Completed", b.Stage);
        Assert.Equal(VerificationOutcome.Passed, b.Result!.Verification!.Outcome);
        Assert.Equal("Mike", Assert.Single(b.Result.Verification.FixedBarcodes).ConfirmedBy);
    }

    [Fact]
    public async Task ConfirmFixed_ScopeInBody_IsIgnored()
    {
        var csvA = WriteCsv();
        var csvOther = WriteCsv("J3_vdp1.csv", "Ander/Formaat/J3/csv");
        await using var app = App();
        using var client = app.CreateClient();

        var a = await WaitForEndAsync(client, (await StartAsync(client, Form(FixedPdf(), "J1_vdp1.pdf", csvA))).JobId!);
        Assert.Equal("VerificationFailed", a.Stage);

        using (var confirm = await ConfirmAsync(client, a.JobId!,
                   new { name = "Mike", reason = "fixed artwork on every label", scope = "Ander/Formaat" }))
            Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);

        Assert.Single(await ApprovalsAsync(app, "Klant/Formaat"));
        Assert.Empty(await ApprovalsAsync(app, "Ander/Formaat"));

        var other = await WaitForEndAsync(client,
            (await StartAsync(client, Form(FixedPdf("J3_vdp1.pdf"), "J3_vdp1.pdf", csvOther))).JobId!);
        Assert.Equal("VerificationFailed", other.Stage);
        Assert.Null(Assert.Single(other.Result!.Verification!.FixedBarcodes).ConfirmedBy);
    }
}
