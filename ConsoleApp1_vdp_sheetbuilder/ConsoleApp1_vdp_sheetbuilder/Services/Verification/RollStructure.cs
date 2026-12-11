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
            // A first or last run is a strip when it looks like a lead-in or run-out, or, as a fallback for runs
            // that no roll text introduces, when it is shorter than half the lane's longest run. A short run that a
            // roll text introduces (a partial last roll) is a roll and gets its roll text checked.
            bool IsStrip(int i) =>
                runs.Count >= 2 && (i == 0 || i == runs.Count - 1) &&
                (((runs[i].Last - runs[i].First + 1) * 2 < longest && !IsIntroduced(i)) ||
                 (i == 0 && IsLeadIn(csv, lane, runs, laneBlocks)) ||
                 (i == runs.Count - 1 && IsRunOut(csv, lane, runs, laneBlocks)));

            // First run: any text before it introduces it. Last run: only a parseable range does (a trailer
            // without ranges is no introduction).
            bool IsIntroduced(int i)
            {
                var before = laneBlocks.FirstOrDefault(b => b.LastRow == runs[i].First - 1);
                if (before is null) return false;
                return i == 0
                    ? before.Texts.Count > 0
                    : before.Texts.Any(t => RollTextCheck.ParseRange(t.Text) is not null);
            }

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

    /// <summary>
    /// The last run is a run-out (whatever its length) when the block before it has roll texts that all name
    /// earlier runs of the lane (a job trailer) and its first and last labels repeat labels of earlier runs.
    /// A last roll with new labels stays a roll even when its text wrongly repeats an earlier roll's text.
    /// </summary>
    private static bool IsRunOut(VerificationCsv csv, int lane, List<(int First, int Last)> runs, List<StansBlock> blocks)
    {
        var run = runs[^1];
        var before = blocks.FirstOrDefault(b => b.LastRow == run.First - 1);
        var named = before?.Texts.Select(t => RollTextCheck.ParseRange(t.Text)).Where(r => r is not null)
            .Select(r => r!.Value).ToList();
        if (named is null || named.Count == 0) return false;

        var earlier = runs.Take(runs.Count - 1).ToList();
        var ranges = earlier.Select(r => (csv.Value(r.First, lane).Trim(), csv.Value(r.Last, lane).Trim())).ToHashSet();
        return named.All(ranges.Contains) && RepeatsLabels(csv, lane, run, earlier);
    }

    /// <summary>
    /// The first run is a lead-in (whatever its length) when nothing before it carries a roll text, the block
    /// after it has a roll text naming a later run (a job header), and its first and last labels repeat labels
    /// of later runs.
    /// </summary>
    private static bool IsLeadIn(VerificationCsv csv, int lane, List<(int First, int Last)> runs, List<StansBlock> blocks)
    {
        var run = runs[0];
        var before = blocks.FirstOrDefault(b => b.LastRow == run.First - 1);
        if (before is not null && before.Texts.Count > 0) return false;
        var after = blocks.FirstOrDefault(b => b.FirstRow == run.Last + 1);
        if (after is null) return false;

        var later = runs.Skip(1).ToList();
        var ranges = later.Select(r => (csv.Value(r.First, lane).Trim(), csv.Value(r.Last, lane).Trim())).ToHashSet();
        var namesLater = after.Texts.Any(t => RollTextCheck.ParseRange(t.Text) is { } r && ranges.Contains(r));
        return namesLater && RepeatsLabels(csv, lane, run, later);
    }

    private static bool RepeatsLabels(VerificationCsv csv, int lane, (int First, int Last) run, List<(int First, int Last)> others)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in others)
            for (var row = o.First; row <= o.Last; row++) values.Add(csv.Value(row, lane).Trim());
        return values.Contains(csv.Value(run.First, lane).Trim()) && values.Contains(csv.Value(run.Last, lane).Trim());
    }
}
