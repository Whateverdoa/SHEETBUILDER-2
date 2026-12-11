using System.Text.RegularExpressions;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>A possible CSV with its R3 name score. <c>Path</c> is relative to the Cerm root, with '/' separators.</summary>
public sealed record CsvCandidate(string Path, int Score, int? Run);

public record CsvLookupResult(string Status, string? CsvPath, IReadOnlyList<string> Candidates, string? NearestFolder, string Message)
{
    /// <summary>
    /// The possible CSVs, best first (same order as <see cref="Candidates"/> when ambiguous). When found, the pick
    /// comes first, followed by the other possible CSVs (<see cref="Candidates"/> then holds only the pick).
    /// </summary>
    public IReadOnlyList<CsvCandidate> Scored { get; init; } = [];

    /// <summary>"folder" or "name" when a CSV was found.</summary>
    public string? ChosenBy { get; init; }
}

/// <summary>
/// Finds the CSV a VDP PDF was made from: &lt;root&gt;/&lt;customer&gt;/&lt;format&gt;/&lt;job folder&gt;/csv/*.csv.
/// Job folders come from a cached <see cref="CermJobIndex"/>; only &lt;job folder&gt;/csv/ is listed live.
/// Every share access on the request path sits behind a timed wait, so Locate never hangs on the mount.
/// </summary>
public static class CsvLocator
{
    private const string TimedOut = "Lookup timed out; browse Cerm to pick the CSV.";
    private const string Cancelled = "Lookup cancelled.";

    private static CsvLookupResult NotFound(string msg, string? nearest = null)
        => new("not-found", null, Array.Empty<string>(), nearest, msg);

    /// <summary>Uncached convenience overload: builds a throw-away index (a full scan) per call.</summary>
    /// <summary>True when the lookup failed because Cerm could not be reached in time (worth retrying later).</summary>
    public static bool IsUnavailable(CsvLookupResult result) =>
        result.Status == "not-found" && (result.Message == TimedOut || result.Message.StartsWith("Cerm folder not available", StringComparison.Ordinal));

    public static CsvLookupResult Locate(string uploadedFileName, VerificationOptions options, CancellationToken ct)
        => Locate(uploadedFileName, options, new CermJobIndex(options), ct);

    public static CsvLookupResult Locate(string uploadedFileName, VerificationOptions options, CermJobIndex index, CancellationToken ct)
    {
        var pdf = CsvNameTokens.Parse(uploadedFileName ?? string.Empty);
        if (pdf == null)
        {
            return NotFound("No job number found in the file name.");
        }
        var job = pdf.Job;
        var run = pdf.Run;

        if (ct.IsCancellationRequested) return NotFound(Cancelled);

        var root = Path.GetFullPath(options.CermRoot);
        List<string> FindFolders() => pdf.JobVariants.SelectMany(index.FindJobFolders).Distinct().ToList();
        var folders = FindFolders();
        if (folders.Count == 0)
        {
            // never built, or the job is newer than the index: refresh (shared) and look again
            try
            {
                index.RefreshAsync(ct)
                    .WaitAsync(TimeSpan.FromSeconds(Math.Max(1, options.IndexRefreshWaitSeconds)), ct)
                    .GetAwaiter().GetResult();
            }
            catch (TimeoutException) { return NotFound(TimedOut); }
            catch (OperationCanceledException) { return NotFound(Cancelled); }
            if (index.RootAvailable == false)
            {
                return NotFound($"Cerm folder not available: {options.CermRoot}");
            }
            folders = FindFolders();
        }

        string Rel(string p) => Path.GetRelativePath(root, p).Replace(Path.DirectorySeparatorChar, '/');

        List<string> matches;
        var byLocation = false;
        try
        {
            matches = Task.Run(() =>
                {
                    // R1's extra listings get a shared slice of the lookup budget; the rest is left for the csv listings
                    var r1Budget = TimeSpan.FromSeconds(Math.Max(1, options.LookupTimeoutSeconds) * 0.4);
                    var picked = PickFolders(index.Fs, root, folders, pdf, out var located, r1Budget);
                    byLocation = located;
                    var ignore = (options.CsvIgnoreWords ?? Array.Empty<string>()).Where(w => !string.IsNullOrWhiteSpace(w)).ToArray();
                    return picked.SelectMany(f => DropIgnored(CsvsIn(index.Fs, Path.Combine(root, f)), ignore)).ToList();
                })
                .WaitAsync(TimeSpan.FromSeconds(Math.Max(1, options.LookupTimeoutSeconds)), ct)
                .GetAwaiter().GetResult();
        }
        catch (TimeoutException) { return NotFound(TimedOut); }
        catch (OperationCanceledException) { return NotFound(Cancelled); }

        if (matches.Count > 0)
        {
            var scored = Score(pdf, matches.Select(m => (Path: m, Rel: Rel(m)))).ToList();
            var best = scored[0];
            var runConflict = pdf.Run is { } pr && best.Run is { } br && pr != br;
            if (!runConflict && (scored.Count == 1 || best.Score - scored[1].Score >= 2))
            {
                var chosenBy = matches.Count == 1 && byLocation ? "folder" : "name";
                return new CsvLookupResult("found", best.Full, new[] { best.Rel }, null, "CSV found.")
                {
                    // the pick first, then the other possible CSVs: R4 may confirm a sibling, and D1 lists them
                    Scored = scored.Take(1).Concat(scored.Skip(1).Where(c => c.Possible))
                        .Select(c => new CsvCandidate(c.Rel, c.Score, c.Run)).ToList(),
                    ChosenBy = chosenBy,
                };
            }

            var possible = scored.Where(c => c.Possible).ToList();
            if (possible.Count > 0)
            {
                return new CsvLookupResult("ambiguous", null, possible.Select(c => c.Rel).ToList(), null,
                    possible.Count == 1
                        ? "One possible CSV, but its VDP number differs; it needs a content check."
                        : "Several CSVs match; pick one.")
                {
                    Scored = possible.Select(c => new CsvCandidate(c.Rel, c.Score, c.Run)).ToList(),
                };
            }
        }
        return NotFound(folders.Count > 0
            ? "Job folder found but no matching CSV in its csv folder."
            : $"No job folder starting with {job} found on Cerm.",
            folders.Count > 0 ? folders[0] : null);
    }

