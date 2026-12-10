using System.Net;
using ConsoleApp1_vdp_sheetbuilder.Services.Shadow;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Shadow;

public class ShadowSpoolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "shadow-spool-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now;
        public FakeClock(DateTimeOffset now) => Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private ShadowSpool Spool(ShadowOptions? options = null) => new(_root, options ?? new ShadowOptions(), _clock);

    private string Source(string name = "src.pdf")
    {
        Directory.CreateDirectory(_root + "-src");
        var path = Path.Combine(_root + "-src", Guid.NewGuid().ToString("N") + name);
        File.WriteAllText(path, "%PDF-1.4 test");
        return path;
    }

    [Fact]
    public void DefaultPolicy_IsShadow()
    {
        Assert.Equal(VerificationPolicy.Shadow, new VerificationOptions().Policy);
    }

    [Fact]
    public void Stage_MovesTheSourceAndPublishesAReadyManifest()
    {
        var spool = Spool();
        var src = Source();

        var staged = spool.Stage("job1", src, "A12345_01 x VDP-1.pdf", "/cerm/K/F/A12345_1/csv/x.csv", VerificationPolicy.Shadow);

        Assert.Equal(ShadowStageResult.Staged, staged);
        Assert.False(File.Exists(src));
        Assert.True(File.Exists(spool.InputPdf("job1")));
        var entry = Assert.Single(spool.List());
        Assert.Equal(("job1", "Queued", "A12345_01 x VDP-1.pdf"), (entry.JobId, entry.Status, entry.FileName));
    }

    [Theory]
    [InlineData("lookup", "lookup")]
    [InlineData("LOOKUP", "lookup")]
    [InlineData("operator", "operator")]
    [InlineData(null, "operator")]
    [InlineData("whatever", "operator")]
    public void Stage_RecordsWhoChoseTheCsv_UnknownIsOperator(string? source, string expected)
    {
        var spool = Spool();
        spool.Stage("job1", Source(), "a.pdf", "/cerm/K/F/A1/csv/x.csv", VerificationPolicy.Shadow, source);

        Assert.Equal(expected, spool.TryClaimNext()!.Manifest.CsvSource);
    }

    [Fact]
    public void Manifest_WrittenBeforeCsvSource_ReadsAsNoSource()
    {
        var spool = Spool();
        Directory.CreateDirectory(Path.Combine(_root, "queue"));
        File.WriteAllText(Path.Combine(_root, "queue", "old.json"),
            """{"jobId":"old","fileName":"a.pdf","csvPath":"K/F/A1/csv/x.csv","policy":"Shadow","createdAt":"2026-12-01T00:00:00+00:00","attempts":0}""");

        var claim = spool.TryClaimNext()!;

        Assert.Equal("old", claim.Manifest.JobId);
        Assert.Null(claim.Manifest.CsvSource);               // the processor treats it as operator
        Assert.Equal(CsvSources.Operator, CsvSources.Normalize(claim.Manifest.CsvSource));
    }

    [Fact]
    public void Stage_WhenTheSpoolIsFull_SkipsAndRecordsIt()
    {
        var spool = Spool(new ShadowOptions { MaxQueued = 1 });
        spool.Stage("job1", Source(), "a.pdf", null, VerificationPolicy.Shadow);
        var src = Source();

        var staged = spool.Stage("job2", src, "b.pdf", null, VerificationPolicy.Shadow);

        Assert.Equal(ShadowStageResult.SpoolFull, staged);
        Assert.True(File.Exists(src)); // left for the caller's normal cleanup
        var skipped = spool.Get("job2")!;
        Assert.Equal(("Skipped", "spool-full"), (skipped.Status, skipped.ReasonCode));
    }

    private static ShadowResult MismatchResult(ShadowManifest m, DateTimeOffset now) =>
        new(m.JobId, m.FileName, "Completed", "Blocked", "headline", "csv-content-mismatch", null, "a/b.csv",
            m.CreatedAt, now, m.Attempts, null);

    private ShadowClaim StageAndClaim(ShadowSpool spool, string jobId)
    {
        spool.Stage(jobId, Source(), "a.pdf", null, VerificationPolicy.Shadow);
        return spool.TryClaimNext()!;
    }

    [Fact]
    public void Spool_MismatchResult_KeepsInputPdf_OtherResultsDoNot()
    {
        var spool = Spool();
        var mismatch = StageAndClaim(spool, "job1");
        Assert.True(spool.Publish(mismatch, MismatchResult(mismatch.Manifest, _clock.Now)));
        Assert.True(File.Exists(spool.InputPdf("job1")));

        var other = StageAndClaim(spool, "job2");
        Assert.True(spool.Publish(other, ShadowResult.Skipped(other.Manifest, "csv-not-found", "none", _clock.Now)));
        Assert.False(File.Exists(spool.InputPdf("job2")));
    }

    [Fact]
    public void Recheck_KeepsTheJobsCreatedAt_AndIsAnOperatorChoice()
    {
        var spool = Spool();
        var created = _clock.Now;
        var claim = StageAndClaim(spool, "job1");
        spool.Publish(claim, MismatchResult(claim.Manifest, _clock.Now));
        _clock.Now += TimeSpan.FromHours(3);

        Assert.Equal(ShadowStageResult.Staged, spool.Recheck("job1", "K/F/A1/csv/other.csv"));

        var manifest = spool.TryClaimNext()!.Manifest;
        Assert.Equal(created, manifest.CreatedAt);              // the job's age, not the recheck time
        Assert.Equal("K/F/A1/csv/other.csv", manifest.CsvPath);
        Assert.Equal(CsvSources.Operator, CsvSources.Normalize(manifest.CsvSource));
    }

    [Fact]
    public void Spool_KeptInput_RemovedAfterKeepHours()
    {
        var spool = Spool(new ShadowOptions { KeepMismatchInputHours = 72 });
        var claim = StageAndClaim(spool, "job1");
        spool.Publish(claim, MismatchResult(claim.Manifest, _clock.Now));

        _clock.Now += TimeSpan.FromHours(71);
        spool.Cleanup();
        Assert.True(File.Exists(spool.InputPdf("job1")));    // within the keep window, also past the 1-day orphan age

        _clock.Now += TimeSpan.FromHours(2);
        spool.Cleanup();
        Assert.False(File.Exists(spool.InputPdf("job1")));
    }

    [Fact]
    public void Claim_IsExclusive()
    {
        var spool = Spool();
        spool.Stage("job1", Source(), "a.pdf", null, VerificationPolicy.Shadow);

        var first = spool.TryClaimNext();
        var second = Spool().TryClaimNext(); // a second worker over the same folder

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.Equal("Running", spool.Get("job1")!.Status);
    }

    [Fact]
    public void ExpiredClaim_IsReclaimed_AndTheStaleWorkerCannotPublish()
    {
        var spool = Spool(new ShadowOptions { LeaseMinutes = 10 });
        spool.Stage("job1", Source(), "a.pdf", null, VerificationPolicy.Shadow);
        var stale = spool.TryClaimNext()!;

        _clock.Now = _clock.Now.AddMinutes(11);
        Assert.Equal(1, spool.ReclaimExpired());
        var fresh = spool.TryClaimNext()!;

        Assert.False(spool.Publish(stale, ShadowResult.Skipped(stale.Manifest, "csv-not-found", "x", _clock.GetUtcNow())));
        Assert.True(spool.Publish(fresh, ShadowResult.Skipped(fresh.Manifest, "csv-not-found", "x", _clock.GetUtcNow())));
        Assert.Equal("Skipped", spool.Get("job1")!.Status);
        Assert.False(File.Exists(spool.InputPdf("job1"))); // inputs go once the result is published
    }

    [Fact]
    public void ExpiredLease_AtMaxAttempts_IsFailed_NotRetriedForever()
    {
        // A job that kills the process (native crash, OOM) leaves an expired claim behind every time.
        var spool = Spool(new ShadowOptions { LeaseMinutes = 10, MaxAttempts = 2 });
        spool.Stage("job1", Source(), "a.pdf", null, VerificationPolicy.Shadow);
        spool.TryClaimNext();
        _clock.Now = _clock.Now.AddMinutes(11);
        spool.ReclaimExpired();                       // attempt 1: back in the queue
        spool.TryClaimNext();
        _clock.Now = _clock.Now.AddMinutes(11);

        spool.ReclaimExpired();                       // attempt 2: the limit

        var entry = spool.Get("job1")!;
        Assert.Equal(("Failed", "lease-expired"), (entry.Status, entry.ReasonCode));
        Assert.Null(spool.TryClaimNext());
        Assert.False(File.Exists(spool.InputPdf("job1")));
    }

    [Fact]
    public void Requeue_WaitsForTheDelay_AndCountsTheAttempt()
    {
        var spool = Spool();
        spool.Stage("job1", Source(), "a.pdf", null, VerificationPolicy.Shadow);
        var claim = spool.TryClaimNext()!;

        spool.Requeue(claim, TimeSpan.FromMinutes(5), "cerm-unavailable");

        Assert.Null(spool.TryClaimNext());
        _clock.Now = _clock.Now.AddMinutes(6);
        var again = spool.TryClaimNext()!;
        Assert.Equal(1, again.Manifest.Attempts);
    }

    [Fact]
    public void Queue_SurvivesARestart()
    {
        Spool().Stage("job1", Source(), "a.pdf", null, VerificationPolicy.Shadow);

        var afterRestart = Spool();

        Assert.Equal("job1", afterRestart.TryClaimNext()!.Manifest.JobId);
    }

    [Fact]
    public void Cleanup_RemovesOldResultsAndOrphanInputs_KeepsActiveWork()
    {
        var spool = Spool(new ShadowOptions { RetentionDays = 7 });
        spool.Stage("old", Source(), "a.pdf", null, VerificationPolicy.Shadow);
        var claim = spool.TryClaimNext()!;
        spool.Publish(claim, ShadowResult.Skipped(claim.Manifest, "csv-not-found", "x", _clock.GetUtcNow()));
        spool.Stage("active", Source(), "b.pdf", null, VerificationPolicy.Shadow);
        File.WriteAllText(Path.Combine(_root, "inputs", "orphan.pdf"), "x");
        File.SetLastWriteTimeUtc(Path.Combine(_root, "inputs", "orphan.pdf"), _clock.Now.UtcDateTime.AddDays(-2));

        _clock.Now = _clock.Now.AddDays(8);
        spool.Cleanup();

        Assert.Null(spool.Get("old"));
        Assert.False(File.Exists(Path.Combine(_root, "inputs", "orphan.pdf")));
        Assert.Equal("Queued", spool.Get("active")!.Status);
        Assert.True(File.Exists(spool.InputPdf("active")));
    }

    [Theory]
    [InlineData("127.0.0.1", "secret", "secret", true)]
    [InlineData("::1", "secret", "secret", true)]
    [InlineData("10.102.10.8", "secret", "secret", false)]
    [InlineData("127.0.0.1", "wrong", "secret", false)]
    [InlineData("127.0.0.1", null, "secret", false)]
    [InlineData("127.0.0.1", "", "", false)]      // no token configured: closed
    [InlineData(null, "secret", "secret", false)] // unknown peer: closed
    public void Access_NeedsLoopbackAndTheToken(string? remote, string? token, string configured, bool allowed)
    {
        Assert.Equal(allowed, ShadowAccess.IsAllowed(remote is null ? null : IPAddress.Parse(remote), token, configured));
    }
}
