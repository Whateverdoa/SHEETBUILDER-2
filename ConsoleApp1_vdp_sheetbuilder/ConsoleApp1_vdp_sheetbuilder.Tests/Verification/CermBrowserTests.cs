using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class CermBrowserTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cermb_" + Guid.NewGuid().ToString("N"));

    public CermBrowserTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "b"));
        Directory.CreateDirectory(Path.Combine(_root, "a"));
        Directory.CreateDirectory(Path.Combine(_root, ".hidden"));
        File.WriteAllText(Path.Combine(_root, "z.CSV"), "x");
        File.WriteAllText(Path.Combine(_root, "y.pdf"), "x");
        File.WriteAllText(Path.Combine(_root, ".h.csv"), "x");
        File.WriteAllText(Path.Combine(_root, "a", "in.csv"), "x");
    }
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public void Browse_ListsFoldersAndCsvOnly()
    {
        var l = CermBrowser.List(_root, "");
        Assert.Equal(new[] { "a", "b", "z.CSV" }, l.Select(e => e.Name));
        Assert.Equal(new[] { true, true, false }, l.Select(e => e.IsFolder));
        Assert.Equal("a", l[0].RelativePath);
        Assert.Equal("a/in.csv", CermBrowser.List(_root, "a")[0].RelativePath);
    }

    [Theory]
    [InlineData("../../etc")]
    [InlineData("a/../../x")]
    public void Browse_RejectsPathOutsideRoot(string rel)
        => Assert.Throws<UnauthorizedAccessException>(() => CermBrowser.List(_root, rel));

    [Fact]
    public void Browse_LeadingSlash_StaysConfinedToRoot()
    {
        // "/etc" is read as <root>/etc, never the real /etc
        Assert.ThrowsAny<IOException>(() => CermBrowser.List(_root, "/etc"));
    }

    [Fact]
    public void Browse_AbsoluteLookingPath_StaysConfinedOrRejected()
    {
        try { Assert.Empty(CermBrowser.List(_root, "C:/x")); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
    }
}
