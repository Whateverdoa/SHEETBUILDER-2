using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using ConsoleApp1_vdp_sheetbuilder.Models;

namespace ConsoleApp1_vdp_sheetbuilder.Services
{
    public interface IProgressService
    {
        string CreateJob();
        void UpdateProgress(string jobId, ProcessingProgress progress);
        void UpdateStage(string jobId, ProcessingStage stage, string operation = "");
        void CompleteJob(string jobId, PdfProcessingResponse result);
        /// <summary>Ends a job whose sheets were produced but whose CSV check blocked it (stage VerificationFailed).</summary>
        void BlockJob(string jobId, PdfProcessingResponse result);
        void FailJob(string jobId, string errorMessage);
        JobStatus? GetJobStatus(string jobId);
        IAsyncEnumerable<ProcessingProgress> SubscribeToProgress(string jobId, CancellationToken cancellationToken);
        void CleanupOldJobs();
    }

    public class ProgressService : IProgressService
    {
        private readonly ConcurrentDictionary<string, JobStatus> _jobs = new();
        private readonly ConcurrentDictionary<string, List<TaskCompletionSource<ProcessingProgress>>> _subscribers = new();
        private readonly ILogger<ProgressService> _logger;
        private readonly IJobHistoryService? _jobHistoryService;
        private readonly Timer _cleanupTimer;

