using System.Text;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class RowSelectorTests
{
    private static readonly VerificationOptions Options = new();

    // lanes: one string per lane, one char per row: 'S' = stans.pdf (covered), 'L' = leeg.pdf (printed), '.' = empty pdf_k
    private static VerificationCsv Lanes(params string[] lanes)
    {
        var rows = lanes[0].Length;
        var sb = new StringBuilder(string.Join(",",
            Enumerable.Range(1, lanes.Length).Select(k => $"Kolom_{k},pdf_{k},omschrijving_{k}")));
        sb.Append('\n');
        for (var r = 1; r <= rows; r++)
        {
            sb.Append(string.Join(",", lanes.Select((l, i) =>
                $"V{i + 1}_{r},{(l[r - 1] == 'S' ? "stans.pdf" : l[r - 1] == 'L' ? "leeg.pdf" : "")},")));
            sb.Append('\n');
        }
        var path = Path.Combine(Path.GetTempPath(), $"verif-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, sb.ToString());
        return VerificationCsv.Load(path);
    }

    private static string Pattern(params (char Ch, int Count)[] parts) =>
        string.Concat(parts.Select(p => new string(p.Ch, p.Count)));

    private static IEnumerable<int> R(int from, int to) => Enumerable.Range(from, to - from + 1);

    [Fact]
    public void Rolls_TakesFiveAtEachEndOfEveryRollPerLane()
    {
        var lane = Pattern(('S', 1), ('L', 20), ('S', 2), ('L', 20));
        var sel = RowSelector.Select(Lanes(lane, lane), VerificationMode.Rolls, Options);

        Assert.Equal(RowSelectionKind.RollBoundaries, sel.Kind);
        Assert.Equal(R(2, 6).Concat(R(17, 21)).Concat(R(24, 28)).Concat(R(39, 43)), sel.Rows);
    }

    [Fact]
    public void Rolls_UnionsLanesThatChangeAtDifferentRows()
    {
        // lane 1: stans at row 23; lane 2: stans at row 30 (60 rows)
        var l1 = Pattern(('S', 1), ('L', 21), ('S', 1), ('L', 37));
        var l2 = Pattern(('S', 1), ('L', 28), ('S', 1), ('L', 30));
        var sel = RowSelector.Select(Lanes(l1, l2), VerificationMode.Rolls, Options);

        Assert.Equal(sel.Rows.OrderBy(x => x), sel.Rows);
        Assert.Equal(sel.Rows.Distinct().Count(), sel.Rows.Count);
        foreach (var row in new[] { 18, 22, 24, 28, 27, 29, 31, 35 })
            Assert.Contains(row, sel.Rows);
    }

    [Fact]
    public void Rolls_ShortRoll_NoDuplicates()
    {
        var lane = Pattern(('S', 1), ('L', 7), ('S', 1), ('L', 30));
        var sel = RowSelector.Select(Lanes(lane), VerificationMode.Rolls, Options);

        Assert.Equal(R(2, 8), sel.Rows.Where(r => r <= 8));
        Assert.Equal(sel.Rows.Distinct().Count(), sel.Rows.Count);
    }

    [Fact]
    public void Rolls_AddsFirstAndLastFiveLabelRowsOfJob()
    {
        // row 1 stans, rows 2..60 labels, split into two rolls by a stans row at 30
        var lane = Pattern(('S', 1), ('L', 28), ('S', 1), ('L', 30));
        var sel = RowSelector.Select(Lanes(lane), VerificationMode.Rolls, Options);

        foreach (var row in R(2, 6).Concat(R(56, 60))) Assert.Contains(row, sel.Rows);
    }

    [Fact]
    public void Rolls_NoRollStructure_FallsBackToFirstAndLastTen()
    {
        var sel = RowSelector.Select(Lanes(new string('L', 50)), VerificationMode.Rolls, Options);

        Assert.Equal(RowSelectionKind.FirstAndLast, sel.Kind);
        Assert.Equal(R(1, 10).Concat(R(41, 50)), sel.Rows);
    }

    [Fact]
    public void Rolls_FullyCoveredRowsSplitRolls()
    {
        var lane = Pattern(('S', 1), ('L', 10), ('S', 1), ('L', 28));
        var sel = RowSelector.Select(Lanes(lane, lane), VerificationMode.Rolls, Options);

        Assert.Equal(RowSelectionKind.RollBoundaries, sel.Kind);
        Assert.Equal(R(2, 6).Concat(R(7, 11)).Concat(R(13, 17)).Concat(R(36, 40)), sel.Rows);
    }

    [Fact]
    public void Fallback_EmptyBackgrounds_FirstAndLastTen()
    {
        var sel = RowSelector.Select(Lanes(new string('.', 15)), VerificationMode.Rolls, Options);

        Assert.Equal(RowSelectionKind.FirstAndLast, sel.Kind);
        Assert.Equal(R(1, 15), sel.Rows);
    }

    [Fact]
    public void Off_TakesNothing()
    {
        var sel = RowSelector.Select(Lanes(new string('L', 6)), VerificationMode.Off, Options);
        Assert.Empty(sel.Rows);
        Assert.Equal(RowSelectionKind.FirstAndLast, sel.Kind);
    }

    [Theory]
    [InlineData(VerificationMode.Quick, VerificationMode.Rolls)]
    [InlineData(VerificationMode.Full, VerificationMode.Rolls)]
    [InlineData(VerificationMode.Off, VerificationMode.Off)]
    [InlineData(VerificationMode.Rolls, VerificationMode.Rolls)]
    public void Normalize_MapsLegacyToRolls(VerificationMode input, VerificationMode expected) =>
        Assert.Equal(expected, VerificationModes.Normalize(input));
}
