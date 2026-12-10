using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class CsvNameTokensTests
{
    [Theory]
    [InlineData("A20435 677245 BLAUW VDP1  20x960-vdp.pdf", "A20435", 1, new[] { "677245", "BLAUW" })]
    [InlineData("A10958_01 300xCandle250ml_VDP4_9x927 HERSTEL-vdp.pdf", "A10958", 4, new[] { "300XCANDLE250ML", "HERSTEL" })]
    [InlineData("A23713_01 Maandstickers_42x966-vdp (1).pdf", "A23713", null, new[] { "MAANDSTICKERS" })]
    [InlineData("S-103096-PLUSPACK-vdp1f-vdp.pdf", "S-103096", 1, new[] { "PLUSPACK" })]
    public void Parse_SplitsJobRunAndTokens(string name, string job, int? run, string[] tokens)
    {
        var p = CsvNameTokens.Parse(name)!;
        Assert.Equal(job, p.Job);
        Assert.Equal(run, p.Run);
        Assert.Equal(tokens, p.Tokens);
    }

    [Fact]
    public void Parse_ZeroPaddedJob_HasBothVariants() =>
        Assert.Equal(new[] { "A023129", "A23129" },
            CsvNameTokens.Parse("A023129_01 A5 stickervel Kerstman 4x840-vdp.pdf")!.JobVariants);

    [Fact]
    public void Parse_NoJobNumber_ReturnsNull() =>
        Assert.Null(CsvNameTokens.Parse("hello-vdp.pdf"));

    [Fact]
    public void ParseCsv_ReadsRunAndTokens()
    {
        var (run, tokens) = CsvNameTokens.ParseCsv("A10958_671223-HERSTEL VDP 1.csv");
        Assert.Equal(1, run);
        Assert.Contains("HERSTEL", tokens);
    }

    [Fact]
    public void RunNumberWithThreeDigits_IsNotAToken()
    {
        var p = CsvNameTokens.Parse("A10958_01 HERSTEL VDP_100 12x924-vdp.pdf")!;
        Assert.Equal(100, p.Run);
        Assert.DoesNotContain("100", p.Tokens);
        Assert.Contains("HERSTEL", p.Tokens);
        var (run, tokens) = CsvNameTokens.ParseCsv("A10958_671223 VDP 100.csv");
        Assert.Equal(100, run);
        Assert.DoesNotContain("100", tokens);
        Assert.Contains("671223", tokens);
    }
}
