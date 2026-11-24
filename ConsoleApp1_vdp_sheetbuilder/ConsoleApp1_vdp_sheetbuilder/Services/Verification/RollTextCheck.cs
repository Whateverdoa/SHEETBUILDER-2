using System.Text.RegularExpressions;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>Roll-text findings: Problems block the job, Warnings only warn.</summary>
public sealed record RollTextResult(IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings)
{
    public static readonly RollTextResult None = new(Array.Empty<string>(), Array.Empty<string>());
}

/// <summary>
/// Checks the roll texts (omschrijving_k) in the stans blocks against the production rolls of their lane. Pure CSV
/// logic, run in Rolls mode when the CSV has roll structure.
/// R1: the last text of the block just before a non-strip run introduces it; its range must equal the run's first
/// and last Kolom_k (else Blocked). R2: a non-strip run without text, or whose text has no range, is a warning.
/// R3: every other parseable text in the lane must name some run of the lane (first and last Kolom_k), else
/// Blocked; texts identical to a text R1 evaluated in the lane are skipped (R1 already judged that text, so a
/// wrong duplicated introduction is reported once). Strips and unparsable texts with no roll after them (filler
/// rolls) are neither checked nor warned about. A lane without any parseable roll text is skipped, with one
/// warning "lane k: roll texts have no number range" when texts that look like roll texts introduce its rolls;
/// when no lane has a parseable text and none warned that way, the result is the single warning
/// <see cref="NoRollTexts"/>.
/// </summary>
public static class RollTextCheck
{
    /// <summary>
    /// The one warning for a CSV with roll structure in which no lane has a parseable roll text and no lane has
    /// roll-like texts without a range (those warn per lane instead).
    /// </summary>
    public const string NoRollTexts = "CSV has no roll texts — roll texts not checked";

    private static readonly Regex Range = new(
        @"(?:^|\|)\s*(?<from>[A-Za-z0-9]+)\s*[-–]\s*(?<to>[A-Za-z0-9]+)\s*(?:\||$)",
        RegexOptions.CultureInvariant);

    /// <summary>The first "|"-delimited "A - B" (hyphen or en dash) segment of a roll text, or null.</summary>
    public static (string From, string To)? ParseRange(string text)
    {
        var m = Range.Match(text ?? "");
        return m.Success ? (m.Groups["from"].Value, m.Groups["to"].Value) : null;
    }

    private static bool LooksLikeRollText(string text) =>
        text.Contains('|') ||
        text.StartsWith("Rol", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("Rulle", StringComparison.OrdinalIgnoreCase);

    public static RollTextResult Check(VerificationCsv csv, RollStructure rolls)
    {
        if (!rolls.HasRolls) return RollTextResult.None;

        bool UsesRollTexts(int lane) =>
            rolls.Blocks(lane).SelectMany(b => b.Texts).Any(t => ParseRange(t.Text) is not null);

        // A lane without parseable roll texts whose rolls are introduced by texts that look like roll texts:
        // its texts lost their number range. Filler texts after the last roll introduce nothing.
        bool HasRangelessRollTexts(int lane) =>
            rolls.Rolls(lane).Where(r => !r.IsStrip).Select(rolls.BlockBefore)
                .Any(b => b is not null && b.Texts.Any(t => LooksLikeRollText(t.Text)));

        var rangeless = Enumerable.Range(1, csv.LaneCount)
            .Where(k => !UsesRollTexts(k) && HasRangelessRollTexts(k))
            .Select(k => $"lane {k}: roll texts have no number range").ToList();
        if (!Enumerable.Range(1, csv.LaneCount).Any(UsesRollTexts))
            return new RollTextResult(Array.Empty<string>(), rangeless.Count > 0 ? rangeless : new[] { NoRollTexts });

        var problems = new List<string>();
        var warnings = new List<string>(rangeless);
        for (var lane = 1; lane <= csv.LaneCount; lane++)
        {
            // A lane without any parseable roll text is not checked (it may have warned above).
            if (!UsesRollTexts(lane)) continue;
            var runs = rolls.Rolls(lane);
            var laneProblems = new List<(int Row, string Message)>();
            var evaluated = new HashSet<string>(StringComparer.Ordinal);

            (string First, string Last) RangeOf(ProductionRoll run) =>
                (csv.Value(run.FirstRow, lane).Trim(), csv.Value(run.LastRow, lane).Trim());

            // R1 + R2
            foreach (var run in runs.Where(r => !r.IsStrip))
            {
                var where = $"lane {lane} roll {run.Number} (rows {run.FirstRow}–{run.LastRow})";
                var block = rolls.BlockBefore(run);
                if (block is null || block.Texts.Count == 0)
                {
                    warnings.Add($"{where}: no roll text");
                    continue;
                }

                var (row, text) = block.Texts[^1];
                evaluated.Add(text);
                if (ParseRange(text) is not { } range)
                {
                    warnings.Add($"{where}: roll text \"{text}\" has no number range");
                    continue;
                }

                var (first, last) = RangeOf(run);
                if (range.From != first || range.To != last)
                    laneProblems.Add((row,
                        $"lane {lane} roll {run.Number}: roll text says {range.From} - {range.To}, CSV roll runs {first} - {last}"));
            }

            // R3
            var ranges = runs.Select(RangeOf).ToHashSet();
            foreach (var (row, text) in rolls.Blocks(lane).SelectMany(b => b.Texts))
            {
                if (evaluated.Contains(text) || ParseRange(text) is not { } range) continue;
                if (!ranges.Contains((range.From, range.To)))
                    laneProblems.Add((row,
                        $"lane {lane} row {row}: roll text says {range.From} - {range.To}, no roll in lane {lane} runs {range.From} - {range.To}"));
            }

            problems.AddRange(laneProblems.OrderBy(p => p.Row).Select(p => p.Message));
        }

        return new RollTextResult(problems, warnings);
    }
}
