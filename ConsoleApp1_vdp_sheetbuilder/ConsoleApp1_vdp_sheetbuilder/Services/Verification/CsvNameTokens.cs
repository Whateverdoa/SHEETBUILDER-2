using System.Text.RegularExpressions;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>The parts of an uploaded PDF name that identify its CSV. <c>BaseName</c> has no copy suffix, "-vdp" or extension.</summary>
public sealed record PdfName(string Job, IReadOnlyList<string> JobVariants, int? Run, IReadOnlyList<string> Tokens, string BaseName);

/// <summary>Splits PDF and CSV file names into job number, VDP run and distinctive (uppercase) tokens.</summary>
public static class CsvNameTokens
{
    // letter + 6 digits starting with 0 ("A023129"): the folder is named without that zero
    private static readonly Regex PaddedJobRx = new(@"^([A-Z])0(\d{5})(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JobRx = new(@"^([A-Z]-?\d{5,6}|[A-Z]?\d{5,6})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // "VDP 15x945" is a format, not run 15
    private static readonly Regex RunRx = new(@"vdp[ _-]?(\d+)(?!\d*x)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CopySuffixRx = new(@"\s*\(\d+\)\s*(?=\.[^.]+$)", RegexOptions.Compiled);
    private static readonly Regex SplitRx = new(@"[ _\-+.]+", RegexOptions.Compiled);
    private static readonly Regex FormatRx = new(@"^\d+x\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // VDP, VDP1, VDP1F ...
    private static readonly Regex VdpRx = new(@"^VDP\d*F?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ShortNumberRx = new(@"^\d{1,2}$", RegexOptions.Compiled);

    public static PdfName? Parse(string uploadedFileName)
    {
        var name = CopySuffixRx.Replace(Path.GetFileName(uploadedFileName ?? string.Empty), string.Empty);
        var baseName = Path.GetFileNameWithoutExtension(name);
        if (baseName.EndsWith("-vdp", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^4];

        string job;
        string[] variants;
        var pm = PaddedJobRx.Match(baseName);
        if (pm.Success)
        {
            job = pm.Value;
            variants = new[] { job, pm.Groups[1].Value + pm.Groups[2].Value };
        }
        else
        {
            var jm = JobRx.Match(baseName);
            if (!jm.Success) return null;
            job = jm.Value;
            variants = new[] { job };
        }

        var (run, tokens) = Analyse(baseName.Substring(job.Length), baseName);
        return new PdfName(job, variants, run, tokens, baseName);
    }

    public static (int? Run, IReadOnlyList<string> Tokens) ParseCsv(string csvFileName)
    {
        var name = CopySuffixRx.Replace(Path.GetFileName(csvFileName ?? string.Empty), string.Empty);
        var baseName = Path.GetFileNameWithoutExtension(name);
        var jm = PaddedJobRx.Match(baseName);
        if (!jm.Success) jm = JobRx.Match(baseName);
        return Analyse(jm.Success ? baseName.Substring(jm.Length) : baseName, baseName);
    }

    private static (int? Run, IReadOnlyList<string> Tokens) Analyse(string withoutJob, string baseName)
    {
        int? run = null;
        var rm = RunRx.Match(baseName);
        if (rm.Success) run = int.Parse(rm.Groups[1].Value);

        var parts = SplitRx.Split(withoutJob).Where(t => t.Length > 0).ToList();
        var tokens = new List<string>();
        for (var i = 0; i < parts.Count; i++)
        {
            var t = parts[i];
            if (FormatRx.IsMatch(t) || VdpRx.IsMatch(t) || ShortNumberRx.IsMatch(t)) continue;
            // the run number itself ("VDP_100", or the run read from the name) is not a distinguishing word
            if (t.All(char.IsDigit) && ((i > 0 && parts[i - 1].Equals("VDP", StringComparison.OrdinalIgnoreCase))
                                        || (run.HasValue && int.TryParse(t, out var n) && n == run.Value))) continue;
            tokens.Add(t.ToUpperInvariant());
        }
        return (run, tokens);
    }
}
