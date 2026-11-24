using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ConsoleApp1_vdp_sheetbuilder.Data.Entities;
using ConsoleApp1_vdp_sheetbuilder.Models;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using ConsoleApp1_vdp_sheetbuilder.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

/// <summary>
/// The download lock cannot be avoided (no public file path, job-keyed downloads, fail closed when the
/// store cannot be read), an operator override unlocks it, and the CSV lookup endpoints stay bounded.
/// A CSV that cannot be parsed blocks a job, which keeps these tests free of barcode rendering.
/// </summary>
public sealed class VerificationEndpointTests : IDisposable
{
    private const string Upload = "J1_vdp1.pdf";
    private const string CleanName = "J1_vdp1_A0_NORM.pdf";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _work = Path.Combine(Path.GetTempPath(), "verify-endpoints-" + Guid.NewGuid().ToString("N"));
    private readonly string _cermRoot;
    private readonly string _pdf;

    public VerificationEndpointTests()
    {
        _cermRoot = Path.Combine(_work, "cerm");
        Directory.CreateDirectory(Path.Combine(_cermRoot, "Klant", "Formaat", "916202_612503", "csv"));
        File.WriteAllText(Path.Combine(_cermRoot, "Klant", "Formaat", "916202_612503", "csv", "916202_612503 VDP_1.csv"), "a,b\n");
        File.WriteAllText(Path.Combine(_cermRoot, "bad.csv"), "a,b,c\n1,2,3\n");
        _pdf = Path.Combine(_work, "input.pdf");
        using var sample = PdfSampleFactory.CreateSamplePdf(pageCount: 2);
        using var file = File.Create(_pdf);
        sample.CopyTo(file);
    }

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { }
    }

    // ---------- harness ----------

    private SheetBuilderWebApplicationFactory App(Action<IServiceCollection>? services = null,
        IDictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Verification:CermRoot"] = _cermRoot,
            ["Verification:DefaultMode"] = "Quick",
        };
        foreach (var (k, v) in extra ?? new Dictionary<string, string?>()) settings[k] = v;
        return new SheetBuilderWebApplicationFactory(settings, services);
    }

    private MultipartFormDataContent Form(bool blocked)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(File.ReadAllBytes(_pdf));
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
        content.Add(file, "pdfFile", Upload);
        content.Add(new StringContent("0"), "rotationAngle");
        content.Add(new StringContent("Norm"), "order");
        if (blocked) content.Add(new StringContent("bad.csv"), "csvPath");
        return content;
    }

    private sealed class StatusDto
    {
        public bool Success { get; set; }
        public string? JobId { get; set; }
        public string? Stage { get; set; }
        public bool DuplicateOf { get; set; }
        public PdfProcessingResponse? Result { get; set; }
    }

    private sealed class LockedDto
    {
        public bool Success { get; set; }
        public bool Locked { get; set; }
        public string? Headline { get; set; }
    }

    private sealed class OverrideDto
    {
        public bool Success { get; set; }
        public bool DownloadLocked { get; set; }
        public string? DownloadUrl { get; set; }
        public string? Message { get; set; }
    }

    private static async Task<StatusDto> RunJobAsync(HttpClient client, MultipartFormDataContent form)
    {
        using var response = await client.PostAsync("/api/pdf/process-with-progress", form);
        response.EnsureSuccessStatusCode();
        var start = (await response.Content.ReadFromJsonAsync<StatusDto>(Json))!;
        return await StatusAsync(client, start.JobId!, waitForEnd: true);
    }

    private static async Task<StatusDto> StatusAsync(HttpClient client, string jobId, bool waitForEnd = false)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var status = (await client.GetFromJsonAsync<StatusDto>($"/api/pdf/status/{jobId}", Json))!;
            if (!waitForEnd || status.Stage is "Completed" or "VerificationFailed" or "Failed") return status;
            await Task.Delay(100);
        }
        throw new TimeoutException("Job did not finish.");
    }

    private static string JobDownload(string jobId) => $"/api/pdf/jobs/{jobId}/download";

    private static async Task<JobVerificationEntity?> Stored(SheetBuilderWebApplicationFactory app, string jobId)
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IJobVerificationStore>().GetByJobAsync(jobId);
    }

    private static Task<HttpResponseMessage> OverrideAsync(HttpClient client, string jobId, string reason) =>
        client.PostAsJsonAsync($"/api/verification/{jobId}/override", new { reason });

    // ---------- storage: no public path ----------

    [Fact]
    public async Task StaticUploadsPath_Returns404()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var end = await RunJobAsync(client, Form(blocked: false));
        Assert.Equal("Completed", end.Stage);

        var output = Directory.EnumerateFiles(app.StoragePath, "*_" + CleanName).SingleOrDefault();
        Assert.NotNull(output);
        Assert.False(Directory.Exists(Path.Combine(app.WebRootPath, "uploads"))
                     && Directory.EnumerateFiles(Path.Combine(app.WebRootPath, "uploads")).Any());

        // also a leftover in the old public folder is not served
        Directory.CreateDirectory(Path.Combine(app.WebRootPath, "uploads"));
        File.WriteAllText(Path.Combine(app.WebRootPath, "uploads", "old.pdf"), "x");

        foreach (var url in new[] { "/uploads/" + Path.GetFileName(output), "/uploads/old.pdf" })
        {
            using var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    // ---------- lock ----------

    [Fact]
    public async Task Download_LockedJob_Returns423()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var end = await RunJobAsync(client, Form(blocked: true));
        Assert.Equal("VerificationFailed", end.Stage);
        Assert.True(end.Result!.DownloadLocked);
        Assert.Null(end.Result.DownloadUrl);

        using var response = await client.GetAsync(JobDownload(end.JobId!));
        Assert.Equal((HttpStatusCode)423, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<LockedDto>(Json))!;
        Assert.False(body.Success);
        Assert.True(body.Locked);
        Assert.StartsWith("CSV could not be read", body.Headline);

    }

    [Fact]
    public async Task SameCleanName_DownloadIsKeyedPerJob()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var blocked = await RunJobAsync(client, Form(blocked: true));
        var open = await RunJobAsync(client, Form(blocked: false));
        Assert.Equal("VerificationFailed", blocked.Stage);
        Assert.Equal("Completed", open.Stage);
        Assert.Equal(blocked.Result!.OutputFileName, open.Result!.OutputFileName);
        Assert.Equal(JobDownload(open.JobId!), open.Result.DownloadUrl);

        using (var r = await client.GetAsync(JobDownload(blocked.JobId!)))
            Assert.Equal((HttpStatusCode)423, r.StatusCode);
        using (var r = await client.GetAsync(JobDownload(open.JobId!)))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal(CleanName, r.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        }

        // each job's record names its own physical file
        Assert.NotEqual((await Stored(app, blocked.JobId!))!.OutputFileName, (await Stored(app, open.JobId!))!.OutputFileName);
    }

    [Fact]
    public async Task StoreUnreadable_Download_Returns503()
    {
        await using var app = App(s => s.AddScoped<IJobVerificationStore, UnreadableStore>());
        using var client = app.CreateClient();

        var end = await RunJobAsync(client, Form(blocked: false));
        Assert.Equal("Completed", end.Stage);

        using var response = await client.GetAsync(JobDownload(end.JobId!));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotEqual("application/pdf", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task LegacyFilenameRoute_Returns404_DuringAndAfterVerification()
    {
        var csv = Path.Combine(_cermRoot, "good.csv");
        File.WriteAllText(csv, "Kolom_1,pdf_1,omschrijving_1\n1,a.pdf,x\n2,a.pdf,x\n");
        var gate = new GatedInspectors();
        await using var app = App(s => s.AddSingleton<IPageInspectorFactory>(gate));
        using var client = app.CreateClient();

        var form = Form(blocked: false);
        form.Add(new StringContent("good.csv"), "csvPath");
        using var startResponse = await client.PostAsync("/api/pdf/process-with-progress", form);
        var start = (await startResponse.Content.ReadFromJsonAsync<StatusDto>(Json))!;

        // mid-verification: the output exists, no record yet
        Assert.True(gate.Entered.Wait(TimeSpan.FromSeconds(30)), "verification did not start");
        var physical = Path.GetFileName(Assert.Single(Directory.EnumerateFiles(app.StoragePath, "*_" + CleanName)));
        foreach (var name in new[] { CleanName, physical, "*" + CleanName, "*" })
        {
            using var r = await client.GetAsync($"/api/pdf/download/{Uri.EscapeDataString(name)}");
            Assert.True(r.StatusCode == HttpStatusCode.NotFound, $"{name}: {r.StatusCode}");
        }
        using (var r = await client.GetAsync(JobDownload(start.JobId!)))
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

        gate.Release.Set();
        var end = await StatusAsync(client, start.JobId!, waitForEnd: true);
        Assert.Equal("VerificationFailed", end.Stage);
        foreach (var name in new[] { CleanName, physical })
        {
            using var r = await client.GetAsync($"/api/pdf/download/{Uri.EscapeDataString(name)}");
            Assert.True(r.StatusCode == HttpStatusCode.NotFound, $"{name}: {r.StatusCode}");
        }
    }

    [Fact]
    public async Task Browse_ClientAbort_ReturnsWithoutError()
    {
        var hang = new CermFs(
            p => { Thread.Sleep(TimeSpan.FromSeconds(3)); return Array.Empty<string>(); },
            p => Array.Empty<string>());
        var controller = new ConsoleApp1_vdp_sheetbuilder.Controllers.VerificationController(
            new UnreadableStore(), new CermJobIndex(new VerificationOptions { CermRoot = _cermRoot }, hang), hang,
            Microsoft.Extensions.Options.Options.Create(new VerificationOptions { CermRoot = _cermRoot, LookupTimeoutSeconds = 30 }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ConsoleApp1_vdp_sheetbuilder.Controllers.VerificationController>.Instance);
        using var aborted = new CancellationTokenSource();
        controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestAborted = aborted.Token }
        };

        var call = controller.Browse("Klant");
        aborted.Cancel();
        var result = await call;

        Assert.IsType<Microsoft.AspNetCore.Mvc.EmptyResult>(result.Result);
    }

    [Fact]
    public async Task UnknownJob_Download_Returns404()
    {
        await using var app = App();
        using var client = app.CreateClient();

        using var response = await client.GetAsync(JobDownload("nope"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task SyncProcess_Blocked_HasNoDownloadUrl()
    {
        await using var app = App();
        using var client = app.CreateClient();

        using var response = await client.PostAsync("/api/pdf/process", Form(blocked: true));
        response.EnsureSuccessStatusCode();
        var payload = (await response.Content.ReadFromJsonAsync<PdfProcessingResponse>(Json))!;

        Assert.True(payload.DownloadLocked);
        Assert.Null(payload.DownloadUrl);
        using var download = await client.GetAsync(JobDownload(payload.JobId!));
        Assert.Equal((HttpStatusCode)423, download.StatusCode);
    }

    [Fact]
    public async Task DuplicateOfBlockedJob_HasNoDownloadUrl_UntilOverride()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var first = await RunJobAsync(client, Form(blocked: true));

        using (var again = await client.PostAsync("/api/pdf/process-with-progress", Form(blocked: true)))
        {
            var dto = (await again.Content.ReadFromJsonAsync<StatusDto>(Json))!;
            Assert.True(dto.DuplicateOf);
            Assert.True(dto.Result!.DownloadLocked);
            Assert.Null(dto.Result.DownloadUrl);
        }

        using (var ok = await OverrideAsync(client, first.JobId!, "Checked by hand - Mike"))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        using (var again = await client.PostAsync("/api/pdf/process-with-progress", Form(blocked: true)))
        {
            var dto = (await again.Content.ReadFromJsonAsync<StatusDto>(Json))!;
            Assert.False(dto.Result!.DownloadLocked);
            Assert.Equal(JobDownload(first.JobId!), dto.Result.DownloadUrl);
        }
    }

    // ---------- override ----------

    [Fact]
    public async Task Override_ThenDownload_Returns200()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var end = await RunJobAsync(client, Form(blocked: true));

        using var response = await OverrideAsync(client, end.JobId!, "  Checked by hand - Mike  ");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<OverrideDto>(Json))!;
        Assert.True(body.Success);
        Assert.False(body.DownloadLocked);
        Assert.Equal(JobDownload(end.JobId!), body.DownloadUrl);

        using var download = await client.GetAsync(body.DownloadUrl);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("application/pdf", download.Content.Headers.ContentType?.MediaType);
        Assert.NotEmpty(await download.Content.ReadAsByteArrayAsync());

        var stored = await Stored(app, end.JobId!);
        Assert.Equal("Checked by hand - Mike", stored!.OverrideReason);
        Assert.NotNull(stored.OverrideAt);
    }

    [Fact]
    public async Task Status_AfterOverride_ReportsUnlockedWithJobUrl()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var end = await RunJobAsync(client, Form(blocked: true));
        using (await OverrideAsync(client, end.JobId!, "Checked by hand - Mike")) { }

        var status = await StatusAsync(client, end.JobId!);

        Assert.False(status.Result!.DownloadLocked);
        Assert.Equal(JobDownload(end.JobId!), status.Result.DownloadUrl);
        Assert.Equal(VerificationOutcome.Blocked, status.Result.Verification!.Outcome);
    }

    [Fact]
    public async Task Override_ShortReason_Returns400()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var end = await RunJobAsync(client, Form(blocked: true));

        using var response = await OverrideAsync(client, end.JobId!, "  too short  ");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<OverrideDto>(Json))!;
        Assert.Equal("Reason must be at least 10 characters", body.Message);

        using var download = await client.GetAsync(JobDownload(end.JobId!));
        Assert.Equal((HttpStatusCode)423, download.StatusCode);
    }

    [Fact]
    public async Task Override_NotBlockedOrUnknownOrTwice_IsRejected()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var open = await RunJobAsync(client, Form(blocked: false));
        using (var r = await OverrideAsync(client, open.JobId!, "Checked by hand - Mike"))
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        using (var r = await OverrideAsync(client, "nope", "Checked by hand - Mike"))
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

        var blocked = await RunJobAsync(client, Form(blocked: true));
        using (var r = await OverrideAsync(client, blocked.JobId!, "Checked by hand - Mike"))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await OverrideAsync(client, blocked.JobId!, "Second reason, other person"))
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("Checked by hand - Mike", (await Stored(app, blocked.JobId!))!.OverrideReason);
    }

    [Fact]
    public async Task Override_StoreUnreadable_Returns503()
    {
        await using var app = App(s => s.AddScoped<IJobVerificationStore, UnreadableStore>());
        using var client = app.CreateClient();

        using var r = await OverrideAsync(client, "anyjob", "Checked by hand - Mike");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
    }

    // ---------- lookup ----------

    [Fact]
    public async Task Locate_ReturnsFound()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var result = (await client.GetFromJsonAsync<CsvLookupResult>(
            "/api/verification/locate?fileName=" + Uri.EscapeDataString("916202_1 barcode_VDP_1_35x980-vdp.pdf"), Json))!;

        Assert.Equal("found", result.Status);
        Assert.Equal(Path.Combine(_cermRoot, "Klant", "Formaat", "916202_612503", "csv", "916202_612503 VDP_1.csv"), result.CsvPath);
    }

    [Fact]
    public async Task Locate_MissingFileName_Returns400()
    {
        await using var app = App();
        using var client = app.CreateClient();

        using var r = await client.GetAsync("/api/verification/locate");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task JobIndex_IsSingleton_RefreshedAtStartup()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var index = app.Services.GetRequiredService<CermJobIndex>();
        Assert.Same(index, app.Services.GetRequiredService<CermJobIndex>());
        for (var i = 0; i < 100 && index.LastRefreshed == null; i++) await Task.Delay(50);
        Assert.NotNull(index.LastRefreshed);
        Assert.Single(index.FindJobFolders("916202"));
    }

    [Fact]
    public async Task Browse_ListsFoldersAndCsv()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var root = (await client.GetFromJsonAsync<CermEntry[]>("/api/verification/browse", Json))!;
        Assert.Equal(new[] { "Klant", "bad.csv" }, root.Select(e => e.Name));

        var csv = (await client.GetFromJsonAsync<CermEntry[]>(
            "/api/verification/browse?path=" + Uri.EscapeDataString("Klant/Formaat/916202_612503/csv"), Json))!;
        Assert.Equal("Klant/Formaat/916202_612503/csv/916202_612503 VDP_1.csv", Assert.Single(csv).RelativePath);
    }

    [Theory]
    [InlineData("../")]
    [InlineData("Klant/../../..")]
    public async Task Browse_OutsideRoot_Returns403(string path)
    {
        await using var app = App();
        using var client = app.CreateClient();

        using var r = await client.GetAsync("/api/verification/browse?path=" + Uri.EscapeDataString(path));
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Fact]
    public async Task Browse_PathWithInvalidCharacters_Returns400()
    {
        await using var app = App();
        using var client = app.CreateClient();

        using var r = await client.GetAsync("/api/verification/browse?path=" + Uri.EscapeDataString("Klant\0x"));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Browse_MissingFolder_Returns404()
    {
        await using var app = App();
        using var client = app.CreateClient();

        using var r = await client.GetAsync("/api/verification/browse?path=Nope");
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    [Fact]
    public async Task Browse_SlowShare_Returns504()
    {
        var hang = new CermFs(
            p => { Thread.Sleep(TimeSpan.FromSeconds(10)); return Array.Empty<string>(); },
            p => Array.Empty<string>());
        await using var app = App(s => s.AddSingleton(hang),
            new Dictionary<string, string?> { ["Verification:LookupTimeoutSeconds"] = "1" });
        using var client = app.CreateClient();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var r = await client.GetAsync("/api/verification/browse?path=Klant");
        Assert.Equal(HttpStatusCode.GatewayTimeout, r.StatusCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    /// <summary>Blocks the first inspector open until released, then fails (the job ends Blocked).</summary>
    private sealed class GatedInspectors : IPageInspectorFactory
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public IPageInspector Open(string pdfPath)
        {
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(30));
            throw new InvalidOperationException("inspector unavailable");
        }
    }

    /// <summary>Saves (fails silently for non-blocked jobs) but can never be read.</summary>
    private sealed class UnreadableStore : IJobVerificationStore
    {
        public Task SaveAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report) =>
            throw new InvalidOperationException("database is down");
        public Task<JobVerificationEntity?> GetByJobAsync(string jobId) =>
            throw new InvalidOperationException("database is down");
        public Task<JobVerificationEntity?> GetByOutputFileAsync(string outputFileName) =>
            throw new InvalidOperationException("database is down");
        public Task<bool> OverrideAsync(string jobId, string reason) =>
            throw new InvalidOperationException("database is down");
        public Task<IReadOnlyList<FixedBarcodeApproval>> GetApprovalsAsync(string scope) =>
            throw new InvalidOperationException("database is down");
        public Task<ConfirmFixedResult> ConfirmFixedBarcodesAsync(string jobId, string scope, string name, string reason) =>
            throw new InvalidOperationException("database is down");
    }
}
