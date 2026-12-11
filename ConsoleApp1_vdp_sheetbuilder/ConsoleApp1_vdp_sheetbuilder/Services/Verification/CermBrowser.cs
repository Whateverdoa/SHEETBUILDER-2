namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

public record CermEntry(string Name, string RelativePath, bool IsFolder);

/// <summary>Lists folders and CSV files under the Cerm root, confined to that root.</summary>
public static class CermBrowser
{
    /// <summary>
    /// Lists <paramref name="relativePath"/> under the root. Touches the share (unbounded): callers on a request
    /// path wrap it in a timed wait. <paramref name="fs"/> replaces the filesystem in tests.
    /// </summary>
    public static IReadOnlyList<CermEntry> List(string cermRoot, string relativePath, CermFs? fs = null)
    {
        var root = Path.GetFullPath(cermRoot).TrimEnd(Path.DirectorySeparatorChar);
        var rel = (relativePath ?? string.Empty).Replace('\\', '/').Trim('/');
        var rootWithSep = root + Path.DirectorySeparatorChar;
        var dir = Path.GetFullPath(Path.Combine(rootWithSep, rel));
        if (dir != root && !dir.StartsWith(rootWithSep, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Path is outside the Cerm root.");
        }
        if (fs == null && !Directory.Exists(dir))
        {
            throw new DirectoryNotFoundException("Folder not found.");
        }
        fs ??= CermFs.Real;

        var entries = new List<CermEntry>();
        foreach (var d in fs.Dirs(dir))
        {
            var name = Path.GetFileName(d);
            if (name.StartsWith('.')) continue;
            entries.Add(new CermEntry(name, Join(rel, name), true));
        }
        foreach (var f in fs.Files(dir))
        {
            var name = Path.GetFileName(f);
            if (name.StartsWith('.')) continue;
            if (!name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) continue;
            entries.Add(new CermEntry(name, Join(rel, name), false));
        }
        return entries
            .OrderBy(e => e.IsFolder ? 0 : 1)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Canonical full path of an operator-chosen CSV (absolute, or relative to <paramref name="cermRoot"/>),
    /// or null when it lies outside the root or is not a .csv file. Existence is not checked here.
    /// </summary>
    public static string? ResolveCsvPath(string cermRoot, string csvPath)
    {
        if (string.IsNullOrWhiteSpace(cermRoot) || string.IsNullOrWhiteSpace(csvPath)) return null;
        var root = Path.GetFullPath(cermRoot).TrimEnd(Path.DirectorySeparatorChar);
        var rootWithSep = root + Path.DirectorySeparatorChar;
        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(rootWithSep, csvPath.Trim()));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (!full.StartsWith(rootWithSep, StringComparison.Ordinal)) return null;
        if (!full.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) return null;
        return full;
    }

    private static string Join(string rel, string name) => rel.Length == 0 ? name : rel + "/" + name;
}
