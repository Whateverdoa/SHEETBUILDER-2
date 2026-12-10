using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class CsvChoiceMessagesTests
{
    private const string Path = "Klant/Formaat/A12345_BLAUW/csv/A12345_BLAUW_VDP2.csv";

    [Fact]
    public void Mismatch_HasThreeParts_WithEvidence()
    {
        var picked = new ContentSample(Path, 14, 0, Array.Empty<int>(), 400) { PagesSampled = new[] { 1, 2, 412 } };
        var choice = new CsvChoice("name", new[] { new CsvCandidate(Path, 7, 2) }, new[] { picked }, null, null);

        var lines = CsvChoiceMessages.Mismatch(choice, picked, "A12345_BLAUW_VDP2.pdf").Split('\n');

        Assert.Equal(3, lines.Length);
        Assert.Equal("This PDF does not match the CSV it was most likely made from.", lines[0]);
        Assert.Equal($"Picked: {Path} (name; VDP 2, shared words BLAUW). 0 of 14 sampled values from pages 1, 2 and 412 found in this CSV.",
            lines[1]);
        Assert.Equal("Either the PDF was made from another CSV, or the PDF is wrong. Choose the right CSV to check again, " +
                     "or have prepress look at the PDF.", lines[2]);
    }

    [Fact]
    public void Mismatch_WithoutRunOrSharedWords_SaysNone()
    {
        const string path = "K/F/A12345/csv/A12345.csv";
        var picked = new ContentSample(path, 6, 1, Array.Empty<int>(), 4) { PagesSampled = new[] { 1 } };
        var choice = new CsvChoice("folder", new[] { new CsvCandidate(path, 0, null) }, new[] { picked }, null, null);

        var line = CsvChoiceMessages.Mismatch(choice, picked).Split('\n')[1];

        Assert.Equal($"Picked: {path} (folder; VDP none, shared words none). 1 of 6 sampled values from page 1 found in this CSV.", line);
    }
}
