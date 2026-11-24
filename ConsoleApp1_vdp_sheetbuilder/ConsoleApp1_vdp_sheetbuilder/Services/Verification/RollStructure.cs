namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>A production roll: maximal run of uncovered rows in one lane. Number is 1-based among non-strip runs, 0 for strips.</summary>
public sealed record ProductionRoll(int Lane, int Number, int FirstRow, int LastRow, bool IsStrip);

/// <summary>A maximal run of covered (stans) rows in one lane with its non-empty, trimmed roll texts.</summary>
public sealed record StansBlock(int Lane, int FirstRow, int LastRow, IReadOnlyList<(int Row, string Text)> Texts);

/// <summary>Roll structure of a CSV, computed per lane (lanes need not change together).</summary>
public sealed class RollStructure
{
    private readonly Dictionary<int, List<ProductionRoll>> _rolls;
    private readonly Dictionary<int, List<StansBlock>> _blocks;

    private RollStructure(bool hasRolls, Dictionary<int, List<ProductionRoll>> rolls, Dictionary<int, List<StansBlock>> blocks)
    {
        HasRolls = hasRolls;
        _rolls = rolls;
        _blocks = blocks;
    }

    /// <summary>True when at least one row in any lane has a covering background.</summary>
    public bool HasRolls { get; }

    public IReadOnlyList<ProductionRoll> Rolls(int lane) =>
        _rolls.TryGetValue(lane, out var l) ? l : Array.Empty<ProductionRoll>();

    public IReadOnlyList<StansBlock> Blocks(int lane) =>
        _blocks.TryGetValue(lane, out var l) ? l : Array.Empty<StansBlock>();

    /// <summary>The stans block directly before the roll in its lane, or null.</summary>
    public StansBlock? BlockBefore(ProductionRoll roll) =>
        Blocks(roll.Lane).FirstOrDefault(b => b.LastRow == roll.FirstRow - 1);

    public static RollStructure Analyse(VerificationCsv csv, IReadOnlyCollection<string> covering)
    {
        var rolls = new Dictionary<int, List<ProductionRoll>>();
        var blocks = new Dictionary<int, List<StansBlock>>();
        var any = false;

        for (var lane = 1; lane <= csv.LaneCount; lane++)
        {
            var runs = new List<(int First, int Last)>();
            var laneBlocks = new List<StansBlock>();
            var row = 1;
            while (row <= csv.RowCount)
            {
                var covered = csv.IsCovered(row, lane, covering);
                var first = row;
                while (row + 1 <= csv.RowCount && csv.IsCovered(row + 1, lane, covering) == covered) row++;
                if (covered)
                {
                    any = true;
                    var texts = new List<(int, string)>();
                    for (var r = first; r <= row; r++)
                    {
                        var t = csv.Description(r, lane).Trim();
                        if (t.Length > 0) texts.Add((r, t));
                    }
                    laneBlocks.Add(new StansBlock(lane, first, row, texts));
                }
                else runs.Add((first, row));
                row++;
            }

            var longest = runs.Count == 0 ? 0 : runs.Max(r => r.Last - r.First + 1);
            bool IsStrip(int i) =>
                runs.Count >= 2 && (i == 0 || i == runs.Count - 1) &&
                (runs[i].Last - runs[i].First + 1) * 2 < longest;

            var laneRolls = new List<ProductionRoll>();
            var number = 0;
            for (var i = 0; i < runs.Count; i++)
            {
                var strip = IsStrip(i);
                laneRolls.Add(new ProductionRoll(lane, strip ? 0 : ++number, runs[i].First, runs[i].Last, strip));
            }
            rolls[lane] = laneRolls;
            blocks[lane] = laneBlocks;
        }

        return new RollStructure(any, rolls, blocks);
    }
}
