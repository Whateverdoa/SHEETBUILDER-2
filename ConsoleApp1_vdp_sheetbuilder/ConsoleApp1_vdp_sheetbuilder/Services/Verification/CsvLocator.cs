using System.Text.RegularExpressions;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

public record CsvLookupResult(string Status, string? CsvPath, IReadOnlyList<string> Candidates, string? NearestFolder, string Message);

/// <summary>
/// Finds the CSV a VDP PDF was made from: &lt;root&gt;/&lt;customer&gt;/&lt;format&gt;/&lt;job folder&gt;/csv/*.csv.
/// Only directories are enumerated (the share is a network mount) and the token is honoured between listings.
/// </summary>
public static class CsvLocator
{
    private static readonly Regex JobRx = new(@"^([A-Z]-?\d{5,6}|[A-Z]?\d{5,6})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // "VDP 15x945" is a format, not run 15
    private static readonly Regex RunRx = new(@"vdp[ _-]?(\d+)(?!\d*x)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CopySuffixRx = new(@"\s*\(\d+\)\s*(?=\.pdf$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static CsvLookupResult NotFound(string msg, string? nearest = null)
        => new("not-found", null, Array.Empty<string>(), nearest, msg);

    public static CsvLookupResult Locate(string uploadedFileName, VerificationOptions options, CancellationToken ct)
    {
        var name = Path.GetFileName(uploadedFileName ?? string.Empty);
        name = CopySuffixRx.Replace(name, string.Empty);
        var jm = JobRx.Match(name);
        if (!jm.Success)
        {
            return NotFound("No job number found in the file name.");
        }
        var job = jm.Value;
        int? run = null;
        var rm = RunRx.Match(name);
        if (rm.Success) run = int.Parse(rm.Groups[1].Value);

        var root = Path.GetFullPath(options.CermRoot);
        if (!Directory.Exists(root))
        {
            return NotFound($"Cerm folder not available: {options.CermRoot}");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.LookupTimeoutSeconds)));
        var token = cts.Token;

        var matches = new List<string>();      // csv full paths
        var jobFolders = new List<string>();   // job folders that exist
        try
        {
            foreach (var customer in Dirs(root, token))
            foreach (var format in Dirs(customer, token))
            foreach (var jobDir in Dirs(format, token))
            {
                if (!IsJobFolder(Path.GetFileName(jobDir), job)) continue;
                jobFolders.Add(jobDir);
                matches.AddRange(CsvsIn(jobDir, run, token));
            }
        }
        catch (OperationCanceledException)
        {
            return NotFound("Lookup timed out; browse Cerm to pick the CSV.");
        }

        string Rel(string p) => Path.GetRelativePath(root, p).Replace(Path.DirectorySeparatorChar, '/');

        if (matches.Count == 1)
        {
            return new CsvLookupResult("found", matches[0], new[] { Rel(matches[0]) }, null, "CSV found.");
        }
        if (matches.Count > 1)
        {
            return new CsvLookupResult("ambiguous", null, matches.Select(Rel).ToList(), null,
                "Several CSVs match; pick one.");
        }
        var nearest = jobFolders.Count > 0 ? Rel(jobFolders[0]) : null;
        return NotFound(jobFolders.Count > 0
            ? "Job folder found but no matching CSV in its csv folder."
            : $"No job folder starting with {job} found on Cerm.", nearest);
    }

    private static bool IsJobFolder(string folder, string job)
        => folder.StartsWith(job, StringComparison.OrdinalIgnoreCase)
           && (folder.Length == job.Length || !char.IsDigit(folder[job.Length]));

    private static IEnumerable<string> Dirs(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return Directory.EnumerateDirectories(path)
                .Where(d => !Path.GetFileName(d).StartsWith('.'))
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    private static IEnumerable<string> CsvsIn(string jobDir, int? run, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string csvDir;
        List<string> files;
        try
        {
            csvDir = Directory.EnumerateDirectories(jobDir)
                .FirstOrDefault(d => string.Equals(Path.GetFileName(d), "csv", StringComparison.OrdinalIgnoreCase)) ?? "";
            if (csvDir.Length == 0) return Array.Empty<string>();
            files = Directory.EnumerateFiles(csvDir)
                .Where(f => f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(f).StartsWith('.'))
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }

        int? RunOf(string f)
        {
            var m = RunRx.Match(Path.GetFileNameWithoutExtension(f));
            return m.Success ? int.Parse(m.Groups[1].Value) : null;
        }

        if (run.HasValue)
        {
            return files.Where(f => RunOf(f) == run.Value).ToList();
        }
        if (files.Count == 1) return files;
        return files.Where(f => RunOf(f) == null).ToList();
    }
}
