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
        // Empty = unreadable: still Blocked. (A readable unknown layout such as "a,b,c" is Not checked since Stage 1.)
        File.WriteAllText(Path.Combine(_cermRoot, "bad.csv"), "");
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
        Assert.Equal("Completed", status.Stage);

        using var again = await client.PostAsync("/api/pdf/process-with-progress", Form(blocked: true));
        var dto = (await again.Content.ReadFromJsonAsync<StatusDto>(Json))!;
        Assert.True(dto.DuplicateOf);
        Assert.Equal("Completed", dto.Stage);
        Assert.False(dto.Result!.DownloadLocked);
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

    // ---------- confirm fixed barcodes ----------

    private const string ReleasedHeadline = "Passed: 2 rows checked, all barcodes and printed numbers match the CSV";
    private const string FixedReason = "fixed artwork on every label";

    private sealed class ConfirmDto
    {
        public bool Success { get; set; }
        public bool Released { get; set; }
        public bool DownloadLocked { get; set; }
        public string? DownloadUrl { get; set; }
        public VerificationReport? Verification { get; set; }
        public string? Message { get; set; }
        public string? Code { get; set; }
    }

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient client, string jobId, string? name, string? reason) =>
        client.PostAsJsonAsync($"/api/verification/{jobId}/confirm-fixed", new { name, reason });

    private string KlantCsv => Path.Combine(_cermRoot, "Klant", "Formaat", "916202_612503", "csv", "916202_612503 VDP_1.csv");

    /// <summary>A blocked job (real output on disk) whose stored report blocks on an unconfirmed fixed barcode;
    /// with <paramref name="otherBlocking"/> something else blocks too.</summary>
    private async Task<string> FixedBlockedJobAsync(SheetBuilderWebApplicationFactory app, HttpClient client, bool otherBlocking = false)
    {
        var end = await RunJobAsync(client, Form(blocked: true));
        Assert.Equal("VerificationFailed", end.Stage);
        var report = new VerificationReport(VerificationOutcome.Blocked,
            "extra barcode found in lane 1: CODE_128 'ORD5001', same on every label — is this fixed artwork?",
            VerificationMode.Rolls, 2, 2, 2, Array.Empty<LaneFinding>(), Array.Empty<RowProblem>())
        {
            FixedBarcodes = new[]
            {
                new FixedBarcodeFinding("CODE_128", "ORD5001", new[] { 1 }, 2, null, null,
                    "extra barcode found in lane 1: CODE_128 'ORD5001', same on every label — is this fixed artwork?")
            },
            StaticBarcodes = new[] { "ORD5001" },
            OutcomeIfFixedConfirmed = otherBlocking ? null : VerificationOutcome.Passed,
            HeadlineIfFixedConfirmed = otherBlocking ? null : ReleasedHeadline,
        };
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobVerificationStore>();
        var record = (await store.GetByJobAsync(end.JobId!))!;
        await store.SaveAsync(end.JobId!, KlantCsv, record.OutputFileName, report);
        return end.JobId!;
    }

    [Fact]
    public async Task ConfirmFixed_ReleasesJob_ThenDownload200()
    {
        await using var app = App();
        using var client = app.CreateClient();
        var jobId = await FixedBlockedJobAsync(app, client);

        using var response = await ConfirmAsync(client, jobId, "  Mike  ", FixedReason);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<ConfirmDto>(Json))!;
        Assert.True(body.Success);
        Assert.True(body.Released);
        Assert.False(body.DownloadLocked);
        Assert.Equal(JobDownload(jobId), body.DownloadUrl);
        Assert.Equal(VerificationOutcome.Passed, body.Verification!.Outcome);
        Assert.Equal(ReleasedHeadline, body.Verification.Headline);
        Assert.Equal("Mike", Assert.Single(body.Verification.FixedBarcodes).ConfirmedBy);

        using (var download = await client.GetAsync(body.DownloadUrl))
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("application/pdf", download.Content.Headers.ContentType?.MediaType);
        }

        var status = await StatusAsync(client, jobId);
        Assert.False(status.Result!.DownloadLocked);
        Assert.Equal(JobDownload(jobId), status.Result.DownloadUrl);

        // the confirmation lands in the job's customer/format scope
        using var scope = app.Services.CreateScope();
        var approval = Assert.Single(await scope.ServiceProvider.GetRequiredService<IJobVerificationStore>()
            .GetApprovalsAsync("Klant/Formaat"));
        Assert.Equal("Mike", approval.ConfirmedBy);
    }

    [Fact]
    public async Task ConfirmFixed_OtherReasonsRemain_Still423()
    {
        await using var app = App();
        using var client = app.CreateClient();
        var jobId = await FixedBlockedJobAsync(app, client, otherBlocking: true);

        using (var response = await ConfirmAsync(client, jobId, "Mike", FixedReason))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = (await response.Content.ReadFromJsonAsync<ConfirmDto>(Json))!;
            Assert.True(body.Success);
            Assert.False(body.Released);
            Assert.True(body.DownloadLocked);
            Assert.Null(body.DownloadUrl);
            Assert.Equal(VerificationOutcome.Blocked, body.Verification!.Outcome);
            Assert.Equal("Mike", Assert.Single(body.Verification.FixedBarcodes).ConfirmedBy);
        }

        using (var download = await client.GetAsync(JobDownload(jobId)))
            Assert.Equal((HttpStatusCode)423, download.StatusCode);
        Assert.True((await StatusAsync(client, jobId)).Result!.DownloadLocked);

        using (var ok = await OverrideAsync(client, jobId, "Checked by hand - Mike"))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using (var download = await client.GetAsync(JobDownload(jobId)))
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
    }

    private async Task<StatusDto> DuplicateAsync(HttpClient client)
    {
        using var again = await client.PostAsync("/api/pdf/process-with-progress", Form(blocked: true));
        var dto = (await again.Content.ReadFromJsonAsync<StatusDto>(Json))!;
        Assert.True(dto.DuplicateOf);
        return dto;
    }

    [Fact]
    public async Task StatusAndDuplicate_AfterConfirmRelease_ReturnStoredReport_Completed()
    {
        await using var app = App();
        using var client = app.CreateClient();
        var jobId = await FixedBlockedJobAsync(app, client);
        using (var r = await ConfirmAsync(client, jobId, "Mike", FixedReason))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        foreach (var dto in new[] { await StatusAsync(client, jobId), await DuplicateAsync(client) })
        {
            Assert.Equal("Completed", dto.Stage);
            Assert.False(dto.Result!.DownloadLocked);
            Assert.Equal(JobDownload(jobId), dto.Result.DownloadUrl);
            Assert.Equal(VerificationOutcome.Passed, dto.Result.Verification!.Outcome);
            Assert.Equal(ReleasedHeadline, dto.Result.Verification.Headline);
            Assert.Equal("Mike", Assert.Single(dto.Result.Verification.FixedBarcodes).ConfirmedBy);
        }
    }

    [Fact]
    public async Task StatusAndDuplicate_ConfirmedStillBlocked_ReturnStoredReport_Locked()
    {
        await using var app = App();
        using var client = app.CreateClient();
        var jobId = await FixedBlockedJobAsync(app, client, otherBlocking: true);
        using (var r = await ConfirmAsync(client, jobId, "Mike", FixedReason))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        foreach (var dto in new[] { await StatusAsync(client, jobId), await DuplicateAsync(client) })
        {
            Assert.Equal("VerificationFailed", dto.Stage);
            Assert.True(dto.Result!.DownloadLocked);
            Assert.Null(dto.Result.DownloadUrl);
            Assert.Equal(VerificationOutcome.Blocked, dto.Result.Verification!.Outcome);
            // the confirmed finding, so the panel does not offer the confirmation again
            Assert.Equal("Mike", Assert.Single(dto.Result.Verification.FixedBarcodes).ConfirmedBy);
        }
    }

    [Fact]
    public async Task StatusAndDuplicate_StoreUnreadable_StayLockedWithCachedReport()
    {
        var store = new StoreSwitch();
        await using var app = App(s =>
        {
            s.AddSingleton(store);
            s.AddScoped<JobVerificationStore>();
            s.AddScoped<IJobVerificationStore>(sp => new SwitchableStore(sp.GetRequiredService<JobVerificationStore>(), store));
        });
        using var client = app.CreateClient();
        var jobId = await FixedBlockedJobAsync(app, client);
        using (var r = await ConfirmAsync(client, jobId, "Mike", FixedReason))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        store.Broken = true;
        foreach (var dto in new[] { await StatusAsync(client, jobId), await DuplicateAsync(client) })
        {
            Assert.Equal("VerificationFailed", dto.Stage);
            Assert.True(dto.Result!.DownloadLocked);
            Assert.Null(dto.Result.DownloadUrl);
            Assert.Equal(VerificationOutcome.Blocked, dto.Result.Verification!.Outcome);
            Assert.Empty(dto.Result.Verification.FixedBarcodes); // the cached report: the unreadable CSV
        }
        using (var download = await client.GetAsync(JobDownload(jobId)))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, download.StatusCode);
    }

    [Fact]
    public async Task ConfirmFixed_ShortName_400_ShortReason_400()
    {
        await using var app = App();
        using var client = app.CreateClient();
        var jobId = await FixedBlockedJobAsync(app, client);

        foreach (var name in new string?[] { null, "", "  M  " })
        {
            using var r = await ConfirmAsync(client, jobId, name, FixedReason);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal("Name must be at least 2 characters", (await r.Content.ReadFromJsonAsync<ConfirmDto>(Json))!.Message);
        }
        foreach (var reason in new string?[] { null, "  123456789  " })
        {
            using var r = await ConfirmAsync(client, jobId, "Mike", reason);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal("Reason must be at least 10 characters", (await r.Content.ReadFromJsonAsync<ConfirmDto>(Json))!.Message);
        }

        using (var download = await client.GetAsync(JobDownload(jobId)))
            Assert.Equal((HttpStatusCode)423, download.StatusCode);
        using var scope = app.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IJobVerificationStore>().GetApprovalsAsync("Klant/Formaat"));
    }

    [Fact]
    public async Task ConfirmFixed_StoreUnavailable_503()
    {
        await using var app = App(s => s.AddScoped<IJobVerificationStore, UnreadableStore>());
        using var client = app.CreateClient();

        using var r = await ConfirmAsync(client, "anyjob", "Mike", FixedReason);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
    }

    [Fact]
    public async Task ConfirmFixed_UnknownJob404_NotBlockedOverriddenNothingToConfirm409()
    {
        await using var app = App();
        using var client = app.CreateClient();

        using (var r = await ConfirmAsync(client, "nope", "Mike", FixedReason))
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

        // The code is what the client acts on; the message is for the operator.
        async Task Conflict(string jobId, string message, string code)
        {
            using var r = await ConfirmAsync(client, jobId, "Mike", FixedReason);
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            var body = (await r.Content.ReadFromJsonAsync<ConfirmDto>(Json))!;
            Assert.Equal(message, body.Message);
            Assert.Equal(code, body.Code);
        }

        var open = await RunJobAsync(client, Form(blocked: false));
        await Conflict(open.JobId!, "This job is not blocked.", "not-blocked");

        var plain = await RunJobAsync(client, Form(blocked: true)); // blocked by an unreadable CSV only
        await Conflict(plain.JobId!, "This job has no unconfirmed fixed barcode.", "nothing-to-confirm");

        var overridden = await FixedBlockedJobAsync(app, client);
        using (await OverrideAsync(client, overridden, "Checked by hand - Mike")) { }
        await Conflict(overridden, "This job has already been overridden.", "already-overridden");
    }

    [Fact]
    public async Task OldQuickRow_OverrideAndDownloadStillWork()
    {
        await using var app = App();
        using var client = app.CreateClient();
        var end = await RunJobAsync(client, Form(blocked: true));

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ConsoleApp1_vdp_sheetbuilder.Data.SheetBuilderDbContext>();
            var row = db.JobVerification.Single(v => v.JobId == end.JobId);
            row.Mode = "Quick";
            row.ReportJson = "{\"outcome\":\"Blocked\",\"headline\":\"Wrong barcodes in lane 2\",\"mode\":\"Quick\"," +
                             "\"csvRows\":2,\"pdfPages\":2,\"rowsChecked\":2,\"lanes\":[],\"examples\":[]}";
            await db.SaveChangesAsync();
        }

        using (var locked = await client.GetAsync(JobDownload(end.JobId!)))
        {
            Assert.Equal((HttpStatusCode)423, locked.StatusCode);
            Assert.Equal("Wrong barcodes in lane 2", (await locked.Content.ReadFromJsonAsync<LockedDto>(Json))!.Headline);
        }
        using (var r = await ConfirmAsync(client, end.JobId!, "Mike", FixedReason))
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        using (var ok = await OverrideAsync(client, end.JobId!, "Checked by hand - Mike"))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using (var download = await client.GetAsync(JobDownload(end.JobId!)))
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("Quick", (await Stored(app, end.JobId!))!.Mode);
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
    public async Task Locate_ReturnsScoredAndChosenBy()
    {
        await using var app = App();
        using var client = app.CreateClient();

        var json = await client.GetStringAsync(
            "/api/verification/locate?fileName=" + Uri.EscapeDataString("916202_1 barcode_VDP_1_35x980-vdp.pdf"));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("name", doc.RootElement.GetProperty("chosenBy").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Array, doc.RootElement.GetProperty("scored").ValueKind);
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

    private sealed class StoreSwitch
    {
        public volatile bool Broken;
    }

    /// <summary>The real store until <see cref="StoreSwitch.Broken"/> is set; then every call throws.</summary>
    private sealed class SwitchableStore : IJobVerificationStore
    {
        private readonly IJobVerificationStore _inner;
        private readonly StoreSwitch _switch;
        public SwitchableStore(IJobVerificationStore inner, StoreSwitch @switch) => (_inner, _switch) = (inner, @switch);
        private T Use<T>(Func<IJobVerificationStore, T> call) =>
            _switch.Broken ? throw new InvalidOperationException("database is down") : call(_inner);
        public Task SaveAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report) =>
            Use(s => s.SaveAsync(jobId, csvPath, outputFileName, report));
        public Task<JobVerificationEntity?> GetByJobAsync(string jobId) => Use(s => s.GetByJobAsync(jobId));
        public Task<JobVerificationEntity?> GetByOutputFileAsync(string outputFileName) =>
            Use(s => s.GetByOutputFileAsync(outputFileName));
        public Task<bool> OverrideAsync(string jobId, string reason) => Use(s => s.OverrideAsync(jobId, reason));
        public Task<IReadOnlyList<FixedBarcodeApproval>> GetApprovalsAsync(string scope) => Use(s => s.GetApprovalsAsync(scope));
        public Task<ConfirmFixedResult> ConfirmFixedBarcodesAsync(string jobId, string scope, string name, string reason) =>
            Use(s => s.ConfirmFixedBarcodesAsync(jobId, scope, name, reason));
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
