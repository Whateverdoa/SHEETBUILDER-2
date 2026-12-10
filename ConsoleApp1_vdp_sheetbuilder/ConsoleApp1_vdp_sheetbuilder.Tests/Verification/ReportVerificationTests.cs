using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using ConsoleApp1_vdp_sheetbuilder.Data;
using ConsoleApp1_vdp_sheetbuilder.Data.Entities;
using ConsoleApp1_vdp_sheetbuilder.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class ReportVerificationTests : IDisposable
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), "rv_" + Guid.NewGuid().ToString("N") + ".db");
    private readonly ServiceProvider _sp;
    private static readonly DateTime Day = new(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc);

    public ReportVerificationTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<SheetBuilderDbContext>(o => o.UseSqlite($"Data Source={_dbFile}"));
        _sp = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _sp.Dispose();
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbFile); } catch { }
    }

    private ReportService Service() =>
        new(_sp.GetRequiredService<IServiceScopeFactory>(), null!, NullLogger<ReportService>.Instance);

    private Task Seed(params (string Outcome, bool Overridden, DateTime At)[] rows) =>
        SeedWithReasons(rows.Select(r => (r.Outcome, r.Overridden, r.At, (string?)null)).ToArray());

    private async Task SeedWithReasons(params (string Outcome, bool Overridden, DateTime At, string? Reason)[] rows)
    {
        await DatabaseInitializer.InitializeAsync(_sp);
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();
        var i = 0;
        foreach (var (outcome, overridden, at, reason) in rows)
        {
            db.JobVerification.Add(new JobVerificationEntity
            {
                JobId = "job" + i++, OutputFileName = "o.pdf", Outcome = outcome, CreatedAt = at,
                OverrideReason = overridden ? "reason" : null, OverrideAt = overridden ? at : null,
                ReportJson = reason is null ? "{}" : $"{{\"notCheckedReason\":\"{reason}\"}}"
            });
        }
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Report_BreaksDownNotCheckedByReason()
    {
        var noon = Day.AddHours(12);
        await SeedWithReasons(
            ("NotChecked", false, noon, NotCheckedReasons.Off),
            ("NotChecked", false, noon, NotCheckedReasons.DfNaarCsv), ("NotChecked", false, noon, NotCheckedReasons.DfNaarCsv),
            ("NotChecked", false, noon, NotCheckedReasons.UnknownLayout),
            ("NotChecked", false, noon, NotCheckedReasons.NothingVerifiable),
            ("NotChecked", false, noon, null),                       // stored before Stage 1
            ("Passed", false, noon, null));

        var s = await Service().GenerateReportDataAsync(Day, Day.AddDays(1));

        Assert.Equal(6, s.VerificationNotChecked);
        Assert.Equal(1, s.VerificationNotCheckedByReason[NotCheckedReasons.Off]);
        Assert.Equal(2, s.VerificationNotCheckedByReason[NotCheckedReasons.DfNaarCsv]);
        Assert.Equal(1, s.VerificationNotCheckedByReason[NotCheckedReasons.UnknownLayout]);
        Assert.Equal(1, s.VerificationNotCheckedByReason[NotCheckedReasons.NothingVerifiable]);
        Assert.Equal(1, s.VerificationNotCheckedByReason["unknown"]);
    }

    [Fact]
    public async Task PdfReport_ListsNotCheckedReasons()
    {
        await SeedWithReasons(("NotChecked", false, Day.AddHours(1), NotCheckedReasons.DfNaarCsv));

        var bytes = await Service().GeneratePdfReportAsync(Day, Day.AddDays(1));

        using var doc = new PdfDocument(new PdfReader(new MemoryStream(bytes)));
        var text = string.Join("\n", Enumerable.Range(1, doc.GetNumberOfPages())
            .Select(p => iText.Kernel.Pdf.Canvas.Parser.PdfTextExtractor.GetTextFromPage(doc.GetPage(p))));
        Assert.Contains("Not Checked: df_naar_csv CSV", text);
    }

    [Fact]
    public async Task PdfReport_LabelsShadowJobs()
    {
        await SeedWithReasons(("NotChecked", false, Day.AddHours(1), NotCheckedReasons.Shadow));

        var bytes = await Service().GeneratePdfReportAsync(Day, Day.AddDays(1));

        using var doc = new PdfDocument(new PdfReader(new MemoryStream(bytes)));
        var text = string.Join("\n", Enumerable.Range(1, doc.GetNumberOfPages())
            .Select(p => iText.Kernel.Pdf.Canvas.Parser.PdfTextExtractor.GetTextFromPage(doc.GetPage(p))));
        Assert.Contains("Not Checked: Shadow (checked in the background)", text);
    }

    [Fact]
    public void StoredReport_FromBeforeStage1_ReadsWithDefaults()
    {
        var old = new JobVerificationEntity
        {
            JobId = "j", Outcome = "Passed",
            ReportJson = "{\"outcome\":\"Passed\",\"headline\":\"Passed\",\"mode\":\"Quick\",\"csvRows\":2,\"pdfPages\":2,\"rowsChecked\":2," +
                         "\"lanes\":[{\"lane\":1,\"ok\":2,\"wrong\":0,\"notRead\":0,\"textWrong\":0,\"textNotRead\":0,\"containsColumn\":null,\"summary\":\"lane 1: 2/2 OK\"}],\"examples\":[]}"
        };

        var report = JobVerificationStore.ReadReport(old);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Null(report.NotCheckedReason);
        var lane = Assert.Single(report.Lanes);
        Assert.Equal(LaneVerifiedBy.Barcode, lane.VerifiedBy);
        Assert.Empty(lane.Symbologies);
    }

    [Fact]
    public void StoredReport_Stage1Fields_RoundTrip()
    {
        var report = new VerificationReport(VerificationOutcome.PassedWithWarnings, "h", VerificationMode.Rolls, 2, 2, 2,
            new[] { new LaneFinding(1, 0, 0, 0, 0, 0, null, "s") { Symbologies = new[] { "CODE_39" }, VerifiedBy = LaneVerifiedBy.Text, NotCheckedReason = null },
                    new LaneFinding(2, 0, 0, 0, 0, 0, null, "s") { VerifiedBy = LaneVerifiedBy.NotChecked, NotCheckedReason = NotCheckedReasons.NothingVerifiable } },
            Array.Empty<RowProblem>()) { NotCheckedReason = null };
        var e = new JobVerificationEntity { JobId = "j", ReportJson = JobVerificationStore.WriteReport(report) };

        var back = JobVerificationStore.ReadReport(e);

        Assert.Equal(report.Lanes, back.Lanes);
        Assert.Contains("\"verifiedBy\":\"Text\"", e.ReportJson);
    }

    [Fact]
    public async Task Report_CountsVerificationOutcomesInRange()
    {
        var noon = Day.AddHours(12);
        await Seed(
            ("Passed", false, noon), ("Passed", false, noon),
            ("PassedWithWarnings", false, noon),
            ("Blocked", false, noon), ("Blocked", true, noon),
            ("NotChecked", false, noon), ("NotChecked", false, noon), ("NotChecked", false, noon),
            ("Blocked", false, Day.AddDays(-1)));   // outside the range

        var s = await Service().GenerateReportDataAsync(Day, Day.AddDays(1));

        Assert.Equal(5, s.VerificationChecked);
        Assert.Equal(3, s.VerificationPassed);
        Assert.Equal(2, s.VerificationBlocked);
        Assert.Equal(1, s.VerificationOverridden);
        Assert.Equal(3, s.VerificationNotChecked);
    }

    [Fact]
    public async Task PdfReport_ContainsCsvVerificationSectionWithCounts()
    {
        await Seed(("Passed", false, Day.AddHours(1)), ("Blocked", true, Day.AddHours(2)));

        var bytes = await Service().GeneratePdfReportAsync(Day, Day.AddDays(1));

        using var doc = new PdfDocument(new PdfReader(new MemoryStream(bytes)));
        var text = string.Join("\n", Enumerable.Range(1, doc.GetNumberOfPages())
            .Select(p => iText.Kernel.Pdf.Canvas.Parser.PdfTextExtractor.GetTextFromPage(doc.GetPage(p))));
        Assert.Contains("CSV Verification", text);
        foreach (var label in new[] { "Checked", "Passed", "Blocked", "Overridden", "Not Checked" })
            Assert.Contains(label, text);
    }

    [Fact]
    public async Task Report_CountsShadowJobsInRange()
    {
        await Seed();
        var spoolDir = _dbFile + "-shadow";
        var clock = new ShadowClock(Day.AddHours(10));
        var spool = new ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowSpool(spoolDir, new ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowOptions(), clock);
        string Src() { var f = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pdf"); File.WriteAllText(f, "x"); return f; }
        void Finish(string id, Func<ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowManifest, ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowResult> result)
        {
            spool.Stage(id, Src(), id + ".pdf", null, VerificationPolicy.Shadow);
            var c = spool.TryClaimNext()!;
            spool.Publish(c, result(c.Manifest));
        }
        var blocked = new VerificationReport(VerificationOutcome.Blocked, "Blocked: x", VerificationMode.Rolls, 1, 1, 1,
            Array.Empty<LaneFinding>(), Array.Empty<RowProblem>());
        var passed = blocked with { Outcome = VerificationOutcome.Passed, Headline = "Passed" };
        Finish("a", m => ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowResult.Completed(m, blocked, clock.GetUtcNow()));
        Finish("b", m => ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowResult.Completed(m, passed, clock.GetUtcNow()));
        Finish("c", m => ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowResult.Skipped(m, "csv-not-found", "x", clock.GetUtcNow()));
        Finish("d", m => ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowResult.Failed(m, "cerm-unavailable", "x", clock.GetUtcNow()));
        spool.Stage("e", Src(), "e.pdf", null, VerificationPolicy.Shadow);           // still waiting

        var service = new ReportService(_sp.GetRequiredService<IServiceScopeFactory>(), null!, NullLogger<ReportService>.Instance, spool);
        var s = await service.GenerateReportDataAsync(Day, Day.AddDays(1));

        Assert.Equal(5, s.ShadowScheduled);
        Assert.Equal(2, s.ShadowCompleted);
        Assert.Equal(1, s.ShadowWouldBlock);
        Assert.Equal(1, s.ShadowFailed);
        Assert.Equal(1, s.ShadowQueued);
        Assert.Equal(1, s.ShadowSkippedByReason["csv-not-found"]);
    }

    [Fact]
    public async Task DailyReport_CountsCsvMismatchUnderOwnHeading()
    {
        await Seed();
        var spoolDir = _dbFile + "-shadow-mismatch";
        var clock = new ShadowClock(Day.AddHours(10));
        var spool = new ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowSpool(spoolDir, new ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowOptions(), clock);
        string Src() { var f = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pdf"); File.WriteAllText(f, "x"); return f; }
        void Finish(string id, VerificationReport r)
        {
            spool.Stage(id, Src(), id + ".pdf", null, VerificationPolicy.Shadow);
            var c = spool.TryClaimNext()!;
            spool.Publish(c, ConsoleApp1_vdp_sheetbuilder.Services.Shadow.ShadowResult.Completed(c.Manifest, r, clock.GetUtcNow()));
        }
        var blocked = new VerificationReport(VerificationOutcome.Blocked, "Blocked: x", VerificationMode.Rolls, 1, 1, 1,
            Array.Empty<LaneFinding>(), Array.Empty<RowProblem>());
        Finish("m1", blocked with { BlockReason = BlockReasons.CsvContentMismatch });
        Finish("m2", blocked with { BlockReason = BlockReasons.CsvContentMismatch });
        Finish("w1", blocked);

        var service = new ReportService(_sp.GetRequiredService<IServiceScopeFactory>(), null!, NullLogger<ReportService>.Instance, spool);
        var s = await service.GenerateReportDataAsync(Day, Day.AddDays(1));

        Assert.Equal(2, s.ShadowCsvMismatch);
        Assert.Equal(1, s.ShadowWouldBlock);

        var bytes = await service.GeneratePdfReportAsync(Day, Day.AddDays(1));
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(bytes)));
        var text = string.Join("\n", Enumerable.Range(1, doc.GetNumberOfPages())
            .Select(p => iText.Kernel.Pdf.Canvas.Parser.PdfTextExtractor.GetTextFromPage(doc.GetPage(p))));
        Assert.Contains("CSV does not match PDF", text);
    }

    [Fact]
    public async Task PdfReport_LabelsNewNotCheckedReasons()
    {
        await SeedWithReasons(("NotChecked", false, Day.AddHours(1), NotCheckedReasons.CsvUnconfirmed),
                              ("NotChecked", false, Day.AddHours(2), NotCheckedReasons.CombinedPdf));
        var bytes = await Service().GeneratePdfReportAsync(Day, Day.AddDays(1));
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(bytes)));
        var text = string.Join("\n", Enumerable.Range(1, doc.GetNumberOfPages())
            .Select(p => iText.Kernel.Pdf.Canvas.Parser.PdfTextExtractor.GetTextFromPage(doc.GetPage(p))));
        Assert.Contains("CSV not confirmed by its content", text);
        Assert.Contains("PDF holds several runs", text);
    }

    private sealed class ShadowClock : TimeProvider
    {
        private readonly DateTimeOffset _now;
        public ShadowClock(DateTime now) => _now = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc));
        public override DateTimeOffset GetUtcNow() => _now;
    }
}

