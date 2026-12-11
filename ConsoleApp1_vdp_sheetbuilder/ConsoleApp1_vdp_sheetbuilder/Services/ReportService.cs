using iText.Kernel.Pdf;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Layout;
using iText.Layout.Element;
using iText.Layout.Properties;
using iText.IO.Font.Constants;
using iText.Kernel.Geom;
using Microsoft.EntityFrameworkCore;
using ConsoleApp1_vdp_sheetbuilder.Data;
using ConsoleApp1_vdp_sheetbuilder.Data.Entities;
using ConsoleApp1_vdp_sheetbuilder.Models;

namespace ConsoleApp1_vdp_sheetbuilder.Services;

public interface IReportService
{
    Task<ReportSummary> GenerateReportDataAsync(DateTime startDate, DateTime endDate);
    Task<byte[]> GeneratePdfReportAsync(DateTime startDate, DateTime endDate);
    Task<string> GenerateDailyReportAsync(DateOnly date);
}

public class ReportService : IReportService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<ReportService> _logger;

    // Colors for the report
    private static readonly DeviceRgb HeaderBlue = new(41, 128, 185);
    private static readonly DeviceRgb LightGray = new(245, 245, 245);
    private static readonly DeviceRgb SuccessGreen = new(39, 174, 96);
    private static readonly DeviceRgb ErrorRed = new(192, 57, 43);

    private readonly Shadow.ShadowSpool? _shadow;

    public ReportService(
        IServiceScopeFactory scopeFactory,
        IWebHostEnvironment environment,
        ILogger<ReportService> logger,
        Shadow.ShadowSpool? shadow = null)
    {
        _shadow = shadow;
        _scopeFactory = scopeFactory;
        _environment = environment;
        _logger = logger;
    }

    public async Task<ReportSummary> GenerateReportDataAsync(DateTime startDate, DateTime endDate)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SheetBuilderDbContext>();

        var jobs = await db.JobHistory
            .Where(j => j.StartTime >= startDate && j.StartTime < endDate)
            .ToListAsync();

        var cleanups = await db.CleanupHistory
            .Where(c => c.CleanupTime >= startDate && c.CleanupTime < endDate)
            .ToListAsync();

        var verifications = await db.JobVerification
            .Where(v => v.CreatedAt >= startDate && v.CreatedAt < endDate)
            .Select(v => new { v.Outcome, Overridden = v.OverrideAt != null, v.ReportJson })
            .ToListAsync();
        var notCheckedByReason = verifications.Where(v => v.Outcome == "NotChecked")
            .GroupBy(v => NotCheckedReasonOf(v.ReportJson))
            .ToDictionary(g => g.Key, g => g.Count());

        var summary = new ReportSummary
        {
            VerificationPassed = verifications.Count(v => v.Outcome is "Passed" or "PassedWithWarnings"),
            VerificationBlocked = verifications.Count(v => v.Outcome == "Blocked"),
            VerificationOverridden = verifications.Count(v => v.Outcome == "Blocked" && v.Overridden),
            VerificationNotChecked = verifications.Count(v => v.Outcome == "NotChecked"),
            VerificationNotCheckedByReason = notCheckedByReason,
            VerificationChecked = verifications.Count(v => v.Outcome is "Passed" or "PassedWithWarnings" or "Blocked"),
            StartDate = startDate,
            EndDate = endDate,
            TotalJobs = jobs.Count,
            SuccessfulJobs = jobs.Count(j => j.Status == "Completed"),
            FailedJobs = jobs.Count(j => j.Status == "Failed"),
            TotalInputPages = jobs.Sum(j => (long)j.InputPages),
            TotalOutputSheets = jobs.Sum(j => (long)j.OutputSheets),
            TotalInputBytes = jobs.Sum(j => j.InputFileSizeBytes),
            TotalOutputBytes = jobs.Sum(j => j.OutputFileSizeBytes),
            AverageProcessingTimeSeconds = jobs.Count > 0 ? jobs.Average(j => j.ProcessingTimeSeconds) : 0,
            AveragePagesPerSecond = jobs.Count > 0 ? jobs.Average(j => j.PagesPerSecond) : 0,
            PeakPagesPerSecond = jobs.Count > 0 ? jobs.Max(j => j.PagesPerSecond) : 0,
            PeakMemoryUsageMB = jobs.Count > 0 ? jobs.Max(j => j.PeakMemoryUsageMB) : 0,
            AverageCacheHitRatio = jobs.Count > 0 ? jobs.Average(j => j.CacheHitRatio) : 0,
            TotalFilesDeleted = cleanups.Sum(c => c.FilesDeleted),
            TotalBytesFreed = cleanups.Sum(c => c.BytesFreed)
        };

        // Daily breakdown
        var dailyGroups = jobs
            .GroupBy(j => DateOnly.FromDateTime(j.StartTime))
            .OrderBy(g => g.Key);

        foreach (var group in dailyGroups)
        {
            summary.DailyBreakdown.Add(new DailyReportItem
            {
                Date = group.Key,
                JobCount = group.Count(),
                SuccessCount = group.Count(j => j.Status == "Completed"),
                FailCount = group.Count(j => j.Status == "Failed"),
                PagesProcessed = group.Sum(j => (long)j.InputPages),
                AveragePagesPerSecond = group.Count() > 0 ? group.Average(j => j.PagesPerSecond) : 0
            });
        }

        // Error summary
        var errorGroups = jobs
            .Where(j => !string.IsNullOrEmpty(j.ErrorMessage))
            .GroupBy(j => ExtractErrorType(j.ErrorMessage!))
            .OrderByDescending(g => g.Count())
            .Take(5);

        foreach (var group in errorGroups)
        {
            summary.TopErrors.Add(new ErrorSummaryItem
            {
                ErrorType = group.Key,
                Count = group.Count(),
                SampleMessage = group.First().ErrorMessage ?? ""
            });
        }

        AddShadowStats(summary, startDate, endDate);
        return summary;
    }

    public async Task<byte[]> GeneratePdfReportAsync(DateTime startDate, DateTime endDate)
    {
        var summary = await GenerateReportDataAsync(startDate, endDate);

        using var memoryStream = new MemoryStream();
        var writerProperties = new WriterProperties()
            .SetCompressionLevel(CompressionConstants.BEST_COMPRESSION);

        using (var writer = new PdfWriter(memoryStream, writerProperties))
        using (var pdfDoc = new PdfDocument(writer))
        using (var document = new Document(pdfDoc, PageSize.A4))
        {
            var boldFont = PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD);
            var regularFont = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);

            // Title
            document.Add(new Paragraph("SheetBuilder Processing Report")
                .SetFont(boldFont)
                .SetFontSize(24)
                .SetFontColor(HeaderBlue)
                .SetTextAlignment(TextAlignment.CENTER)
                .SetMarginBottom(10));

            // Date Range
            document.Add(new Paragraph($"Report Period: {summary.StartDate:yyyy-MM-dd} to {summary.EndDate:yyyy-MM-dd}")
                .SetFont(regularFont)
                .SetFontSize(12)
                .SetTextAlignment(TextAlignment.CENTER)
                .SetMarginBottom(5));

            document.Add(new Paragraph($"Generated: {summary.GeneratedAt:yyyy-MM-dd HH:mm:ss} UTC")
                .SetFont(regularFont)
                .SetFontSize(10)
                .SetFontColor(ColorConstants.GRAY)
                .SetTextAlignment(TextAlignment.CENTER)
                .SetMarginBottom(20));

            // Executive Summary Section
            AddSectionHeader(document, "Executive Summary", boldFont);
            AddSummaryTable(document, summary, regularFont, boldFont);

            // Job Statistics Section
            AddSectionHeader(document, "Job Statistics", boldFont);
            AddJobStatsTable(document, summary, regularFont);

            // CSV Verification Section
            AddSectionHeader(document, "CSV Verification", boldFont);
            AddVerificationTable(document, summary, regularFont);

            if (summary.ShadowScheduled > 0 || summary.ShadowQueued > 0)
            {
                AddSectionHeader(document, "Shadow Verification (advisory)", boldFont);
                var shadowTable = new Table(UnitValue.CreatePercentArray(new float[] { 2, 1 })).UseAllAvailableWidth().SetMarginBottom(15);
                AddTableRow(shadowTable, "Scheduled", summary.ShadowScheduled.ToString("N0"), regularFont);
                AddTableRow(shadowTable, "Completed", summary.ShadowCompleted.ToString("N0"), regularFont);
                AddTableRow(shadowTable, "Would block", summary.ShadowWouldBlock.ToString("N0"), regularFont);
                AddTableRow(shadowTable, "CSV does not match PDF", summary.ShadowCsvMismatch.ToString("N0"), regularFont);
                AddTableRow(shadowTable, "Failed", summary.ShadowFailed.ToString("N0"), regularFont);
                foreach (var (reason, count) in summary.ShadowSkippedByReason.OrderByDescending(p => p.Value))
                    AddTableRow(shadowTable, "Skipped: " + reason, count.ToString("N0"), regularFont);
                AddTableRow(shadowTable, "Waiting now", $"{summary.ShadowQueued} (oldest {summary.ShadowOldestQueuedMinutes:F0} min)", regularFont);
                document.Add(shadowTable);
            }

            // Performance Metrics Section
            AddSectionHeader(document, "Performance Metrics", boldFont);
            AddPerformanceTable(document, summary, regularFont);

            // Storage Metrics Section
            AddSectionHeader(document, "Storage & Cleanup", boldFont);
            AddStorageTable(document, summary, regularFont);

            // Daily Breakdown Section (if multiple days)
            if (summary.DailyBreakdown.Count > 1)
            {
                pdfDoc.AddNewPage();
                AddSectionHeader(document, "Daily Breakdown", boldFont);
                AddDailyBreakdownTable(document, summary.DailyBreakdown, regularFont, boldFont);
            }

            // Error Summary Section (if errors exist)
            if (summary.TopErrors.Count > 0)
            {
                AddSectionHeader(document, "Error Summary", boldFont);
                AddErrorTable(document, summary.TopErrors, regularFont, boldFont);
            }

            // Footer
            document.Add(new Paragraph("\n---\nGenerated by SheetBuilder 2 Reporting Service")
                .SetFont(regularFont)
                .SetFontSize(8)
                .SetFontColor(ColorConstants.GRAY)
                .SetTextAlignment(TextAlignment.CENTER));
        }

        return memoryStream.ToArray();
    }

    public async Task<string> GenerateDailyReportAsync(DateOnly date)
    {
        var startDate = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var endDate = date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        var pdfBytes = await GeneratePdfReportAsync(startDate, endDate);

        var reportsDir = System.IO.Path.Combine(_environment.WebRootPath, "Reports");
        Directory.CreateDirectory(reportsDir);

        var fileName = $"SheetBuilder_Report_{date:yyyy-MM-dd}.pdf";
        var filePath = System.IO.Path.Combine(reportsDir, fileName);

        await File.WriteAllBytesAsync(filePath, pdfBytes);
        _logger.LogInformation("Daily report generated: {FilePath}", filePath);

        return filePath;
    }

    private static void AddSectionHeader(Document document, string title, PdfFont boldFont)
    {
        document.Add(new Paragraph(title)
            .SetFont(boldFont)
            .SetFontSize(16)
            .SetFontColor(HeaderBlue)
            .SetMarginTop(15)
            .SetMarginBottom(10));
    }

    private static void AddSummaryTable(Document document, ReportSummary summary, PdfFont regularFont, PdfFont boldFont)
    {
        var table = new Table(UnitValue.CreatePercentArray(new float[] { 1, 1, 1, 1 }))
            .UseAllAvailableWidth()
            .SetMarginBottom(15);

        // Row 1: Job counts
        AddMetricCell(table, "Total Jobs", summary.TotalJobs.ToString("N0"), regularFont, boldFont, null);
        AddMetricCell(table, "Successful", summary.SuccessfulJobs.ToString("N0"), regularFont, boldFont, SuccessGreen);
        AddMetricCell(table, "Failed", summary.FailedJobs.ToString("N0"), regularFont, boldFont, summary.FailedJobs > 0 ? ErrorRed : null);
        AddMetricCell(table, "Success Rate", $"{summary.SuccessRate:F1}%", regularFont, boldFont, summary.SuccessRate >= 95 ? SuccessGreen : null);

        document.Add(table);
    }

    private static void AddJobStatsTable(Document document, ReportSummary summary, PdfFont regularFont)
    {
        var table = new Table(UnitValue.CreatePercentArray(new float[] { 2, 1 }))
            .UseAllAvailableWidth()
            .SetMarginBottom(15);

        AddTableRow(table, "Total Input Pages", summary.TotalInputPages.ToString("N0"), regularFont);
        AddTableRow(table, "Total Output Sheets", summary.TotalOutputSheets.ToString("N0"), regularFont);
        AddTableRow(table, "Average Processing Time", $"{summary.AverageProcessingTimeSeconds:F2} seconds", regularFont);
        AddTableRow(table, "Average Pages/Second", $"{summary.AveragePagesPerSecond:F1}", regularFont);
        AddTableRow(table, "Peak Pages/Second", $"{summary.PeakPagesPerSecond:F1}", regularFont);

        document.Add(table);
    }

    private static void AddVerificationTable(Document document, ReportSummary summary, PdfFont regularFont)
    {
        var table = new Table(UnitValue.CreatePercentArray(new float[] { 2, 1 }))
            .UseAllAvailableWidth()
            .SetMarginBottom(15);

        AddTableRow(table, "Checked", summary.VerificationChecked.ToString("N0"), regularFont);
        AddTableRow(table, "Passed", summary.VerificationPassed.ToString("N0"), regularFont);
        AddTableRow(table, "Blocked", summary.VerificationBlocked.ToString("N0"), regularFont);
        AddTableRow(table, "Overridden", summary.VerificationOverridden.ToString("N0"), regularFont);
        AddTableRow(table, "Not Checked", summary.VerificationNotChecked.ToString("N0"), regularFont);
        foreach (var (code, count) in summary.VerificationNotCheckedByReason.OrderByDescending(p => p.Value).ThenBy(p => p.Key))
            AddTableRow(table, "Not Checked: " + NotCheckedReasonLabel(code), count.ToString("N0"), regularFont);

        document.Add(table);
    }

    private void AddShadowStats(ReportSummary summary, DateTime startDate, DateTime endDate)
    {
        if (_shadow is null) return;
        try
        {
            var all = _shadow.List();
            var start = new DateTimeOffset(DateTime.SpecifyKind(startDate, DateTimeKind.Utc));
            var end = new DateTimeOffset(DateTime.SpecifyKind(endDate, DateTimeKind.Utc));
            var inRange = all.Where(e => e.CreatedAt >= start && e.CreatedAt < end).ToList();
            summary.ShadowScheduled = inRange.Count;
            summary.ShadowCompleted = inRange.Count(e => e.Status == "Completed");
            bool IsCsvMismatch(Shadow.ShadowEntry e) =>
                e.Status == "Completed" && e.ReasonCode == Verification.BlockReasons.CsvContentMismatch;
            summary.ShadowCsvMismatch = inRange.Count(IsCsvMismatch);
            summary.ShadowWouldBlock = inRange.Count(e => e.WouldBlock && !IsCsvMismatch(e));
            summary.ShadowFailed = inRange.Count(e => e.Status == "Failed");
            summary.ShadowSkippedByReason = inRange.Where(e => e.Status == "Skipped")
                .GroupBy(e => e.ReasonCode ?? "unknown").ToDictionary(g => g.Key, g => g.Count());
            var waiting = all.Where(e => e.Status is "Queued" or "Running").ToList();
            summary.ShadowQueued = waiting.Count;
            summary.ShadowOldestQueuedMinutes = waiting.Count == 0 ? 0
                : Math.Round((DateTimeOffset.UtcNow - waiting.Min(e => e.CreatedAt)).TotalMinutes, 1);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Shadow statistics unavailable for the report");
        }
    }

    // The stored report's notCheckedReason; "unknown" for reports stored before Stage 1 or unreadable JSON.
    private static string NotCheckedReasonOf(string? reportJson)
    {
        if (string.IsNullOrWhiteSpace(reportJson)) return "unknown";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(reportJson);
            return doc.RootElement.TryGetProperty("notCheckedReason", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.String
                ? r.GetString()! : "unknown";
        }
        catch (System.Text.Json.JsonException)
        {
            return "unknown";
        }
    }

    private static string NotCheckedReasonLabel(string code) => code switch
    {
        Verification.NotCheckedReasons.Off => "verification off",
        Verification.NotCheckedReasons.NoCsv => "no CSV chosen",
        Verification.NotCheckedReasons.UnknownLayout => "CSV layout not recognised",
        Verification.NotCheckedReasons.DfNaarCsv => "df_naar_csv CSV",
        Verification.DfNaarCsvVerifier.LegacyReason => "df_naar_csv without closing-label pairs",
        Verification.DfNaarCsvVerifier.IncompleteReason => "df_naar_csv without enough verifiable evidence",
        Verification.NotCheckedReasons.NothingVerifiable => "nothing verifiable",
        Verification.NotCheckedReasons.Shadow => "Shadow (checked in the background)",
        Verification.NotCheckedReasons.CsvUnconfirmed => "CSV not confirmed by its content",
        Verification.NotCheckedReasons.CombinedPdf => "PDF holds several runs",
        _ => "other / before Stage 1"
    };

    private static void AddPerformanceTable(Document document, ReportSummary summary, PdfFont regularFont)
    {
        var table = new Table(UnitValue.CreatePercentArray(new float[] { 2, 1 }))
            .UseAllAvailableWidth()
            .SetMarginBottom(15);

        AddTableRow(table, "Peak Memory Usage", $"{summary.PeakMemoryUsageMB} MB", regularFont);
        AddTableRow(table, "Average Cache Hit Ratio", $"{summary.AverageCacheHitRatio:F1}%", regularFont);

        document.Add(table);
    }

    private static void AddStorageTable(Document document, ReportSummary summary, PdfFont regularFont)
    {
        var table = new Table(UnitValue.CreatePercentArray(new float[] { 2, 1 }))
            .UseAllAvailableWidth()
            .SetMarginBottom(15);

        AddTableRow(table, "Total Input Size", FormatBytes(summary.TotalInputBytes), regularFont);
        AddTableRow(table, "Total Output Size", FormatBytes(summary.TotalOutputBytes), regularFont);
        AddTableRow(table, "Storage Efficiency", $"{summary.StorageEfficiencyRatio:F2}x", regularFont);
        AddTableRow(table, "Files Cleaned Up", summary.TotalFilesDeleted.ToString("N0"), regularFont);
        AddTableRow(table, "Space Freed", FormatBytes(summary.TotalBytesFreed), regularFont);

        document.Add(table);
    }

    private static void AddDailyBreakdownTable(Document document, List<DailyReportItem> dailyData, PdfFont regularFont, PdfFont boldFont)
    {
        var table = new Table(UnitValue.CreatePercentArray(new float[] { 1.5f, 1, 1, 1, 1.5f, 1.5f }))
            .UseAllAvailableWidth()
            .SetMarginBottom(15);

        // Header row
        table.AddHeaderCell(CreateHeaderCell("Date", boldFont));
        table.AddHeaderCell(CreateHeaderCell("Jobs", boldFont));
        table.AddHeaderCell(CreateHeaderCell("Success", boldFont));
        table.AddHeaderCell(CreateHeaderCell("Failed", boldFont));
        table.AddHeaderCell(CreateHeaderCell("Pages", boldFont));
        table.AddHeaderCell(CreateHeaderCell("Avg Speed", boldFont));

        foreach (var day in dailyData)
        {
            table.AddCell(CreateCell(day.Date.ToString("yyyy-MM-dd"), regularFont, null));
            table.AddCell(CreateCell(day.JobCount.ToString(), regularFont, null));
            table.AddCell(CreateCell(day.SuccessCount.ToString(), regularFont, null));
            table.AddCell(CreateCell(day.FailCount.ToString(), regularFont, day.FailCount > 0 ? ErrorRed : null));
            table.AddCell(CreateCell(day.PagesProcessed.ToString("N0"), regularFont, null));
            table.AddCell(CreateCell($"{day.AveragePagesPerSecond:F1} p/s", regularFont, null));
        }

        document.Add(table);
    }

    private static void AddErrorTable(Document document, List<ErrorSummaryItem> errors, PdfFont regularFont, PdfFont boldFont)
    {
        var table = new Table(UnitValue.CreatePercentArray(new float[] { 2, 1, 4 }))
            .UseAllAvailableWidth()
            .SetMarginBottom(15);

        table.AddHeaderCell(CreateHeaderCell("Error Type", boldFont));
        table.AddHeaderCell(CreateHeaderCell("Count", boldFont));
        table.AddHeaderCell(CreateHeaderCell("Sample Message", boldFont));

        foreach (var error in errors)
        {
            table.AddCell(CreateCell(error.ErrorType, regularFont, ErrorRed));
            table.AddCell(CreateCell(error.Count.ToString(), regularFont, null));
            table.AddCell(CreateCell(TruncateString(error.SampleMessage, 100), regularFont, null));
        }

        document.Add(table);
    }

    private static void AddMetricCell(Table table, string label, string value, PdfFont regularFont, PdfFont boldFont, DeviceRgb? valueColor)
    {
        var cell = new Cell()
            .SetBackgroundColor(LightGray)
            .SetPadding(10)
            .SetTextAlignment(TextAlignment.CENTER);

        var valueParagraph = new Paragraph(value)
            .SetFont(boldFont)
            .SetFontSize(18);

        if (valueColor != null)
            valueParagraph.SetFontColor(valueColor);

        cell.Add(valueParagraph);

        cell.Add(new Paragraph(label)
            .SetFont(regularFont)
            .SetFontSize(10)
            .SetFontColor(ColorConstants.GRAY));

        table.AddCell(cell);
    }

    private static void AddTableRow(Table table, string label, string value, PdfFont font)
    {
        table.AddCell(new Cell().Add(new Paragraph(label).SetFont(font)).SetBackgroundColor(LightGray));
        table.AddCell(new Cell().Add(new Paragraph(value).SetFont(font)));
    }

    private static Cell CreateHeaderCell(string text, PdfFont boldFont)
    {
        return new Cell()
            .Add(new Paragraph(text).SetFont(boldFont).SetFontColor(ColorConstants.WHITE))
            .SetBackgroundColor(HeaderBlue)
            .SetTextAlignment(TextAlignment.CENTER)
            .SetPadding(5);
    }

    private static Cell CreateCell(string text, PdfFont font, DeviceRgb? textColor)
    {
        var paragraph = new Paragraph(text).SetFont(font);
        if (textColor != null)
            paragraph.SetFontColor(textColor);

        return new Cell()
            .Add(paragraph)
            .SetTextAlignment(TextAlignment.CENTER)
            .SetPadding(5);
    }

    private static string ExtractErrorType(string errorMessage)
    {
        if (errorMessage.Contains("OutOfMemory")) return "Memory Error";
        if (errorMessage.Contains("IOException")) return "I/O Error";
        if (errorMessage.Contains("timeout", StringComparison.OrdinalIgnoreCase)) return "Timeout";
        if (errorMessage.Contains("corrupt", StringComparison.OrdinalIgnoreCase)) return "Corrupt PDF";
        if (errorMessage.Contains("password", StringComparison.OrdinalIgnoreCase)) return "Password Protected";
        return "Other";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F2} KB";
        return $"{bytes} bytes";
    }

    private static string TruncateString(string str, int maxLength)
    {
        return str.Length <= maxLength ? str : str[..(maxLength - 3)] + "...";
    }
}