    private static readonly Regex WordSplitRx = new(@"[ _\-+.]+", RegexOptions.Compiled);
    private static readonly Regex SixDigitRx = new(@"^\d{6}$", RegexOptions.Compiled);

    /// <summary>
    /// Narrows several job folders to the one(s) the PDF belongs to: first those whose listing holds the PDF itself
    /// (<paramref name="byLocation"/> = true), else those whose name contains a 6-digit token of the PDF name, else all.
    /// A step that would leave nothing is skipped; a listing that fails, or does not answer within the shared
    /// <paramref name="budget"/> (unbounded when null), gives no signal for that folder.
    /// </summary>
    internal static IReadOnlyList<string> PickFolders(CermFs fs, string root, IReadOnlyList<string> folders, PdfName name, out bool byLocation, TimeSpan? budget = null)
    {
        byLocation = false;
        if (folders.Count <= 1) return folders;

        var wanted = new[] { name.BaseName + "-vdp", name.BaseName };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool Holds(string folder)
        {
            try
            {
                bool List() => fs.Files(Path.Combine(root, folder)).Any(f =>
                    wanted.Contains(Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase));
                if (budget is not { } b) return List();
                var left = b - clock.Elapsed;
                if (left <= TimeSpan.Zero) return false;
                return Task.Run(List).WaitAsync(left).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                return false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        var byFile = folders.Where(Holds).ToList();
        if (byFile.Count > 0)
        {
            byLocation = true;
            return byFile;
        }

        var orderNumbers = name.Tokens.Where(t => SixDigitRx.IsMatch(t)).ToList();
        if (orderNumbers.Count > 0)
        {
            var byNumber = folders.Where(f =>
                orderNumbers.Any(n => Path.GetFileName(f).Contains(n, StringComparison.OrdinalIgnoreCase))).ToList();
            if (byNumber.Count > 0) return byNumber;
        }
        return folders;
    }

    /// <summary>Drops CSVs with an ignore word (e.g. "proef") as a whole token in the file name; never drops all of them.</summary>
    internal static IReadOnlyList<string> DropIgnored(IReadOnlyList<string> csvs, IReadOnlyCollection<string> ignoreWords)
    {
        if (csvs.Count == 0 || ignoreWords.Count == 0) return csvs;
        var kept = csvs.Where(c => !WordSplitRx.Split(Path.GetFileNameWithoutExtension(c))
            .Any(t => ignoreWords.Contains(t, StringComparer.OrdinalIgnoreCase))).ToList();
        return kept.Count > 0 ? kept : csvs;
    }

    private sealed record ScoredCsv(string Full, string Rel, int Score, int? Run, bool Possible);

    /// <summary>
    /// R3: scores each CSV against the PDF name, best first. VDP number equal +3, different -3; each shared distinctive token +2,
    /// each distinctive CSV token missing from the PDF -1. A token every candidate has is not distinctive (unless there is only one candidate).
    /// A candidate is possible unless its run differs and it shares no distinctive token (a run mismatch alone scores -3; sharing a token lifts it above that).
    /// Name-only penalties never rule a candidate out: A06616's combi CSV scores -3 on tokens alone and must still be offered.
    /// </summary>
    private static IEnumerable<ScoredCsv> Score(PdfName pdf, IEnumerable<(string Path, string Rel)> csvs)
    {
        var parsed = csvs.Select(c =>
        {
            var (run, tokens) = CsvNameTokens.ParseCsv(Path.GetFileName(c.Path));
            return (c.Path, c.Rel, Run: run, Tokens: tokens.ToHashSet());
        }).ToList();
        var pdfTokens = pdf.Tokens.ToHashSet();
        bool Distinctive(string t) => parsed.Count == 1 || !parsed.All(p => p.Tokens.Contains(t));

        var result = parsed.Select(p =>
        {
            var runDiffers = pdf.Run is { } x && p.Run is { } y && x != y;
            var runScore = pdf.Run is { } a && p.Run is { } b ? (a == b ? 3 : -3) : 0;
            var shared = p.Tokens.Count(t => pdfTokens.Contains(t) && Distinctive(t));
            var missing = p.Tokens.Count(t => !pdfTokens.Contains(t) && Distinctive(t));
            var score = runScore + 2 * shared - missing;
            return new ScoredCsv(p.Path, p.Rel, score, p.Run, runDiffers ? shared > 0 : true);
        });
        return result.OrderByDescending(c => c.Score).ThenBy(c => c.Rel, StringComparer.Ordinal);
    }

    private static List<string> CsvsIn(CermFs fs, string jobDir)
    {
        List<string> files;
        try
        {
            var csvDir = fs.Dirs(jobDir)
                .FirstOrDefault(d => string.Equals(Path.GetFileName(d), "csv", StringComparison.OrdinalIgnoreCase));
            if (csvDir == null) return new List<string>();
            files = fs.Files(csvDir)
                .Where(f => f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new List<string>();
        }

        return files;
    }
}
