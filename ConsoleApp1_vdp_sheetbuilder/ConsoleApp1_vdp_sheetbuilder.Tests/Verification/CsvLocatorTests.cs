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
    public void Locate_TimesOut()
    {
        Csv("C/F/916202_612503/csv/916202_612503 VDP_1.csv");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var r = CsvLocator.Locate("916202_1 x_VDP_1.pdf", Opts(), cts.Token);
        Assert.Equal("not-found", r.Status);
        Assert.Contains("timed out", r.Message);
    }

    [Fact]
    public void Locate_NoJobNumber_IsNotFound()
    {
        var r = CsvLocator.Locate("hello.pdf", Opts(), CancellationToken.None);
        Assert.Equal("not-found", r.Status);
    }
}
