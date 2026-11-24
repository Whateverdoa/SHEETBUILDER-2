using System.Text;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class RollStructureTests
{
    private static readonly string[] Covering = { "stans.pdf" };

    // lanes: per lane one char per row: 'S' stans, 'L' leeg, '.' empty pdf. texts: (lane,row) -> omschrijving
    private static VerificationCsv Lanes(string[] lanes, Dictionary<(int Lane, int Row), string>? texts = null)
    {
        var rows = lanes[0].Length;
        var sb = new StringBuilder(string.Join(",",
            Enumerable.Range(1, lanes.Length).Select(k => $"Kolom_{k},pdf_{k},omschrijving_{k}")));
        sb.Append('\n');
        for (var r = 1; r <= rows; r++)
        {
            sb.Append(string.Join(",", lanes.Select((l, i) =>
            {
                var t = texts != null && texts.TryGetValue((i + 1, r), out var s) ? s : "";
                return $"V{i + 1}_{r},{(l[r - 1] == 'S' ? "stans.pdf" : l[r - 1] == 'L' ? "leeg.pdf" : "")},{t}";
            })));
            sb.Append('\n');
        }
        var path = Path.Combine(Path.GetTempPath(), $"verif-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, sb.ToString());
        return VerificationCsv.Load(path);
    }

    private static string Rep(char c, int n) => new(c, n);

    [Fact]
    public void Analyse_FindsRunsPerLane()
    {
        var s = RollStructure.Analyse(Lanes(new[] { "SLLLSSLLLL", "SLLLSSSSSS" }), Covering);

        Assert.True(s.HasRolls);
        Assert.Equal(new[] { (2, 4), (7, 10) }, s.Rolls(1).Select(r => (r.FirstRow, r.LastRow)));
        Assert.Equal(new[] { (2, 4) }, s.Rolls(2).Select(r => (r.FirstRow, r.LastRow)));
        Assert.All(s.Rolls(1), r => Assert.Equal(1, r.Lane));
    }

    [Fact]
    public void Analyse_MarksLeadInAndRunOutStrips()
    {
        var lane = "S" + Rep('L', 5) + Rep('S', 3) + Rep('L', 100) + Rep('S', 3) + Rep('L', 100) + Rep('S', 2) + Rep('L', 6);
        var rolls = RollStructure.Analyse(Lanes(new[] { lane }), Covering).Rolls(1);

        Assert.Equal(4, rolls.Count);
        Assert.Equal(new[] { true, false, false, true }, rolls.Select(r => r.IsStrip));
        Assert.Equal(new[] { 0, 1, 2, 0 }, rolls.Select(r => r.Number));
    }

    [Fact]
    public void Analyse_SingleRun_IsNotAStrip()
    {
        var rolls = RollStructure.Analyse(Lanes(new[] { "SLLL" }), Covering).Rolls(1);

        var roll = Assert.Single(rolls);
        Assert.False(roll.IsStrip);
        Assert.Equal(1, roll.Number);
    }

    [Fact]
    public void Analyse_CollectsBlockTextsAndBlockBefore()
    {
        // rows: 1 L, 2-4 L..., block 5-8 stans, roll at 9..
        var lane = "LLLL" + "SSSS" + "LLLL";
        var texts = new Dictionary<(int, int), string> { [(1, 6)] = "  Rol 2 | 1 - 4  ", [(1, 7)] = "Rol 2 | 1 - 4" };
        var s = RollStructure.Analyse(Lanes(new[] { lane }, texts), Covering);

        var roll = s.Rolls(1).Single(r => r.FirstRow == 9);
        var block = s.BlockBefore(roll);
        Assert.NotNull(block);
        Assert.Equal((5, 8), (block!.FirstRow, block.LastRow));
        Assert.Equal(new[] { (6, "Rol 2 | 1 - 4"), (7, "Rol 2 | 1 - 4") }, block.Texts);
        Assert.Null(s.BlockBefore(s.Rolls(1).First()));
    }

    [Fact]
    public void Analyse_NoCoveredRow_HasRollsFalse()
    {
        Assert.False(RollStructure.Analyse(Lanes(new[] { "LLLL" }), Covering).HasRolls);
        Assert.False(RollStructure.Analyse(Lanes(new[] { "...." }), Covering).HasRolls);
    }
}
