using System.Text.RegularExpressions;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

public record CsvLookupResult(string Status, string? CsvPath, IReadOnlyList<string> Candidates, string? NearestFolder, string Message);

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
        try
        {
            matches = Task.Run(() =>
                {
                    // R1's extra listings get a shared slice of the lookup budget; the rest is left for the csv listings
                    var r1Budget = TimeSpan.FromSeconds(Math.Max(1, options.LookupTimeoutSeconds) * 0.4);
                    var picked = PickFolders(index.Fs, root, folders, pdf, out _, r1Budget);
                    var ignore = (options.CsvIgnoreWords ?? Array.Empty<string>()).Where(w => !string.IsNullOrWhiteSpace(w)).ToArray();
                    return picked.SelectMany(f => DropIgnored(CsvsIn(index.Fs, Path.Combine(root, f), run), ignore)).ToList();
                })
                .WaitAsync(TimeSpan.FromSeconds(Math.Max(1, options.LookupTimeoutSeconds)), ct)
                .GetAwaiter().GetResult();
        }
        catch (TimeoutException) { return NotFound(TimedOut); }
        catch (OperationCanceledException) { return NotFound(Cancelled); }

        if (matches.Count == 1)
        {
            return new CsvLookupResult("found", matches[0], new[] { Rel(matches[0]) }, null, "CSV found.");
        }
        if (matches.Count > 1)
        {
            return new CsvLookupResult("ambiguous", null, matches.Select(Rel).ToList(), null,
                "Several CSVs match; pick one.");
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

    private static List<string> CsvsIn(CermFs fs, string jobDir, int? run)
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

        int? RunOf(string f)
        {
            return CsvNameTokens.ParseCsv(Path.GetFileName(f)).Run;
        }

        if (run.HasValue) return files.Where(f => RunOf(f) == run.Value).ToList();
        if (files.Count == 1) return files;
        return files.Where(f => RunOf(f) == null).ToList();
    }
}
