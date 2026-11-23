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

    private async Task Seed(params (string Outcome, bool Overridden, DateTime At)[] rows)
    {
        await DatabaseInitializer.InitializeAsync(_sp);
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();
        var i = 0;
        foreach (var (outcome, overridden, at) in rows)
        {
            db.JobVerification.Add(new JobVerificationEntity
            {
                JobId = "job" + i++, OutputFileName = "o.pdf", Outcome = outcome, CreatedAt = at,
                OverrideReason = overridden ? "reason" : null, OverrideAt = overridden ? at : null
            });
        }
        await db.SaveChangesAsync();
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
