using ConsoleApp1_vdp_sheetbuilder.Services.Shadow;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ConsoleApp1_vdp_sheetbuilder.Controllers
{
    /// <summary>
    /// Read-only Shadow results for the Django "Sheetbuilder controle" tab. Answers only requests from this machine
    /// carrying the configured token (the API has no login and CORS is open, so this route opts out of CORS).
    /// </summary>
    [ApiController]
    [Route("api/shadow")]
    [DisableCors]
    public class ShadowController : ControllerBase
    {
        private readonly ShadowSpool _spool;
        private readonly ShadowOptions _options;

        public ShadowController(ShadowSpool spool, IOptions<ShadowOptions> options)
        {
            _spool = spool;
            _options = options.Value;
        }

        private bool Allowed() => ShadowAccess.IsAllowed(HttpContext.Connection.RemoteIpAddress,
            Request.Headers[ShadowAccess.TokenHeader].FirstOrDefault(), _options.ApiToken);

        /// <summary>Jobs newest first, optionally within [from, to) on creation time and with one status.</summary>
        [HttpGet("jobs")]
        public IActionResult Jobs([FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null,
            [FromQuery] string? status = null, [FromQuery] bool wouldBlock = false, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
        {
            if (!Allowed()) return StatusCode(StatusCodes.Status403Forbidden);
            pageSize = Math.Clamp(pageSize, 1, 200);
            page = Math.Max(1, page);
            var all = _spool.List()
                .Where(e => (from is null || e.CreatedAt >= from) && (to is null || e.CreatedAt < to))
                .Where(e => string.IsNullOrEmpty(status) || string.Equals(e.Status, status, StringComparison.OrdinalIgnoreCase))
                .Where(e => !wouldBlock || e.WouldBlock)
                .ToList();
            return Ok(new
            {
                total = all.Count,
                page,
                pageSize,
                jobs = all.Skip((page - 1) * pageSize).Take(pageSize)
            });
        }

        /// <summary>One job with its advisory report (lanes, examples) when completed.</summary>
        [HttpGet("jobs/{jobId}")]
        public IActionResult Job(string jobId)
        {
            if (!Allowed()) return StatusCode(StatusCodes.Status403Forbidden);
            var entry = _spool.Get(jobId);
            if (entry is null) return NotFound();
            return Ok(new
            {
                entry.JobId, entry.FileName, entry.Status, entry.Outcome, entry.WouldBlock, entry.Headline, entry.ReasonCode,
                entry.Message, entry.CsvPath, entry.CreatedAt, entry.FinishedAt, entry.Attempts,
                report = _spool.Report(jobId)
            });
        }
    }
}
