using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using ConsoleApp1_vdp_sheetbuilder.Models;
using ConsoleApp1_vdp_sheetbuilder.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ConsoleApp1_vdp_sheetbuilder.Tests
{
    /// <summary>
    /// A fast job can finish before the browser opens its progress stream. The stream must then
    /// report the finished state at once instead of waiting for an update that never comes.
    /// </summary>
    public class ProgressServiceTests
    {
        private static async Task<List<ProcessingProgress>> ReadAll(ProgressService service, string jobId, TimeSpan limit)
        {
            using var cts = new CancellationTokenSource(limit);
            var seen = new List<ProcessingProgress>();
            await foreach (var p in service.SubscribeToProgress(jobId, cts.Token))
            {
                // ProgressService mutates one progress object per job; copy it the way the SSE endpoint
                // serialises it, at the moment it is handed out.
                seen.Add(new ProcessingProgress { Stage = p.Stage, PercentageComplete = p.PercentageComplete });
            }
            return seen;
        }

        [Fact]
        public async Task SubscriberAfterCompletion_GetsCompletedAtOnce()
        {
            var service = new ProgressService(NullLogger<ProgressService>.Instance);
            var jobId = service.CreateJob();
            service.CompleteJob(jobId, new PdfProcessingResponse { Success = true });

            var clock = Stopwatch.StartNew();
            var seen = await ReadAll(service, jobId, TimeSpan.FromSeconds(10));

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"stream took {clock.Elapsed.TotalSeconds:F1}s");
            var only = Assert.Single(seen);
            Assert.Equal("Completed", only.Stage);
            Assert.Equal(100, only.PercentageComplete);
        }

        [Fact]
        public async Task SubscriberAfterFailure_GetsFailedAtOnce()
        {
            var service = new ProgressService(NullLogger<ProgressService>.Instance);
            var jobId = service.CreateJob();
            service.FailJob(jobId, "boom");

            var clock = Stopwatch.StartNew();
            var seen = await ReadAll(service, jobId, TimeSpan.FromSeconds(10));

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"stream took {clock.Elapsed.TotalSeconds:F1}s");
            Assert.Equal("Failed", Assert.Single(seen).Stage);
        }

        [Fact]
        public async Task SubscriberOnThreadPool_ReceivesEveryUpdateThroughCompletion()
        {
            // On the thread pool (no sync context, as in ASP.NET Core) a waiter's continuation used to run inside
            // UpdateProgress, register the next waiter, and then lose it to UpdateProgress's own Clear().
            var service = new ProgressService(NullLogger<ProgressService>.Instance);
            var jobId = service.CreateJob();
            var reading = Task.Run(() => ReadAll(service, jobId, TimeSpan.FromSeconds(10)));
            await Task.Delay(200);

            var clock = Stopwatch.StartNew();
            await Task.Run(async () =>
            {
                service.UpdateProgress(jobId, new ProcessingProgress { Stage = "PreparingDimensions" });
                await Task.Delay(50);
                service.UpdateProgress(jobId, new ProcessingProgress { Stage = "ProcessingPages", PercentageComplete = 50 });
                await Task.Delay(50);
                service.CompleteJob(jobId, new PdfProcessingResponse { Success = true });
            });
            var seen = await reading;

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"stream took {clock.Elapsed.TotalSeconds:F1}s");
            Assert.Equal("Completed", seen[^1].Stage);
        }

        [Fact]
        public async Task SubscriberDuringProcessing_GetsCurrentStateThenTheRest()
        {
            var service = new ProgressService(NullLogger<ProgressService>.Instance);
            var jobId = service.CreateJob();
            service.UpdateProgress(jobId, new ProcessingProgress { Stage = "ProcessingPages", PercentageComplete = 40 });

            var reading = ReadAll(service, jobId, TimeSpan.FromSeconds(10));
            await Task.Delay(200);
            service.CompleteJob(jobId, new PdfProcessingResponse { Success = true });
            var seen = await reading;

            Assert.Equal(2, seen.Count);
            Assert.Equal("ProcessingPages", seen[0].Stage);
            Assert.Equal(40, seen[0].PercentageComplete);
            Assert.Equal("Completed", seen[1].Stage);
        }
    }
}
