namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

public static class RowSelector
{
    /// <summary>
    /// Returns 1-based row numbers to verify. Rows where every lane is covered are skipped.
    /// Quick = first N + last N such rows (no duplicates); Full = all; Off = none.
    /// </summary>
    public static IReadOnlyList<int> Select(
        VerificationCsv csv, VerificationMode mode, int quickRows, IReadOnlyCollection<string> covering)
    {
        if (mode == VerificationMode.Off) return Array.Empty<int>();

        var candidates = new List<int>();
        for (var row = 1; row <= csv.RowCount; row++)
        {
            for (var lane = 1; lane <= csv.LaneCount; lane++)
            {
                if (!csv.IsCovered(row, lane, covering)) { candidates.Add(row); break; }
            }
        }

        if (mode == VerificationMode.Full) return candidates;

        var n = Math.Max(0, quickRows);
        if (candidates.Count <= 2 * n) return candidates;
        return candidates.Take(n).Concat(candidates.Skip(candidates.Count - n)).ToList();
    }
}
