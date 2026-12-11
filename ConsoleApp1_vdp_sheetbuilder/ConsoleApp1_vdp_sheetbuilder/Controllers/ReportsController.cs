using Microsoft.AspNetCore.Mvc;
using ConsoleApp1_vdp_sheetbuilder.Models;
using ConsoleApp1_vdp_sheetbuilder.Services;

namespace ConsoleApp1_vdp_sheetbuilder.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ReportsController : ControllerBase
{
    private readonly IReportService _reportService;
    private readonly IJobHistoryService _jobHistoryService;
    private readonly ILogger<ReportsController> _logger;

    public ReportsController(
        IReportService reportService,
        IJobHistoryService jobHistoryService,
        ILogger<ReportsController> logger)
    {
        _reportService = reportService;
        _jobHistoryService = jobHistoryService;
        _logger = logger;
    }

    /// <summary>
    /// Generate a report for the specified date range
    /// </summary>
    /// <param name="startDate">Start date (yyyy-MM-dd)</param>
    /// <param name="endDate">End date (yyyy-MM-dd)</param>
    /// <param name="format">Output format: pdf or json</param>
    [HttpGet("generate")]
    public async Task<IActionResult> GenerateReport(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] string format = "pdf")
    {
        try
        {
            if (endDate <= startDate)
            {
                return BadRequest(new { success = false, message = "End date must be after start date" });
            }

            var maxRange = TimeSpan.FromDays(365);
            if (endDate - startDate > maxRange)
            {
                return BadRequest(new { success = false, message = "Report range cannot exceed 365 days" });
            }

            _logger.LogInformation("Generating {Format} report for {StartDate} to {EndDate}",
                format, startDate, endDate);

            if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                var summary = await _reportService.GenerateReportDataAsync(startDate, endDate);
                return Ok(summary);
            }
            else // PDF
            {
                var pdfBytes = await _reportService.GeneratePdfReportAsync(startDate, endDate);
                var fileName = $"SheetBuilder_Report_{startDate:yyyy-MM-dd}_to_{endDate:yyyy-MM-dd}.pdf";
                return File(pdfBytes, "application/pdf", fileName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating report");
            return StatusCode(500, new { success = false, message = "Failed to generate report" });
        }
    }

    /// <summary>
    /// Get report summary for a specific date
    /// </summary>
    [HttpGet("daily/{date}")]
    public async Task<ActionResult<ReportSummary>> GetDailyReport(DateOnly date)
    {
        try
        {
            var startDate = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            var endDate = date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

            var summary = await _reportService.GenerateReportDataAsync(startDate, endDate);
            return Ok(summary);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting daily report for {Date}", date);
            return StatusCode(500, new { success = false, message = "Failed to get daily report" });
        }
    }

    /// <summary>
    /// Get job history for date range
    /// </summary>
    [HttpGet("jobs")]
    public async Task<ActionResult> GetJobHistory(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50)
    {
        try
        {
            if (pageSize > 500) pageSize = 500;
            if (page < 1) page = 1;

            var jobs = await _jobHistoryService.GetJobsInRangeAsync(startDate, endDate);
            var totalCount = jobs.Count;
            var pagedJobs = jobs
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            return Ok(new
            {
                success = true,
                totalCount,
                page,
                pageSize,
                totalPages = (int)Math.Ceiling(totalCount / (double)pageSize),
                jobs = pagedJobs
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting job history");
            return StatusCode(500, new { success = false, message = "Failed to get job history" });
        }
    }

    /// <summary>
    /// Manually trigger daily stats calculation for a date
    /// </summary>
    [HttpPost("calculate-stats/{date}")]
    public async Task<ActionResult> CalculateDailyStats(DateOnly date)
    {
        try
        {
            var stats = await _jobHistoryService.CalculateDailyStatsAsync(date);
            return Ok(new { success = true, stats });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calculating stats for {Date}", date);
            return StatusCode(500, new { success = false, message = "Failed to calculate stats" });
        }
    }
}
