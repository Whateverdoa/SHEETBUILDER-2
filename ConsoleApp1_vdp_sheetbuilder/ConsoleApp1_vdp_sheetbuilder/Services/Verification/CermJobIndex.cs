namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>Directory/file listing seam so the (slow, network) filesystem can be replaced in tests.</summary>
public record CermFs(Func<string, IEnumerable<string>> Dirs, Func<string, IEnumerable<string>> Files)
{
    public static readonly CermFs Real = new(
        p => Directory.EnumerateDirectories(p).Where(d => !Path.GetFileName(d).StartsWith('.')),
        p => Directory.EnumerateFiles(p).Where(f => !Path.GetFileName(f).StartsWith('.')));
}

/// <summary>
/// In-memory index of job folders (relative paths customer/format/job) built from a depth-3,
/// directories-only scan of the Cerm root. A full scan of the share takes ~10 s, so it is cached
/// and refreshed on demand (a hosted service refreshes it periodically).
/// </summary>
public class CermJobIndex
{
    private readonly VerificationOptions _options;
    private readonly object _gate = new();
    private Task? _inflight;
    private volatile IReadOnlyList<string> _folders = Array.Empty<string>();

    public CermFs Fs { get; }
    public DateTimeOffset? LastRefreshed { get; private set; }
    /// <summary>null = never scanned; false = the last scan could not list the root.</summary>
    public bool? RootAvailable { get; private set; }

    public CermJobIndex(VerificationOptions options, CermFs? fs = null)
    {
        _options = options;
        Fs = fs ?? CermFs.Real;
    }

    /// <summary>One refresh at a time: concurrent callers share the in-flight scan. The scan itself is
    /// never cancelled by a caller; <paramref name="ct"/> only stops this caller from waiting.</summary>
    public Task RefreshAsync(CancellationToken ct = default)
    {
        Task t;
        lock (_gate)
        {
            _inflight ??= Task.Run(() =>
            {
                try { Scan(); }
                finally { lock (_gate) { _inflight = null; } }
            });
            t = _inflight;
        }
        return t.WaitAsync(ct);
    }

    public IReadOnlyList<string> FindJobFolders(string jobNumber)
        => _folders.Where(rel => IsJobFolder(rel[(rel.LastIndexOf('/') + 1)..], jobNumber)).ToList();

    internal static bool IsJobFolder(string folder, string job)
        => folder.StartsWith(job, StringComparison.OrdinalIgnoreCase)
           && (folder.Length == job.Length || !char.IsDigit(folder[job.Length]));

    private IEnumerable<string>? Dirs(string path)
    {
        try { return Fs.Dirs(path).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private void Scan()
    {
        var root = Path.GetFullPath(_options.CermRoot);
        List<string> customers;
        try { customers = Fs.Dirs(root).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            RootAvailable = false;
            return;
        }

        var found = new List<string>();
        foreach (var customer in customers)
        foreach (var format in Dirs(customer) ?? Array.Empty<string>())
        foreach (var job in Dirs(format) ?? Array.Empty<string>())
        {
            found.Add(Path.GetRelativePath(root, job).Replace(Path.DirectorySeparatorChar, '/'));
        }
        _folders = found;
        RootAvailable = true;
        LastRefreshed = DateTimeOffset.UtcNow;
    }
}
