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
}
