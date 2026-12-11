using System.Text;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class RollTextCheckTests
{
    private static readonly string[] Covering = { "stans.pdf" };

    private const string Roll1 = "Rol 01 | 1001 - 1020 | 20 etiketten";
    private const string Roll2 = "Rol 02 | 1021 - 1040 | 20 etiketten";
    private const string Shifted2 = "Rol 02 | 1022 - 1041 | 20 etiketten";

    [Theory]
    [InlineData("Rol 001 | 51600369 - 51601352 | 984 etiketten", "51600369", "51601352")]
    [InlineData("Rulle 01 | 11880001 - 11882500 | 2500 etiketter", "11880001", "11882500")]
    [InlineData("Rol 01 | D2640001 - D2656000 | 16000 etiketten", "D2640001", "D2656000")]
    [InlineData("Rol 01 | 2761991211 – 2761993710", "2761991211", "2761993710")] // en dash, no trailing segment
    public void ParseRange_FindsAnchoredRange(string text, string from, string to)
    {
        Assert.Equal((from, to), RollTextCheck.ParseRange(text));
    }

    [Theory]
    [InlineData("Rol 73 | LEGE ROL (opvulrol) | 2500 etiketten")]
    [InlineData("Rol 01")]
    [InlineData("")]
    public void ParseRange_Unparsable_ReturnsNull(string text)
    {
        Assert.Null(RollTextCheck.ParseRange(text));
    }

    // One lane per string: 'S' stans, 'L' leeg. Values: printed rows carry the given numbers, stans rows "0".
    private sealed class LaneSpec
    {
        public string Kinds = "";
        public List<string> Values = new();
        public Dictionary<int, string> Texts = new();

        public LaneSpec Stans(int n, Dictionary<int, string>? textsAtOffset = null)
        {
            var start = Kinds.Length + 1;
            Kinds += new string('S', n);
            for (var i = 0; i < n; i++) Values.Add("0");
            if (textsAtOffset != null)
                foreach (var (offset, text) in textsAtOffset) Texts[start + offset] = text;
            return this;
        }

        public LaneSpec Labels(int from, int to)
        {
            for (var v = from; v <= to; v++) { Kinds += 'L'; Values.Add(v.ToString()); }
            return this;
        }
    }

    private static VerificationCsv Build(params LaneSpec[] lanes)
    {
        var rows = lanes[0].Kinds.Length;
        Assert.All(lanes, l => Assert.Equal(rows, l.Kinds.Length));
        var sb = new StringBuilder(string.Join(",",
            Enumerable.Range(1, lanes.Length).Select(k => $"Kolom_{k},pdf_{k},omschrijving_{k}")));
        sb.Append('\n');
        for (var r = 1; r <= rows; r++)
        {
            sb.Append(string.Join(",", lanes.Select(l =>
                $"{l.Values[r - 1]},{(l.Kinds[r - 1] == 'S' ? "stans.pdf" : "leeg.pdf")},{(l.Texts.TryGetValue(r, out var t) ? t : "")}")));
            sb.Append('\n');
        }
        var path = Path.Combine(Path.GetTempPath(), $"rolltext-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, sb.ToString());
        return VerificationCsv.Load(path);
    }

    // The real pattern, rows: 1 stans; lead-in 2–6; header 7–12 (texts 8, 9, 11, 12); roll 1 13–32;
    // block 33–36 (texts 34, 35); roll 2 37–56; trailer 57–60 (texts 59, 60); run-out 61–66.
    // leadIn / runOut: the label values of the strips (null runOut: the lane ends with the trailer).
    private static LaneSpec RealPattern(
        string headerFirst = Roll1, string headerLast = Roll2,
        string? intro2First = Roll2, string? intro2Last = Roll2,
        (int From, int To)? leadIn = null, (int From, int To)? runOut = null, bool noRunOut = false)
    {
        var block2 = new Dictionary<int, string>();
        if (intro2First != null) block2[1] = intro2First;
        if (intro2Last != null) block2[2] = intro2Last;
        var (inFrom, inTo) = leadIn ?? (1001, 1005);
        var (outFrom, outTo) = runOut ?? (1035, 1040);
        var lane = new LaneSpec()
            .Stans(1)
            .Labels(inFrom, inTo)
            .Stans(6, new() { [1] = headerFirst, [2] = headerLast, [4] = Roll1, [5] = Roll1 })
            .Labels(1001, 1020)
            .Stans(4, block2)
            .Labels(1021, 1040)
            .Stans(4, new() { [2] = Roll1, [3] = Roll2 });
        return noRunOut ? lane : lane.Labels(outFrom, outTo);
    }

    private static RollTextResult Check(VerificationCsv csv) =>
        RollTextCheck.Check(csv, RollStructure.Analyse(csv, Covering));

    [Fact]
    public void RealPattern_AllConsistent_NoProblemsNoWarnings()
    {
        var result = Check(Build(RealPattern()));

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void IntroductionShifted_BlocksWithRollMessage()
    {
        var result = Check(Build(RealPattern(intro2First: Shifted2, intro2Last: Shifted2)));

        Assert.Equal(new[] { "lane 1 roll 2: roll text says 1022 - 1041, CSV roll runs 1021 - 1040" }, result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void AlteredFirstCopyOfIntroduction_Blocks()
    {
        var result = Check(Build(RealPattern(intro2First: Shifted2)));

        Assert.Equal(new[] { "lane 1 row 34: roll text says 1022 - 1041, no roll in lane 1 runs 1022 - 1041" }, result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void HeaderTextNamingLastRoll_IsAccepted()
    {
        var result = Check(Build(RealPattern(
            headerFirst: "Eerste rol | 1001 - 1020 | 20 etiketten",
            headerLast: "Laatste rol | 1021 - 1040 | 20 etiketten")));

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void HeaderTextNamingNoRoll_Blocks()
    {
        var result = Check(Build(RealPattern(headerLast: "Laatste rol | 1021 - 1039 | 19 etiketten")));

        Assert.Equal(new[] { "lane 1 row 9: roll text says 1021 - 1039, no roll in lane 1 runs 1021 - 1039" }, result.Problems);
    }

    [Fact]
    public void RollWithoutText_Warns()
    {
        var result = Check(Build(RealPattern(intro2First: null, intro2Last: null)));

        Assert.Empty(result.Problems);
        Assert.Equal(new[] { "lane 1 roll 2 (rows 37–56): no roll text" }, result.Warnings);
    }

    [Fact]
    public void IntroductionWithoutRange_Warns()
    {
        const string noRange = "Rol 02 | ? | 20 etiketten";
        var result = Check(Build(RealPattern(intro2First: noRange, intro2Last: noRange)));

        Assert.Empty(result.Problems);
        Assert.Equal(new[] { "lane 1 roll 2 (rows 37–56): roll text \"Rol 02 | ? | 20 etiketten\" has no number range" },
            result.Warnings);
    }

    [Fact]
    public void LeadInStrip_WithoutText_NoWarning()
    {
        // Row 1 (the stans row before the lead-in strip) has no text; the strip is not a roll.
        var csv = Build(RealPattern());
        var structure = RollStructure.Analyse(csv, Covering);
        Assert.True(structure.Rolls(1)[0].IsStrip);
        Assert.Empty(structure.BlockBefore(structure.Rolls(1)[0])!.Texts);

        var result = RollTextCheck.Check(csv, structure);

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
    }

    [Fact]
    public void RunOutStrip_AfterTrailer_NotChecked()
    {
        // The trailer's last text names roll 2 (1021 - 1040); the run-out strip after it runs 1035 - 1040.
        var csv = Build(RealPattern());
        var structure = RollStructure.Analyse(csv, Covering);
        var runOut = structure.Rolls(1)[^1];
        Assert.True(runOut.IsStrip);
        Assert.Equal(Roll2, structure.BlockBefore(runOut)!.Texts[^1].Text);

        var result = RollTextCheck.Check(csv, structure);

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void FillerRollWithoutRange_AtLaneEnd_NoWarning()
    {
        const string filler = "Rol 73 | LEGE ROL (opvulrol) | 20 etiketten";
        // Lane 2 has the same rolls as lane 1 but ends in an all-stans filler roll instead of trailer + run-out.
        var lane2 = new LaneSpec()
            .Stans(1)
            .Labels(2001, 2005)
            .Stans(6, new()
            {
                [1] = "Rol 01 | 2001 - 2020 | 20 etiketten", [2] = "Rol 02 | 2021 - 2040 | 20 etiketten",
                [4] = "Rol 01 | 2001 - 2020 | 20 etiketten", [5] = "Rol 01 | 2001 - 2020 | 20 etiketten"
            })
            .Labels(2001, 2020)
            .Stans(4, new() { [1] = "Rol 02 | 2021 - 2040 | 20 etiketten", [2] = "Rol 02 | 2021 - 2040 | 20 etiketten" })
            .Labels(2021, 2040)
            .Stans(10, new() { [6] = filler, [7] = filler });

        var result = Check(Build(RealPattern(), lane2));

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    // Fix round 1, I1: strips too long for the size rule are still recognised by what surrounds them.
    [Theory]
    [InlineData(1026, 1040)] // 15-row run-out (not < half of 20)
    [InlineData(1011, 1040)] // 30-row run-out, longer than the rolls
    public void LongRunOutAfterTrailer_NoProblemsNoWarnings(int from, int to)
    {
        var result = Check(Build(RealPattern(runOut: (from, to))));

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void LongLeadIn_NoProblemsNoWarnings()
    {
        var result = Check(Build(RealPattern(leadIn: (1001, 1030))));

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void MislabelledLastRoll_NewWrongRange_StillBlocks()
    {
        const string wrong = "Rol 02 | 1041 - 1060 | 20 etiketten";
        var result = Check(Build(RealPattern(intro2First: wrong, intro2Last: wrong, noRunOut: true)));

        Assert.Equal(new[] { "lane 1 roll 2: roll text says 1041 - 1060, CSV roll runs 1021 - 1040" }, result.Problems);
    }

    [Fact]
    public void LastRollIntroducedWithEarlierRollsText_StillBlocks()
    {
        // The last roll's introduction repeats roll 1's text (a trailer-like block), but its labels are new: a roll.
        var result = Check(Build(RealPattern(intro2First: Roll1, intro2Last: Roll1, noRunOut: true)));

        Assert.Equal(new[] { "lane 1 roll 2: roll text says 1001 - 1020, CSV roll runs 1021 - 1040" }, result.Problems);
    }

    // Fix round 1, I2: lanes without roll texts get no per-roll warnings.
    [Fact]
    public void LaneWithoutStans_InCsvWithStans_NoWarning()
    {
        var lane2 = new LaneSpec().Labels(3001, 3066);

        var result = Check(Build(RealPattern(), lane2));

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void LaneWithStansButNoTexts_InCsvWithTexts_NoWarning()
    {
        var lane2 = new LaneSpec().Stans(1).Labels(2001, 2005).Stans(6).Labels(2001, 2020).Stans(4)
            .Labels(2021, 2040).Stans(4).Labels(2035, 2040);

        var result = Check(Build(RealPattern(), lane2));

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void NoRollTextsAnywhere_SingleCsvWarning()
    {
        LaneSpec Bare(int b) => new LaneSpec().Stans(1).Labels(b + 1, b + 20).Stans(3).Labels(b + 21, b + 40);

        var result = Check(Build(Bare(1000), Bare(2000), Bare(3000)));

        Assert.Empty(result.Problems);
        Assert.Equal(new[] { "CSV has no roll texts — roll texts not checked" }, result.Warnings);
    }

    // Fix round 2: a short first or last roll introduced by a parseable text is a roll, not a strip.
    // Rows: 1 S; lead-in 2-6; header 7-10; roll 1 11-50; block 51-53; roll 2 54-93; block 94-96;
    // roll 3 (12 labels) 97-108; trailer 109-111 naming rolls 1 and 3; optional run-out 112-117.
    private static LaneSpec ShortLastRoll(string intro3, bool runOut = false)
    {
        const string r1 = "Rol 01 | 1 - 40 | 40 etiketten", r3 = "Rol 03 | 81 - 92 | 12 etiketten";
        var lane = new LaneSpec()
            .Stans(1)
            .Labels(1, 5)
            .Stans(4, new() { [0] = r1, [1] = r3, [3] = r1 })
            .Labels(1, 40)
            .Stans(3, new() { [2] = "Rol 02 | 41 - 80 | 40 etiketten" })
            .Labels(41, 80)
            .Stans(3, new() { [2] = intro3 })
            .Labels(81, 92)
            .Stans(3, new() { [1] = r1, [2] = r3 });
        return runOut ? lane.Labels(87, 92) : lane;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortLastRoll_IntroducedCorrectly_NoProblemsNoWarnings(bool runOut)
    {
        var csv = Build(ShortLastRoll("Rol 03 | 81 - 92 | 12 etiketten", runOut));
        var structure = RollStructure.Analyse(csv, Covering);
        var roll3 = structure.Rolls(1).Single(r => r.FirstRow == 97);
        Assert.False(roll3.IsStrip);
        Assert.Equal(3, roll3.Number);

        var result = RollTextCheck.Check(csv, structure);

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortLastRoll_WrongRange_Blocks(bool runOut)
    {
        var result = Check(Build(ShortLastRoll("Rol 03 | 81 - 120 | 40 etiketten", runOut)));

        Assert.Equal(new[] { "lane 1 roll 3: roll text says 81 - 120, CSV roll runs 81 - 92" }, result.Problems);
        Assert.Empty(result.Warnings);
    }

    // Rows: block 1-2 (text on 2); roll 1 (12 labels) 3-14; block 15-17; roll 2 18-57; block 58-60; roll 3 61-100.
    private static LaneSpec ShortFirstRoll(string intro1) => new LaneSpec()
        .Stans(2, new() { [1] = intro1 })
        .Labels(1, 12)
        .Stans(3, new() { [2] = "Rol 02 | 13 - 52 | 40 etiketten" })
        .Labels(13, 52)
        .Stans(3, new() { [2] = "Rol 03 | 53 - 92 | 40 etiketten" })
        .Labels(53, 92);

    [Fact]
    public void ShortFirstRoll_IntroducedCorrectly_NoProblemsNoWarnings()
    {
        var csv = Build(ShortFirstRoll("Rol 01 | 1 - 12 | 12 etiketten"));
        var structure = RollStructure.Analyse(csv, Covering);
        Assert.Equal(new[] { 1, 2, 3 }, structure.Rolls(1).Select(r => r.Number));

        var result = RollTextCheck.Check(csv, structure);

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ShortFirstRoll_WrongRange_Blocks()
    {
        var result = Check(Build(ShortFirstRoll("Rol 01 | 1 - 40 | 40 etiketten")));

        Assert.Equal(new[] { "lane 1 roll 1: roll text says 1 - 40, CSV roll runs 1 - 12" }, result.Problems);
    }

    [Fact]
    public void ShortRunOutWithoutText_IsStillAStripByLength()
    {
        // No trailer text before the run-out: the size rule remains the fallback.
        var lane = new LaneSpec().Stans(1, new() { [0] = Roll1 }).Labels(1001, 1020)
            .Stans(2, new() { [1] = Roll2 }).Labels(1021, 1040).Stans(2).Labels(1035, 1040);

        var result = Check(Build(lane));

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }

    // Fix round 2, minor (a): roll-like texts without any range warn once per lane.
    private static LaneSpec WithTexts(int b, string text) => new LaneSpec()
        .Stans(1, new() { [0] = text }).Labels(b + 1, b + 20)
        .Stans(2, new() { [1] = text }).Labels(b + 21, b + 40);

    [Fact]
    public void LaneWithRollLikeTextsWithoutRange_WarnsOncePerLane()
    {
        var lane1 = new LaneSpec()
            .Stans(1, new() { [0] = "Rol 01 | 1001 - 1020 | 20 etiketten" }).Labels(1001, 1020)
            .Stans(2, new() { [1] = "Rol 02 | 1021 - 1040 | 20 etiketten" }).Labels(1021, 1040);

        var result = Check(Build(lane1, WithTexts(2000, "Rol 01 | 2001 2020 | 20 etiketten")));

        Assert.Empty(result.Problems);
        Assert.Equal(new[] { "lane 2: roll texts have no number range" }, result.Warnings);
    }

    [Fact]
    public void AllLanesRollLikeTextsWithoutRange_WarnPerLane_NotNoRollTexts()
    {
        var result = Check(Build(WithTexts(1000, "Rulle 01 / 20 etiketter"), WithTexts(2000, "Rol 02 / 20 etiketten")));

        Assert.Equal(new[] { "lane 1: roll texts have no number range", "lane 2: roll texts have no number range" },
            result.Warnings);
    }

    [Fact]
    public void LaneWithOtherTextsWithoutRange_Silent()
    {
        var result = Check(Build(RealPattern(), new LaneSpec()
            .Stans(1, new() { [0] = "proef" }).Labels(2001, 2005).Stans(6, new() { [2] = "zie order" }).Labels(2001, 2020)
            .Stans(4).Labels(2021, 2040).Stans(4).Labels(2035, 2040)));

        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void FillerOnlyLane_Silent()
    {
        const string filler = "Rol 73 | LEGE ROL (opvulrol) | 20 etiketten";
        var lane2 = new LaneSpec().Stans(1).Labels(2001, 2005).Stans(6).Labels(2001, 2020).Stans(4).Labels(2021, 2040)
            .Stans(10, new() { [6] = filler, [7] = filler });

        var result = Check(Build(RealPattern(), lane2));

        Assert.Empty(result.Warnings);
        Assert.Empty(result.Problems);
    }

    [Fact]
    public void NoRollStructure_NothingChecked()
    {
        var lane = new LaneSpec().Labels(1001, 1020);
        lane.Texts[1] = "Rol 01 | 9 - 9 | 1 etiket";
        var csv = Build(lane);

        var result = Check(csv);

        Assert.Empty(result.Problems);
        Assert.Empty(result.Warnings);
    }
}
