namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>The D1 operator message: a CSV Shadow picked itself whose content does not match the PDF.</summary>
public static class CsvChoiceMessages
{
    public const string MismatchWhat = "This PDF does not match the CSV it was most likely made from.";
    public const string MismatchWhatToDo =
        "Either the PDF was made from another CSV, or the PDF is wrong. Choose the right CSV to check again, or have prepress look at the PDF.";

    /// <summary>
    /// Three lines: what was checked, which CSV and why (path, chosenBy, VDP number, words shared with the PDF name,
    /// and the sample evidence), and what to do. <paramref name="pdfFileName"/> gives the shared words; without it
    /// they read "none".
    /// </summary>
    public static string Mismatch(CsvChoice choice, ContentSample picked, string? pdfFileName = null)
    {
        var path = picked.CsvPath;
        var (csvRun, csvTokens) = CsvNameTokens.ParseCsv(Path.GetFileName(path));
        var run = choice.Candidates.FirstOrDefault(c => c.Path == path)?.Run ?? csvRun;
        var pdfTokens = pdfFileName is null ? null : CsvNameTokens.Parse(pdfFileName)?.Tokens;
        var shared = pdfTokens is null
            ? new List<string>()
            : csvTokens.Where(t => pdfTokens.Contains(t, StringComparer.OrdinalIgnoreCase)).Distinct().ToList();
        var pages = picked.PagesSampled.Count > 0 ? picked.PagesSampled : picked.PagesMatched;

        var why = $"Picked: {path} ({choice.ChosenBy}; VDP {run?.ToString() ?? "none"}, " +
                  $"shared words {(shared.Count > 0 ? string.Join(", ", shared) : "none")}). " +
                  $"{picked.Matched} of {picked.Sampled} sampled values from {Pages(pages)} found in this CSV.";
        return string.Join('\n', MismatchWhat, why, MismatchWhatToDo);
    }

    private static string Pages(IReadOnlyList<int> pages) => pages.Count switch
    {
        0 => "no pages",
        1 => $"page {pages[0]}",
        _ => $"pages {string.Join(", ", pages.Take(pages.Count - 1))} and {pages[^1]}",
    };
}
