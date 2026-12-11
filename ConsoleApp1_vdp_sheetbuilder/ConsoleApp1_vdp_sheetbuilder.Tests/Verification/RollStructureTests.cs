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

    // Fix round 1, I1. Lane: row 1 stans; lead-in; header; roll 1 (1001-1020); block; roll 2 (1021-1040);
    // trailer naming rolls 1 and 2; run-out. Values: printed rows carry the given numbers, stans rows "0".
    private static VerificationCsv Shaped((int From, int To) leadIn, (int From, int To)? runOut,
        string roll2Intro = "Rol 02 | 1021 - 1040 | 20 etiketten")
    {
        const string roll1 = "Rol 01 | 1001 - 1020 | 20 etiketten", roll2 = "Rol 02 | 1021 - 1040 | 20 etiketten";
        var kinds = new StringBuilder();
        var values = new List<string>();
        var texts = new Dictionary<int, string>();
        void Stans(int n, params (int Offset, string Text)[] t)
        {
            var start = kinds.Length + 1;
            kinds.Append('S', n);
            for (var i = 0; i < n; i++) values.Add("0");
            foreach (var (o, x) in t) texts[start + o] = x;
        }
        void Labels(int from, int to)
        {
            for (var v = from; v <= to; v++) { kinds.Append('L'); values.Add(v.ToString()); }
        }
        Stans(1);
        Labels(leadIn.From, leadIn.To);
        Stans(4, (1, roll1), (2, roll2), (3, roll1));
        Labels(1001, 1020);
        Stans(3, (2, roll2Intro));
        Labels(1021, 1040);
        Stans(3, (1, roll1), (2, roll2));
        if (runOut is { } r) Labels(r.From, r.To);

        var sb = new StringBuilder("Kolom_1,pdf_1,omschrijving_1\n");
        for (var row = 1; row <= kinds.Length; row++)
            sb.Append($"{values[row - 1]},{(kinds[row - 1] == 'S' ? "stans.pdf" : "leeg.pdf")},{texts.GetValueOrDefault(row, "")}\n");
        var path = Path.Combine(Path.GetTempPath(), $"verif-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, sb.ToString());
        return VerificationCsv.Load(path);
    }

    [Theory]
    [InlineData(1026, 1040)] // 15 rows: too long for the size rule (rolls of 20)
    [InlineData(1011, 1040)] // 30 rows: longer than the rolls
    public void Analyse_RunOutAfterTrailer_IsStrip(int from, int to)
    {
        var rolls = RollStructure.Analyse(Shaped((1001, 1005), (from, to)), Covering).Rolls(1);

        Assert.Equal(new[] { true, false, false, true }, rolls.Select(r => r.IsStrip));
        Assert.Equal(new[] { 0, 1, 2, 0 }, rolls.Select(r => r.Number));
    }

    [Fact]
    public void Analyse_LongLeadInBeforeHeader_IsStrip()
    {
        var rolls = RollStructure.Analyse(Shaped((1001, 1030), (1035, 1040)), Covering).Rolls(1);

        Assert.Equal(new[] { true, false, false, true }, rolls.Select(r => r.IsStrip));
        Assert.Equal(new[] { 0, 1, 2, 0 }, rolls.Select(r => r.Number));
    }

    [Fact]
    public void Analyse_LastRollWithNewLabels_IsARoll_EvenIfItsTextNamesAnEarlierRoll()
    {
        var rolls = RollStructure.Analyse(Shaped((1001, 1005), null, roll2Intro: "Rol 01 | 1001 - 1020 | 20 etiketten"),
            Covering).Rolls(1);

        Assert.Equal(new[] { true, false, false }, rolls.Select(r => r.IsStrip));
    }

    [Fact]
    public void Analyse_ShortFirstAndLastRunsIntroducedByRangeTexts_AreRolls()
    {
        // block 1 (text), 12-row roll, block, 40-row roll, block (text), 12-row roll: no strips.
        var lane = "S" + Rep('L', 12) + "SS" + Rep('L', 40) + "SS" + Rep('L', 12);
        var texts = new Dictionary<(int, int), string>
        {
            // Any parseable range introduces a run here (whether it is right is RollTextCheck's business).
            [(1, 1)] = "Rol 1 | 2 - 13", [(1, 15)] = "Rol 2 | 16 - 55", [(1, 57)] = "Rol 3 | 58 - 69"
        };
        var rolls = RollStructure.Analyse(Lanes(new[] { lane }, texts), Covering).Rolls(1);

        Assert.Equal(new[] { false, false, false }, rolls.Select(r => r.IsStrip));
        Assert.Equal(new[] { 1, 2, 3 }, rolls.Select(r => r.Number));
    }

    [Fact]
    public void Analyse_ShortFirstRunAfterUnparsableText_IsARoll()
    {
        // First run: only "no block or no text before" falls back to the size rule.
        var lane = "S" + Rep('L', 12) + "SS" + Rep('L', 40);
        var texts = new Dictionary<(int, int), string> { [(1, 1)] = "Rol 1 | ? | 12 etiketten" };
        var rolls = RollStructure.Analyse(Lanes(new[] { lane }, texts), Covering).Rolls(1);

        Assert.False(rolls[0].IsStrip);
    }
}
