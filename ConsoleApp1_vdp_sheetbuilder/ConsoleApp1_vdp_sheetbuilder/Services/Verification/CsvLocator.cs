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
    private static readonly Regex JobRx = new(@"^([A-Z]-?\d{5,6}|[A-Z]?\d{5,6})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // "VDP 15x945" is a format, not run 15
    private static readonly Regex RunRx = new(@"vdp[ _-]?(\d+)(?!\d*x)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CopySuffixRx = new(@"\s*\(\d+\)\s*(?=\.pdf$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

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
        var name = CopySuffixRx.Replace(Path.GetFileName(uploadedFileName ?? string.Empty), string.Empty);
        var jm = JobRx.Match(name);
        if (!jm.Success)
        {
            return NotFound("No job number found in the file name.");
        }
        var job = jm.Value;
        int? run = null;
        var rm = RunRx.Match(name);
        if (rm.Success) run = int.Parse(rm.Groups[1].Value);

        if (ct.IsCancellationRequested) return NotFound(Cancelled);

        var root = Path.GetFullPath(options.CermRoot);
        var folders = index.FindJobFolders(job);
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
            folders = index.FindJobFolders(job);
        }

        string Rel(string p) => Path.GetRelativePath(root, p).Replace(Path.DirectorySeparatorChar, '/');

        List<string> matches;
        try
        {
            matches = Task.Run(() =>
                    folders.SelectMany(f => CsvsIn(index.Fs, Path.Combine(root, f), run)).ToList())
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
            var m = RunRx.Match(Path.GetFileNameWithoutExtension(f));
            return m.Success ? int.Parse(m.Groups[1].Value) : null;
        }

        if (run.HasValue) return files.Where(f => RunOf(f) == run.Value).ToList();
        if (files.Count == 1) return files;
        return files.Where(f => RunOf(f) == null).ToList();
    }
}
