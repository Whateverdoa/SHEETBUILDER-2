using System.Diagnostics;
using System.Net;
using ConsoleApp1_vdp_sheetbuilder.Services.Shadow;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using ConsoleApp1_vdp_sheetbuilder.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Shadow;

/// <summary>The Shadow worker must never hold up the web server (final review C1).</summary>
public sealed class ShadowStartupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shadow-startup-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class BlockingInspectors : IPageInspectorFactory
    {
        public ManualResetEventSlim Gate { get; } = new(false);
        public ManualResetEventSlim Opened { get; } = new(false);

        public IPageInspector Open(string pdfPath)
        {
            Opened.Set();
            Gate.Wait(TimeSpan.FromSeconds(30));
            throw new InvalidOperationException("released by the test");
        }
    }

    [Fact]
    public async Task ApiAnswers_WhileAQueuedJobIsStillBeingVerified()
    {
        var storage = Path.Combine(_dir, "files");
        var cerm = Path.Combine(_dir, "cerm");
        var csvDir = Path.Combine(cerm, "Klant", "Formaat", "J1", "csv");
        Directory.CreateDirectory(csvDir);
        var csv = Path.Combine(csvDir, "J1.csv");
        File.WriteAllText(csv, "Kolom_1,pdf_1,omschrijving_1\nA1,leeg.pdf,\n");
        var pdf = Path.Combine(_dir, "J1.pdf");
        File.WriteAllText(pdf, "%PDF-1.4");
        // A job left in the queue by the previous run (restart with work pending).
        new ShadowSpool(Path.Combine(storage, "shadow"), new ShadowOptions())
            .Stage("job1", pdf, "J1.pdf", csv, VerificationPolicy.Shadow);

        var blocking = new BlockingInspectors();
        var sw = Stopwatch.StartNew();
        await using var app = new SheetBuilderWebApplicationFactory(new Dictionary<string, string?>
        {
            ["FileStorage:Directory"] = storage,
            ["Verification:CermRoot"] = cerm,
            ["Verification:Policy"] = "Shadow",
            ["Shadow:WorkerEnabled"] = "true",
            ["Shadow:PollSeconds"] = "1",
        }, s => s.AddSingleton<IPageInspectorFactory>(blocking));
        try
        {
            using var client = app.CreateClient();
            using var health = await client.GetAsync("/api/pdf/health");

            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"startup took {sw.Elapsed.TotalSeconds:F1} s");
            Assert.True(blocking.Opened.Wait(TimeSpan.FromSeconds(10)), "the worker did not pick up the queued job");
            Assert.False(blocking.Gate.IsSet);   // still verifying while the API answers
        }
        finally
        {
            blocking.Gate.Set();
        }
    }
}
