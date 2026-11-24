namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>
/// The scope a fixed-barcode confirmation applies to: the first two path segments (customer/format) of the CSV
/// relative to the Cerm root when that relative path has at least three segments; otherwise only this job.
/// </summary>
public static class CermScope
{
    public static string For(string cermRoot, string? csvPath, string jobId)
    {
        var jobOnly = "job:" + jobId;
        if (string.IsNullOrWhiteSpace(cermRoot) || string.IsNullOrWhiteSpace(csvPath)) return jobOnly;
        if (!Path.IsPathRooted(cermRoot) || !Path.IsPathRooted(csvPath)) return jobOnly;

        string relative;
        try
        {
            relative = Path.GetRelativePath(Path.GetFullPath(cermRoot), Path.GetFullPath(csvPath));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return jobOnly;
        }
        if (Path.IsPathRooted(relative)) return jobOnly; // other volume
        var segments = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3 || segments.Any(s => s is "." or "..")) return jobOnly;
        return segments[0] + "/" + segments[1];
    }
}
