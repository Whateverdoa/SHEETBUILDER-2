using System.IO;
using ConsoleApp1_vdp_sheetbuilder.Services;

namespace ConsoleApp1_vdp_sheetbuilder.Tests;

public sealed class UploadPathsTests
{
    private static readonly string Uploads = Path.Combine(Path.GetTempPath(), "sb-uploads");

    [Theory]
    [InlineData("../../etc/evil.pdf", "_evil.pdf")]
    [InlineData("/abs/path/job.pdf", "_job.pdf")]
    [InlineData("label run 1.pdf", "_label run 1.pdf")]
    [InlineData("..", "_upload.pdf")]
    [InlineData("", "_upload.pdf")]
    public void StaysInsideUploads_AndKeepsDownloadSuffix(string clientName, string expectedSuffix)
    {
        var path = UploadPaths.ForUpload(Uploads, clientName);

        Assert.Equal(Path.GetFullPath(Uploads), Path.GetDirectoryName(path));
        Assert.EndsWith(expectedSuffix, path);
    }
}
