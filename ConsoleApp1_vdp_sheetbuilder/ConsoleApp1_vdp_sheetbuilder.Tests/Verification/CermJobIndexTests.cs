using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class CermJobIndexTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cermi_" + Guid.NewGuid().ToString("N"));
    public CermJobIndexTests() => Directory.CreateDirectory(Path.Combine(_root, "C", "F", "916202_612503"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public async Task Refresh_DeduplicatesConcurrentCallers()
    {
        var rootListings = 0;
        using var gate = new ManualResetEventSlim();
        var fs = new CermFs(p =>
        {
            if (p == Path.GetFullPath(_root)) { Interlocked.Increment(ref rootListings); gate.Wait(); }
            return CermFs.Real.Dirs(p);
        }, CermFs.Real.Files);
        var index = new CermJobIndex(new VerificationOptions { CermRoot = _root }, fs);

        var tasks = Enumerable.Range(0, 5).Select(_ => index.RefreshAsync()).ToArray();
        gate.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(1, rootListings);
        Assert.NotNull(index.LastRefreshed);
        Assert.Equal(new[] { "C/F/916202_612503" }, index.FindJobFolders("916202"));
    }

    [Fact]
    public async Task Refresh_CallerCancel_DoesNotAbortScan()
    {
        using var gate = new ManualResetEventSlim();
        var fs = new CermFs(p => { gate.Wait(); return CermFs.Real.Dirs(p); }, CermFs.Real.Files);
        var index = new CermJobIndex(new VerificationOptions { CermRoot = _root }, fs);
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => index.RefreshAsync(cts.Token));
        gate.Set();
        await index.RefreshAsync();
        Assert.Single(index.FindJobFolders("916202"));
    }

    [Fact]
    public async Task Refresh_MissingRoot_MarksUnavailable()
    {
        var index = new CermJobIndex(new VerificationOptions { CermRoot = Path.Combine(_root, "nope") });
        await index.RefreshAsync();
        Assert.False(index.RootAvailable);
        Assert.Null(index.LastRefreshed);
    }

    [Fact]
    public async Task FindJobFolders_RequiresNonDigitAfterJobNumber()
    {
        Directory.CreateDirectory(Path.Combine(_root, "C", "F", "9162021_x"));
        var index = new CermJobIndex(new VerificationOptions { CermRoot = _root });
        await index.RefreshAsync();
        Assert.Equal(new[] { "C/F/916202_612503" }, index.FindJobFolders("916202"));
    }
}
