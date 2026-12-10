using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class CsvLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cerm_" + Guid.NewGuid().ToString("N"));

    public CsvLocatorTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private void Csv(string relative)
    {
        var p = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, "a,b\n");
    }

    private VerificationOptions Opts() => new() { CermRoot = _root };

    [Theory]
    [InlineData("916202_1 barcode_VDP_1_35x980-vdp.pdf", "916202_612503/csv/916202_612503 VDP_1.csv")]
    [InlineData("A17291_01 VDP-2 6x930-vdp.pdf", "A17291_675152/csv/A17291_675152 VDP_2.csv")]
    [InlineData("S-103096-PLUSPACK-vdp1f-vdp.pdf", "S-103096/csv/S-103096 VDP_1.csv")]
    [InlineData("A06234_01 667554_CODE_VDP 15x945-vdp.pdf", "A06234_667554/csv/A06234_667554 VDP.csv")]
    public void Locate_FindsCsvByJobAndRun(string upload, string expectedRelative)
    {
        foreach (var job in new[] { "916202_612503", "A17291_675152", "S-103096", "A06234_667554" })
        {
            var name = job;
            Csv($"CUST A B.V./FORMAAT  40 x  25/{job}/csv/{name} VDP_1.csv".Replace("A06234_667554 VDP_1", "A06234_667554 VDP"));
        }
        Csv("CUST A B.V./FORMAAT  40 x  25/916202_612503/csv/916202_612503 VDP_10.csv");
        Csv("CUST A B.V./FORMAAT  40 x  25/A17291_675152/csv/A17291_675152 VDP_2.csv");

        var r = CsvLocator.Locate(upload, Opts(), CancellationToken.None);

        Assert.Equal("found", r.Status);
        Assert.Equal(Path.Combine(_root, "CUST A B.V./FORMAAT  40 x  25/" + expectedRelative), r.CsvPath);
    }

    [Fact]
    public void Locate_ZeroPaddedJobNumber_FindsUnpaddedFolder()
    {
        Csv("C/F/A23129_678834/csv/A23129_678834 VDP.csv");
        var r = CsvLocator.Locate("A023129_01 A5 stickervel Kerstman 4x840-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("found", r.Status);
    }

    [Fact]
    public void Locate_IgnoresBrowserCopySuffix()
    {
        Csv("C/F/916202_612503/csv/916202_612503 VDP_1.csv");
        var r = CsvLocator.Locate("916202_1 barcode_VDP_1_35x980-vdp (1).pdf", Opts(), CancellationToken.None);
        Assert.Equal("found", r.Status);
    }

    [Fact]
    public void Locate_DoesNotMatchOtherRunOrInputFolder()
    {
        Csv("C/F/916202_612503/csv/916202_612503 VDP_10.csv");
        Csv("C/F/916202_612503/input/916202_612503 VDP_1.csv");
        var r = CsvLocator.Locate("916202_1 x_VDP_1_35x980-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("not-found", r.Status);
        Assert.Equal("C/F/916202_612503", r.NearestFolder);
    }

    [Fact]
    public void Locate_ReturnsCandidates_WhenAmbiguous()
    {
        Csv("C/F/916202_612503/csv/916202_612503 VDP_1.csv");
        Csv("C/G/916202_999999/csv/916202_999999 VDP_1.csv");
        var r = CsvLocator.Locate("916202_1 x_VDP_1_35x980-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("ambiguous", r.Status);
        Assert.Equal(2, r.Candidates.Count);
        Assert.All(r.Candidates, c => Assert.DoesNotContain('\\', c));
    }

    [Fact]
    public void Locate_ReturnsNotFound_WhenRootMissing()
    {
        var o = new VerificationOptions { CermRoot = Path.Combine(_root, "nope") };
        var r = CsvLocator.Locate("916202_1 x_VDP_1.pdf", o, CancellationToken.None);
        Assert.Equal("not-found", r.Status);
        Assert.Null(r.NearestFolder);
    }

    [Fact]
    public void Locate_CancelledToken_ReportsCancelled()
    {
        Csv("C/F/916202_612503/csv/916202_612503 VDP_1.csv");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var r = CsvLocator.Locate("916202_1 x_VDP_1.pdf", Opts(), cts.Token);
        Assert.Equal("not-found", r.Status);
        Assert.Contains("cancelled", r.Message);
    }

    [Fact]
    public void Locate_NoJobNumber_IsNotFound()
    {
        var r = CsvLocator.Locate("hello.pdf", Opts(), CancellationToken.None);
        Assert.Equal("not-found", r.Status);
    }

    [Fact]
    public void Locate_JobPrefixCollision_DoesNotMatch()
    {
        Csv("C/F/9162021_x/csv/9162021_x VDP_1.csv");
        var r = CsvLocator.Locate("916202_1 x_VDP_1.pdf", Opts(), CancellationToken.None);
        Assert.Equal("not-found", r.Status);
        Assert.Null(r.NearestFolder);
    }

    private static CermFs Blocking(ManualResetEventSlim release)
        => new(_ => { release.Wait(); return Array.Empty<string>(); }, _ => Array.Empty<string>());

    [Fact]
    public void Locate_ReturnsWithinTimeout_WhenIndexScanHangs()
    {
        using var release = new ManualResetEventSlim();
        var o = new VerificationOptions { CermRoot = _root, IndexRefreshWaitSeconds = 1, LookupTimeoutSeconds = 1 };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = CsvLocator.Locate("916202_1 x_VDP_1.pdf", o, new CermJobIndex(o, Blocking(release)), CancellationToken.None);
        sw.Stop();
        release.Set();
        Assert.Equal("not-found", r.Status);
        Assert.Contains("timed out", r.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), sw.Elapsed.ToString());
    }

    [Fact]
    public void Locate_ReturnsWithinTimeout_WhenCsvListingHangs()
    {
        Csv("C/F/916202_612503/csv/916202_612503 VDP_1.csv");
        using var release = new ManualResetEventSlim();
        var o = new VerificationOptions { CermRoot = _root, IndexRefreshWaitSeconds = 5, LookupTimeoutSeconds = 1 };
        // real directory listing for the index, hanging file listing for the csv folder
        var fs = new CermFs(CermFs.Real.Dirs, p => { release.Wait(); return Array.Empty<string>(); });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = CsvLocator.Locate("916202_1 x_VDP_1.pdf", o, new CermJobIndex(o, fs), CancellationToken.None);
        sw.Stop();
        release.Set();
        Assert.Contains("timed out", r.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), sw.Elapsed.ToString());
    }

    [Fact]
    public void Locate_FindsJobCreatedAfterIndexWasBuilt()
    {
        var o = Opts();
        var index = new CermJobIndex(o);
        index.RefreshAsync().Wait();
        Assert.Empty(index.FindJobFolders("916202"));
        Csv("C/F/916202_612503/csv/916202_612503 VDP_1.csv");
        var r = CsvLocator.Locate("916202_1 x_VDP_1.pdf", o, index, CancellationToken.None);
        Assert.Equal("found", r.Status);
    }

    [Fact]
    public void Locate_UsesCachedIndex_WithoutRescanOnHit()
    {
        Csv("C/F/916202_612503/csv/916202_612503 VDP_1.csv");
        var o = Opts();
        var scans = 0;
        var fs = new CermFs(p => { if (p == Path.GetFullPath(_root)) Interlocked.Increment(ref scans); return CermFs.Real.Dirs(p); }, CermFs.Real.Files);
        var index = new CermJobIndex(o, fs);
        Assert.Equal("found", CsvLocator.Locate("916202_1 x_VDP_1.pdf", o, index, CancellationToken.None).Status);
        Assert.Equal("found", CsvLocator.Locate("916202_1 x_VDP_1.pdf", o, index, CancellationToken.None).Status);
        Assert.Equal(1, scans);
    }

    private void TwoJobFolders()
    {
        foreach (var f in new[] { "A20435_677245", "A20435_677251" })
        {
            Csv($"C/F/{f}/csv/{f} VDP_1.csv");
            Csv($"C/F/{f}/csv/{f} VDP_2.csv");
        }
    }

    [Theory]
    [InlineData("A20435 677245 BLAUW VDP1  20x960-vdp.pdf", "A20435_677245 VDP_1.csv")]
    [InlineData("A20435 677251 GROEN VDP2  20x960-vdp.pdf", "A20435_677251 VDP_2.csv")]
    public void Locate_TwoJobFolders_PicksTheOneHoldingThePdf(string upload, string expectedCsv)
    {
        TwoJobFolders();
        File.WriteAllText(Path.Combine(_root, "C/F/A20435_677245/A20435 677245 BLAUW VDP1  20x960-vdp.pdf"), "");
        File.WriteAllText(Path.Combine(_root, "C/F/A20435_677251/A20435 677251 GROEN VDP2  20x960-vdp.pdf"), "");
        var r = CsvLocator.Locate(upload, Opts(), CancellationToken.None);
        Assert.Equal("found", r.Status);
        Assert.EndsWith(expectedCsv, r.CsvPath);
    }

    [Fact]
    public void Locate_TwoJobFolders_NoPdfOnCerm_UsesOrderNumberInName()
    {
        TwoJobFolders();
        var r = CsvLocator.Locate("A20435 677245 BLAUW VDP1  20x960-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("found", r.Status);
        Assert.EndsWith("A20435_677245 VDP_1.csv", r.CsvPath);
    }

    [Fact]
    public void Locate_DropsProefCsv()
    {
        Csv("C/F/A23713_678483/csv/A23713_678483_lijst_gesorteerd_OPERATOR_VDP.csv");
        Csv("C/F/A23713_678483/csv/A23713_678483_lijst_proef.csv");
        var r = CsvLocator.Locate("A23713_01 Maandstickers_42x966-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("found", r.Status);
        Assert.EndsWith("OPERATOR_VDP.csv", r.CsvPath);
    }

    [Fact]
    public void Locate_OnlyProefCsv_IsKept()
    {
        Csv("C/F/A23713_678483/csv/x_proef.csv");
        var r = CsvLocator.Locate("A23713_01 Maandstickers_42x966-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("found", r.Status);
        Assert.EndsWith("x_proef.csv", r.CsvPath);
    }

    [Fact]
    public void Locate_FolderListingThrows_KeepsAllFolders()
    {
        TwoJobFolders();
        var o = Opts();
        var fs = new CermFs(CermFs.Real.Dirs, p =>
            Path.GetFileName(p) == "csv" ? CermFs.Real.Files(p) : throw new IOException("share gone"));
        var r = CsvLocator.Locate("A20435 BLAUW VDP1  20x960-vdp.pdf", o, new CermJobIndex(o, fs), CancellationToken.None);
        Assert.Equal("ambiguous", r.Status);
        Assert.Equal(2, r.Candidates.Count);
    }

    [Fact]
    public void PickFolders_ByLocation_SetsFlag()
    {
        TwoJobFolders();
        File.WriteAllText(Path.Combine(_root, "C/F/A20435_677251/A20435 677251 GROEN VDP2  20x960-vdp.pdf"), "");
        var name = CsvNameTokens.Parse("A20435 677251 GROEN VDP2  20x960-vdp.pdf")!;
        var folders = new[] { "C/F/A20435_677245", "C/F/A20435_677251" };
        var picked = CsvLocator.PickFolders(CermFs.Real, Path.GetFullPath(_root), folders, name, out var byLocation);
        Assert.Equal(new[] { "C/F/A20435_677251" }, picked);
        Assert.True(byLocation);
    }

    [Fact]
    public void PickFolders_ByOrderNumber_DoesNotSetFlag()
    {
        TwoJobFolders();
        var name = CsvNameTokens.Parse("A20435 677251 GROEN VDP2  20x960-vdp.pdf")!;
        var folders = new[] { "C/F/A20435_677245", "C/F/A20435_677251" };
        var picked = CsvLocator.PickFolders(CermFs.Real, Path.GetFullPath(_root), folders, name, out var byLocation);
        Assert.Equal(new[] { "C/F/A20435_677251" }, picked);
        Assert.False(byLocation);
    }

    [Fact]
    public void DropIgnored_WholeTokensOnly_AndNarrowOnly()
    {
        var words = new[] { "proef", "proof", "test" };
        Assert.Equal(new[] { "/a/x_OPERATOR_VDP.csv", "/a/contest.csv" },
            CsvLocator.DropIgnored(new[] { "/a/x_OPERATOR_VDP.csv", "/a/x_Proef.csv", "/a/contest.csv" }, words));
        Assert.Equal(new[] { "/a/x_proef.csv" }, CsvLocator.DropIgnored(new[] { "/a/x_proef.csv" }, words));
    }

    [Fact]
    public void Locate_FolderListingHangs_KeepsAllFolders_NotTimedOut()
    {
        TwoJobFolders();
        using var release = new ManualResetEventSlim();
        var o = new VerificationOptions { CermRoot = _root, IndexRefreshWaitSeconds = 5, LookupTimeoutSeconds = 1 };
        var fs = new CermFs(CermFs.Real.Dirs, p =>
        {
            if (Path.GetFileName(p) == "csv") return CermFs.Real.Files(p);
            release.Wait();
            return Array.Empty<string>();
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = CsvLocator.Locate("A20435 BLAUW VDP1  20x960-vdp.pdf", o, new CermJobIndex(o, fs), CancellationToken.None);
        sw.Stop();
        release.Set();
        Assert.Equal("ambiguous", r.Status);
        Assert.Equal(2, r.Candidates.Count);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), sw.Elapsed.ToString());
    }

    [Fact]
    public void Locate_BlankIgnoreWord_IsIgnored()
    {
        Csv("C/F/A23713_678483/csv/A23713_678483_lijst_OPERATOR_VDP.csv");
        Csv("C/F/A23713_678483/csv/A23713_678483_lijst_proef.csv");
        var o = new VerificationOptions { CermRoot = _root, CsvIgnoreWords = new[] { "", "  ", "proef" } };
        var r = CsvLocator.Locate("A23713_01 Maandstickers_42x966-vdp.pdf", o, CancellationToken.None);
        Assert.Equal("found", r.Status);
        Assert.EndsWith("OPERATOR_VDP.csv", r.CsvPath);
    }

    [Fact]
    public void Locate_A06616_ThreeVdpCsvs_IsAmbiguousWithScores()
    {
        foreach (var f in new[] { "668484_proef.csv", "A06616_668484_combi H80 P150 VDP.csv", "A06616_668484_H80 VDP.csv", "A06616_668484_P150 VDP.csv" })
            Csv("C/F/A06616_668484/csv/" + f);
        var r = CsvLocator.Locate("A06616_01 668484 VDP 12x924-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("ambiguous", r.Status);
        Assert.Equal(3, r.Scored.Count);
        Assert.Equal(r.Candidates, r.Scored.Select(c => c.Path).ToList());
        Assert.DoesNotContain(r.Scored, c => c.Path.Contains("proef"));
        Assert.All(r.Scored, c => Assert.DoesNotContain('\\', c.Path));
    }

    [Fact]
    public void Locate_A10958_RunDiffersButSharesHerstel_IsAmbiguousWithOneCandidate()
    {
        Csv("C/F/A10958_671223/csv/A10958_671223-HERSTEL VDP 1.csv");
        var r = CsvLocator.Locate("A10958_02 HERSTEL VDP 2 10x900-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("ambiguous", r.Status);
        var c = Assert.Single(r.Scored);
        Assert.Equal(-2, c.Score);
        Assert.Equal(1, c.Run);
        Assert.Equal("One possible CSV, but its VDP number differs; it needs a content check.", r.Message);
    }

    [Fact]
    public void Locate_ScoreWinner_IsFound_ChosenByName()
    {
        Csv("C/F/X12345_1/csv/X12345_H80 VDP.csv");
        Csv("C/F/X12345_1/csv/X12345_P150 VDP.csv");
        var r = CsvLocator.Locate("X12345_01 H80 VDP 12x924-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("found", r.Status);
        Assert.EndsWith("X12345_H80 VDP.csv", r.CsvPath);
        Assert.Equal("name", r.ChosenBy);
    }

    [Fact]
    public void Locate_ScoreWinner_IsFound_ScoredHasThePickFirstThenSiblings()
    {
        Csv("C/F/X12345_1/csv/X12345_H80 VDP.csv");
        Csv("C/F/X12345_1/csv/X12345_P150 VDP.csv");
        Csv("C/F/X12345_1/csv/X12345_proef.csv");
        var r = CsvLocator.Locate("X12345_01 H80 VDP 12x924-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("found", r.Status);
        Assert.Equal("C/F/X12345_1/csv/X12345_H80 VDP.csv", Assert.Single(r.Candidates));
        Assert.Equal(new[] { "C/F/X12345_1/csv/X12345_H80 VDP.csv", "C/F/X12345_1/csv/X12345_P150 VDP.csv" },
            r.Scored.Select(c => c.Path).ToArray());
    }

    [Fact]
    public void Locate_UniqueCsvInPdfFolder_IsChosenByFolder()
    {
        TwoJobFolders();
        File.WriteAllText(Path.Combine(_root, "C/F/A20435_677251/A20435 677251 GROEN VDP2  20x960-vdp.pdf"), "");
        var r = CsvLocator.Locate("A20435 677251 GROEN VDP2  20x960-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("found", r.Status);
        Assert.Equal("name", r.ChosenBy); // two CSVs remain in the folder; the run decides
        Csv("C/F/A30000_1/csv/A30000_1 VDP.csv");
        Csv("C/G/A30000_2/csv/A30000_2 VDP.csv");
        File.WriteAllText(Path.Combine(_root, "C/G/A30000_2/A30000 x VDP-vdp.pdf"), "");
        var r2 = CsvLocator.Locate("A30000 x VDP-vdp.pdf", Opts(), CancellationToken.None);
        Assert.Equal("found", r2.Status);
        Assert.Equal("folder", r2.ChosenBy);
    }
}
