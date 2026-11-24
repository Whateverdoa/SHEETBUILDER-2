namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum RowSelectionKind { RollBoundaries, FirstAndLast }

/// <summary>Rows to verify (1-based, ascending, no duplicates) and which selection produced them.</summary>
public sealed record RowSelection(IReadOnlyList<int> Rows, RowSelectionKind Kind);

public static class RowSelector
{
    /// <summary>
    /// Rolls (also for legacy Quick/Full): per lane the first and last RollBoundaryRows rows of every production
    /// roll, plus the first and last RollBoundaryRows label rows of the job. Without roll structure: first and
    /// last FallbackRows rows that have an uncovered lane. Off: nothing.
    /// </summary>
    public static RowSelection Select(VerificationCsv csv, VerificationMode mode, VerificationOptions options)
    {
        if (VerificationModes.Normalize(mode) == VerificationMode.Off)
            return new RowSelection(Array.Empty<int>(), RowSelectionKind.FirstAndLast);

        var covering = options.CoveringBackgrounds;
        var candidates = new List<int>();
        for (var row = 1; row <= csv.RowCount; row++)
        {
            for (var lane = 1; lane <= csv.LaneCount; lane++)
            {
                if (!csv.IsCovered(row, lane, covering)) { candidates.Add(row); break; }
            }
        }

        var structure = RollStructure.Analyse(csv, covering);
        if (!structure.HasRolls)
        {
            var f = Math.Max(0, options.FallbackRows);
            var rows = candidates.Count <= 2 * f
                ? candidates
                : candidates.Take(f).Concat(candidates.Skip(candidates.Count - f)).ToList();
            return new RowSelection(rows, RowSelectionKind.FirstAndLast);
        }

        var n = Math.Max(0, options.RollBoundaryRows);
        var selected = new SortedSet<int>();
        foreach (var r in candidates.Take(n)) selected.Add(r);
        foreach (var r in candidates.Skip(Math.Max(0, candidates.Count - n))) selected.Add(r);
        for (var lane = 1; lane <= csv.LaneCount; lane++)
        {
            foreach (var roll in structure.Rolls(lane))
            {
                var len = roll.LastRow - roll.FirstRow + 1;
                for (var i = 0; i < Math.Min(n, len); i++)
                {
                    selected.Add(roll.FirstRow + i);
                    selected.Add(roll.LastRow - i);
                }
            }
        }
        return new RowSelection(selected.ToList(), RowSelectionKind.RollBoundaries);
    }
}
