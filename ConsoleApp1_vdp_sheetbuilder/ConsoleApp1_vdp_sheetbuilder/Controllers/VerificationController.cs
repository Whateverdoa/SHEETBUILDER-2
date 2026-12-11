using ConsoleApp1_vdp_sheetbuilder.Models;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ConsoleApp1_vdp_sheetbuilder.Controllers
{
    /// <summary>
    /// CSV lookup before upload (automatic locate, confined Cerm browser), the operator override that unlocks the
    /// download of a blocked job, and the confirmation of fixed barcodes. Every Cerm access here is time-bounded.
    /// </summary>
    [ApiController]
    [Route("api/verification")]
    public class VerificationController : ControllerBase
    {
        public const string ShortReasonMessage = "Reason must be at least 10 characters";
        public const string ShortNameMessage = "Name must be at least 2 characters";

        private readonly IJobVerificationStore _store;
        private readonly CermJobIndex _index;
        private readonly CermFs _fs;
        private readonly VerificationOptions _options;
        private readonly ILogger<VerificationController> _logger;

        public VerificationController(IJobVerificationStore store, CermJobIndex index, CermFs fs,
            IOptions<VerificationOptions> options, ILogger<VerificationController> logger)
        {
            _store = store;
            _index = index;
            _fs = fs;
            _options = options.Value;
            _logger = logger;
        }

        public sealed class OverrideRequest
        {
            public string? Reason { get; set; }
        }

        /// <summary>Body of confirm-fixed. There is deliberately no scope: it is derived from the job's own record.</summary>
        public sealed class ConfirmFixedRequest
        {
            public string? Name { get; set; }
            public string? Reason { get; set; }
        }

        /// <summary>Finds the CSV for an uploaded file name (cached job index; never hangs on the share).</summary>
        [HttpGet("locate")]
        public async Task<ActionResult<CsvLookupResult>> Locate([FromQuery] string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return BadRequest(new { message = "fileName is required" });
            }

            var ct = HttpContext.RequestAborted;
            // Locate blocks on its own timed waits; keep it off the request thread.
            return Ok(await Task.Run(() => CsvLocator.Locate(fileName, _options, _index, ct)));
        }

        /// <summary>Lists folders and CSV files under CermRoot. 403 outside the root, 404 missing, 504 when the share is slow.</summary>
        [HttpGet("browse")]
        public async Task<ActionResult<IReadOnlyList<CermEntry>>> Browse([FromQuery] string? path)
        {
            var listing = Task.Run(() => CermBrowser.List(_options.CermRoot, path ?? string.Empty, _fs));
            try
            {
                return Ok(await listing.WaitAsync(TimeSpan.FromSeconds(Math.Max(1, _options.LookupTimeoutSeconds)),
                    HttpContext.RequestAborted));
            }
            catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
            {
                // Client went away: nobody to answer. Observe the still-running listing's outcome.
                ObserveInBackground(listing);
                return new EmptyResult();
            }
            catch (TimeoutException)
            {
                // The listing keeps running in the background; observe its outcome so it never goes unobserved.
                ObserveInBackground(listing);
                return StatusCode(StatusCodes.Status504GatewayTimeout,
                    new { message = "The Cerm folder did not answer in time; try again." });
            }
            catch (UnauthorizedAccessException)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Path is outside the Cerm folder." });
            }
            catch (ArgumentException)
            {
                return BadRequest(new { message = "Path contains invalid characters." });
            }
            catch (DirectoryNotFoundException)
            {
                return NotFound(new { message = "Folder not found." });
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Cerm browse failed for {Path}", path);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "The Cerm folder is not available." });
            }
        }

        private static void ObserveInBackground(Task listing) =>
            _ = listing.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        /// <summary>
        /// Unlocks the download of a blocked job. The reason (trimmed, at least 10 characters) and time are stored;
        /// a job can be overridden once. Answers with the job's download URL.
        /// </summary>
        [HttpPost("{jobId}/override")]
        public async Task<ActionResult> Override(string jobId, [FromBody] OverrideRequest? request)
        {
            var reason = (request?.Reason ?? string.Empty).Trim();
            if (reason.Length < JobVerificationStore.MinOverrideReasonLength)
            {
                return BadRequest(new { message = ShortReasonMessage });
            }

            try
            {
                var record = await _store.GetByJobAsync(jobId);
                if (record == null)
                {
                    return NotFound(new { message = "No verification result for this job." });
                }
                if (record.Outcome != nameof(VerificationOutcome.Blocked))
                {
                    return Conflict(new { message = "This job is not blocked." });
                }
                if (record.OverrideAt != null || !await _store.OverrideAsync(jobId, reason))
                {
                    return Conflict(new { message = "This job has already been overridden." });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Override for job {JobId} could not be stored", jobId);
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new { message = "Verification records cannot be updated right now; try again later." });
            }

            _logger.LogWarning("⚠️ Verification override for job {JobId}: {Reason}", jobId, reason);
            return Ok(new
            {
                success = true,
                downloadLocked = false,
                downloadUrl = PdfProcessingResponse.JobDownloadUrl(jobId)
            });
        }

        /// <summary>
        /// Confirms a blocked job's unconfirmed fixed barcodes as fixed artwork for the job's customer/format (so later
        /// jobs there pass without asking). Name (trimmed, at least 2 characters) and reason (at least 10) are stored.
        /// Releases the download when the fixed barcodes were the only blocking reason; otherwise the job stays locked
        /// and still needs an override. The scope always comes from the job's stored record, never from the request:
        /// one customer's confirmation must not release another customer's jobs.
        /// </summary>
        [HttpPost("{jobId}/confirm-fixed")]
        public async Task<ActionResult> ConfirmFixed(string jobId, [FromBody] ConfirmFixedRequest? request)
        {
            var name = (request?.Name ?? string.Empty).Trim();
            var reason = (request?.Reason ?? string.Empty).Trim();
            if (name.Length < JobVerificationStore.MinConfirmNameLength)
            {
                return BadRequest(new { message = ShortNameMessage });
            }
            if (reason.Length < JobVerificationStore.MinOverrideReasonLength)
            {
                return BadRequest(new { message = ShortReasonMessage });
            }

            ConfirmFixedResult result;
            string scope;
            try
            {
                var record = await _store.GetByJobAsync(jobId);
                if (record == null)
                {
                    return NotFound(new { message = "No verification result for this job." });
                }
                scope = CermScope.For(_options.CermRoot, record.CsvPath, jobId);
                result = await _store.ConfirmFixedBarcodesAsync(jobId, scope, name, reason);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fixed-barcode confirmation for job {JobId} could not be stored", jobId);
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new { message = "Verification records cannot be updated right now; try again later." });
            }

            // A 409 carries a code the client acts on (not-blocked, already-overridden, nothing-to-confirm): the job
            // changed under the operator, so the client refreshes the job's status rather than parse the message.
            switch (result.Status)
            {
                case ConfirmFixedStatus.NotFound:
                    return NotFound(new { message = "No verification result for this job." });
                case ConfirmFixedStatus.NotBlocked:
                    return Conflict(new { message = "This job is not blocked.", code = "not-blocked" });
                case ConfirmFixedStatus.AlreadyOverridden:
                    return Conflict(new { message = "This job has already been overridden.", code = "already-overridden" });
                case ConfirmFixedStatus.NothingToConfirm:
                    return Conflict(new { message = "This job has no unconfirmed fixed barcode.", code = "nothing-to-confirm" });
                case ConfirmFixedStatus.Invalid:
                    // Name and reason were checked above and the scope is never blank; kept for completeness.
                    return BadRequest(new { message = "The confirmation is not valid." });
            }

            var released = result.Status == ConfirmFixedStatus.Released;
            _logger.LogWarning("⚠️ Fixed barcodes of job {JobId} confirmed for {Scope} by {Name} ({Released}): {Reason}",
                jobId, scope, name, released ? "released" : "still blocked", reason);
            return Ok(new
            {
                success = true,
                released,
                downloadLocked = !released,
                downloadUrl = released ? PdfProcessingResponse.JobDownloadUrl(jobId) : null,
                verification = result.Report
            });
        }
    }
}
