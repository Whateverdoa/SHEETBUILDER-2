using System.Text;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class RowSelectorTests
{
    private static readonly string[] Covering = { "stans.pdf" };

    // coveredRows: rows (1-based) where every lane is covered
    private static VerificationCsv Build(int rows, params int[] coveredRows)
    {
        var sb = new StringBuilder("Kolom_1,pdf_1,omschrijving_1,Kolom_2,pdf_2,omschrijving_2\n");
        for (var r = 1; r <= rows; r++)
        {
            var bg = coveredRows.Contains(r) ? "stans.pdf" : "leeg.pdf";
            sb.Append($"A{r},{bg},,B{r},{bg},\n");
        }
        var path = Path.Combine(Path.GetTempPath(), $"verif-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, sb.ToString());
        return VerificationCsv.Load(path);
    }

    [Fact]
    public void Quick_TakesFirstAndLastRows()
    {
        var sel = RowSelector.Select(Build(50), VerificationMode.Quick, 10, Covering);
        Assert.Equal(Enumerable.Range(1, 10).Concat(Enumerable.Range(41, 10)), sel);
    }

    [Fact]
    public void Quick_SkipsFullyCoveredRows()
    {
        var first = RowSelector.Select(Build(50, 1, 12), VerificationMode.Quick, 10, Covering);
        Assert.Equal(Enumerable.Range(2, 10).Concat(Enumerable.Range(41, 10)), first);

        var wider = RowSelector.Select(Build(50, 1, 12), VerificationMode.Quick, 11, Covering);
        Assert.Equal(Enumerable.Range(2, 10).Concat(new[] { 13 }).Concat(Enumerable.Range(40, 11)), wider);
    }

    [Fact]
    public void Quick_SmallCsvChecksEveryRow()
    {
        var sel = RowSelector.Select(Build(15), VerificationMode.Quick, 10, Covering);
        Assert.Equal(Enumerable.Range(1, 15), sel);
    }

    [Fact]
    public void Full_TakesAllRowsWithAnUncoveredLane()
    {
        var sel = RowSelector.Select(Build(6, 2, 5), VerificationMode.Full, 10, Covering);
        Assert.Equal(new[] { 1, 3, 4, 6 }, sel);
    }

    [Fact]
    public void Off_TakesNothing()
    {
        Assert.Empty(RowSelector.Select(Build(6), VerificationMode.Off, 10, Covering));
    }
}