        public ProgressService(ILogger<ProgressService> logger, IJobHistoryService? jobHistoryService = null)
        {
            _logger = logger;
            _jobHistoryService = jobHistoryService;
            // Clean up old jobs every 5 minutes
            _cleanupTimer = new Timer(CleanupCallback, null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
        }

        public string CreateJob()
        {
            var jobId = Guid.NewGuid().ToString("N")[..12]; // Short job ID
            var job = new JobStatus
            {
                JobId = jobId,
                Stage = ProcessingStage.Initializing,
                StartTime = DateTime.UtcNow
            };

            _jobs[jobId] = job;
            _subscribers[jobId] = new List<TaskCompletionSource<ProcessingProgress>>();

            _logger.LogInformation("📋 Created processing job: {JobId}", jobId);
            return jobId;
        }

        public void UpdateProgress(string jobId, ProcessingProgress progress)
        {
            if (!_jobs.TryGetValue(jobId, out var job)) return;

            progress.JobId = jobId;

            if (!_subscribers.TryGetValue(jobId, out var subscribers))
            {
                job.Progress = progress;
                return;
            }

            // Take the waiters out under the lock and wake them after it. A woken subscriber registers its next
            // waiter straight away; clearing the list after waking them used to throw that new waiter away, so
            // the stream heard nothing more until its 30-second timeout.
            List<TaskCompletionSource<ProcessingProgress>> waiting;
            lock (subscribers)
            {
                job.Progress = progress;
                waiting = subscribers.ToList();
                subscribers.Clear();
            }

            foreach (var subscriber in waiting)
            {
                // A waiter whose own timeout already cancelled it is skipped.
                subscriber.TrySetResult(progress);
            }
        }

        public void UpdateStage(string jobId, ProcessingStage stage, string operation = "")
        {
            if (!_jobs.TryGetValue(jobId, out var job)) return;

            job.Stage = stage;

            var progress = job.Progress ?? new ProcessingProgress { JobId = jobId };
            progress.Stage = stage.ToString();
            progress.CurrentOperation = operation;

            UpdateProgress(jobId, progress);

            _logger.LogDebug("🔄 Job {JobId} stage updated: {Stage} - {Operation}", jobId, stage, operation);
        }

        public void CompleteJob(string jobId, PdfProcessingResponse result)
        {
            if (!_jobs.TryGetValue(jobId, out var job)) return;

            job.Stage = ProcessingStage.Completed;
            job.EndTime = DateTime.UtcNow;
            job.Result = result;

            var progress = job.Progress ?? new ProcessingProgress { JobId = jobId };
            progress.Stage = "Completed";
            progress.PercentageComplete = 100;
            progress.CurrentOperation = "Processing completed successfully";

            UpdateProgress(jobId, progress);

            var duration = job.EndTime.Value - job.StartTime;
            _logger.LogInformation("✅ Job {JobId} completed in {Duration:F1}s", jobId, duration.TotalSeconds);

            // Persist to database
            _ = _jobHistoryService?.CompleteJobAsync(jobId, result);
        }

        public void BlockJob(string jobId, PdfProcessingResponse result)
        {
            if (!_jobs.TryGetValue(jobId, out var job)) return;

            job.Stage = ProcessingStage.VerificationFailed;
            job.EndTime = DateTime.UtcNow;
            job.Result = result;

            var progress = job.Progress ?? new ProcessingProgress { JobId = jobId };
            progress.Stage = nameof(ProcessingStage.VerificationFailed);
            progress.PercentageComplete = 100;
            progress.CurrentOperation = result.Verification?.Headline ?? "Verification failed";

            UpdateProgress(jobId, progress);

            _logger.LogWarning("⛔ Job {JobId} blocked by verification: {Headline}", jobId, result.Verification?.Headline);

            // The sheets were produced; job history records the processing, JobVerification the block.
            _ = _jobHistoryService?.CompleteJobAsync(jobId, result);
        }

        public void FailJob(string jobId, string errorMessage)
        {
            if (!_jobs.TryGetValue(jobId, out var job)) return;

            job.Stage = ProcessingStage.Failed;
            job.EndTime = DateTime.UtcNow;
            job.ErrorMessage = errorMessage;

            var progress = job.Progress ?? new ProcessingProgress { JobId = jobId };
            progress.Stage = "Failed";
            progress.CurrentOperation = $"Error: {errorMessage}";

            UpdateProgress(jobId, progress);

            _logger.LogError("❌ Job {JobId} failed: {Error}", jobId, errorMessage);

            // Persist to database
            _ = _jobHistoryService?.FailJobAsync(jobId, errorMessage);
        }

        public JobStatus? GetJobStatus(string jobId)
        {
            return _jobs.TryGetValue(jobId, out var job) ? job : null;
        }

        public async IAsyncEnumerable<ProcessingProgress> SubscribeToProgress(string jobId, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (!_jobs.ContainsKey(jobId))
            {
                _logger.LogWarning("Attempted to subscribe to non-existent job: {JobId}", jobId);
                yield break;
            }

            var first = true;
            while (!cancellationToken.IsCancellationRequested)
            {
                ProcessingProgress? progress = null;
                var tcs = new TaskCompletionSource<ProcessingProgress>(TaskCreationOptions.RunContinuationsAsynchronously);

                if (!_subscribers.TryGetValue(jobId, out var subscribers))
                {
                    // Job might have been cleaned up
                    break;
                }

                // A fast job can be finished before the client subscribes. The first time round, hand out the
                // job's current state too. The waiter is registered under the same lock UpdateProgress notifies
                // under, so an update that lands between the snapshot and the wait is not lost.
                ProcessingProgress? current = null;
                lock (subscribers)
                {
                    subscribers.Add(tcs);
                    if (first && _jobs.TryGetValue(jobId, out var snapshotJob))
                    {
                        current = snapshotJob.Progress;
                    }
                }

                if (first)
                {
                    first = false;
                    if (current != null)
                    {
                        yield return current;
                        if (Enum.TryParse<ProcessingStage>(current.Stage, out var currentStage) && IsFinal(currentStage))
                        {
                            lock (subscribers)
                            {
                                subscribers.Remove(tcs);
                            }
                            yield break;
                        }
                    }
                }

                try
                {
                    // Wait for next progress update or timeout
                    using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

                    combinedCts.Token.Register(() => tcs.TrySetCanceled());

                    progress = await tcs.Task;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in progress subscription for job {JobId}", jobId);
                    break;
                }

                if (progress != null)
                {
                    yield return progress;

                    // Check if job is completed
                    if (_jobs.TryGetValue(jobId, out var job) &&
                        IsFinal(job.Stage))
                    {
                        break;
                    }
                }
            }
        }

        public static bool IsFinal(ProcessingStage stage) =>
            stage is ProcessingStage.Completed or ProcessingStage.Failed or ProcessingStage.VerificationFailed;

        public void CleanupOldJobs()
        {
            var cutoff = DateTime.UtcNow.AddHours(-2); // Keep jobs for 2 hours
            var jobsToRemove = _jobs.Where(kvp =>
                kvp.Value.EndTime.HasValue && kvp.Value.EndTime.Value < cutoff ||
                !kvp.Value.EndTime.HasValue && kvp.Value.StartTime < cutoff.AddMinutes(-30) // Remove stuck jobs after 30 minutes
            ).Select(kvp => kvp.Key).ToList();

            foreach (var jobId in jobsToRemove)
            {
                _jobs.TryRemove(jobId, out _);
                _subscribers.TryRemove(jobId, out _);
            }

            if (jobsToRemove.Count > 0)
            {
                _logger.LogInformation("🧹 Cleaned up {Count} old jobs", jobsToRemove.Count);
            }
        }

        private void CleanupCallback(object? state)
        {
            try
            {
                CleanupOldJobs();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during job cleanup");
            }
        }

        public void Dispose()
        {
            _cleanupTimer?.Dispose();
        }
    }
}