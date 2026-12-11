using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using Xunit.Abstractions;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

/// <summary>
/// Skipped unless the named variable is set (to a folder with pairs &lt;name&gt;.pdf + &lt;name&gt;.csv). Once it
/// is set, a missing folder fails the tests instead of skipping them (see Paths). The November 2026 Weber/Etiflex
/// jobs use SHEETBUILDER_REAL_JOBS_NOV (their fixtures were lost); the December matrix uses SHEETBUILDER_REAL_JOBS.
/// </summary>
public sealed class RealJobTheoryAttribute : TheoryAttribute
{
    public const string November = "SHEETBUILDER_REAL_JOBS_NOV";

    public RealJobTheoryAttribute(string variable = November)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
            Skip = $"Set {variable} to a folder with <name>.pdf + <name>.csv pairs.";
    }
}

public class RealJobAcceptanceTests
{
    private readonly ITestOutputHelper _out;
    public RealJobAcceptanceTests(ITestOutputHelper output) => _out = output;

    private static string Dir => Environment.GetEnvironmentVariable(RealJobTheoryAttribute.November)!;

    public static IEnumerable<object[]> AllJobs() =>
        new[] { "weber-916202-vdp1", "weber-A17291-vdp1", "weber-A06234", "etiflex-S103096-vdp1" }.Select(j => new object[] { j });

    // A job whose pair is missing fails the test: with the env var set, a silent skip would be false evidence.
    private static (string Pdf, string Csv) Paths(string job)
    {
        if (!Directory.Exists(Dir)) Assert.Fail($"{RealJobTheoryAttribute.November} folder does not exist: {Dir}");
        var pdf = Path.Combine(Dir, job + ".pdf");
        var csv = Path.Combine(Dir, job + ".csv");
        if (!File.Exists(pdf)) Assert.Fail($"{job}: missing {pdf}");
        if (!File.Exists(csv)) Assert.Fail($"{job}: missing {csv}");
        return (pdf, csv);
    }

    private static readonly Dictionary<string, int> ExpectedRows = new()
    {
        ["weber-916202-vdp1"] = 50, ["weber-A17291-vdp1"] = 131, ["weber-A06234"] = 130, ["etiflex-S103096-vdp1"] = 100
    };

    private VerificationReport Run(string pdf, string csvPath)
    {
        var csv = VerificationCsv.Load(csvPath);
        var sw = Stopwatch.StartNew();
        var report = CsvVerifier.Verify(csv, () => new PdfPageInspectorFactory().Open(pdf), VerificationMode.Rolls,
            new VerificationOptions(), maxDegreeOfParallelism: 4);
        _out.WriteLine($"{Path.GetFileNameWithoutExtension(pdf)} Rolls: {report.Outcome} in {sw.Elapsed.TotalSeconds:F1}s " +
                       $"({report.RowsChecked} rows of {report.CsvRows}, {report.PdfPages} pages) - {report.Headline}");
        foreach (var l in report.Lanes)
            _out.WriteLine($"  {l.Summary} [ok {l.Ok}, wrong {l.Wrong}, not read {l.NotRead}, text wrong {l.TextWrong}, text not read {l.TextNotRead}]");
        foreach (var e in report.Examples.Take(5))
            _out.WriteLine($"  example row {e.Row} lane {e.Lane} {e.Kind}: expected {e.Expected}, actual {e.Actual}");
        foreach (var m in report.RollProblems) _out.WriteLine($"  roll problem: {m}");
        foreach (var m in report.RollWarnings) _out.WriteLine($"  roll warning: {m}");
        foreach (var f in report.FixedBarcodes) _out.WriteLine($"  fixed barcode: {f.Message}");
        return report;
    }

    [RealJobTheory, MemberData(nameof(AllJobs))]
    public void Rolls_RealJob_Passes(string job)
    {
        var p = Paths(job);
        var r = Run(p.Pdf, p.Csv);
        var detail = $"{r.Outcome}: {r.Headline}; " + string.Join("; ", r.Lanes.Select(l => l.Summary));
        Assert.True(r.Outcome is VerificationOutcome.Passed or VerificationOutcome.PassedWithWarnings, detail);
        Assert.Equal(RowSelectionKind.RollBoundaries, r.Selection);
        Assert.NotEmpty(r.Lanes);
        Assert.All(r.Lanes, l => { Assert.Equal(0, l.Wrong); Assert.Equal(0, l.TextWrong); });
        Assert.Empty(r.RollProblems);
        Assert.Empty(r.RollWarnings);
        Assert.Empty(r.FixedBarcodes);
        Assert.Equal(ExpectedRows[job], r.RowsChecked);
    }

    [RealJobTheory, InlineData("etiflex-S103096-vdp1")]
    public void Rolls_Etiflex_PassedWithoutWarnings(string job)
    {
        var p = Paths(job);
        var r = Run(p.Pdf, p.Csv);
        Assert.Equal(VerificationOutcome.Passed, r.Outcome);
        Assert.NotEmpty(r.Lanes);
        Assert.All(r.Lanes, l => Assert.Equal(0, l.TextNotRead));
    }

    [RealJobTheory, MemberData(nameof(AllJobs))]
    public void Rolls_SwappedKolom1AndKolom2_IsBlockedWithLane1Summary(string job)
    {
        var p = Paths(job);
        var swapped = Path.Combine(Path.GetTempPath(), "swap_" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            WriteSwapped(p.Csv, swapped);
            var r = Run(p.Pdf, swapped);
            Assert.Equal(VerificationOutcome.Blocked, r.Outcome);
            var lane1 = r.Lanes.Single(l => l.Lane == 1).Summary;
            Assert.Matches(@"^lane 1: \d+/\d+ barcodes contain Kolom_2, expected Kolom_1$", lane1);
        }
        finally { try { File.Delete(swapped); } catch { } }
    }

    private static readonly Regex RangeSegment = new(
        @"(?:^|\|)\s*(?<from>[A-Za-z0-9]+)\s*[-–]\s*(?<to>[A-Za-z0-9]+)\s*(?:\||$)", RegexOptions.CultureInvariant);

    // D2736001 -> D2736002: adds 1 to the digit tail, keeping prefix and width.
    private static string BumpTail(string value)
    {
        var m = Regex.Match(value, @"^(?<prefix>.*?)(?<digits>\d+)$");
        Assert.True(m.Success, $"no numeric tail in '{value}'");
        var d = m.Groups["digits"].Value;
        return m.Groups["prefix"].Value + (long.Parse(d) + 1).ToString().PadLeft(d.Length, '0');
    }

    [RealJobTheory, MemberData(nameof(AllJobs))]
    public void Rolls_AlteredRollText_IsBlockedWithRollMessage(string job)
    {
        var p = Paths(job);
        var csv = VerificationCsv.Load(p.Csv);
        var rolls = RollStructure.Analyse(csv, new VerificationOptions().CoveringBackgrounds);
        var roll2 = rolls.Rolls(1).Where(r => !r.IsStrip).Single(r => r.Number == 2);
        var (row, text) = rolls.BlockBefore(roll2)!.Texts[^1];
        var m = RangeSegment.Match(text);
        Assert.True(m.Success, $"{job}: lane 1 roll 2 text '{text}' has no range");
        var altered = text.Substring(0, m.Groups["from"].Index) + BumpTail(m.Groups["from"].Value)
            + text.Substring(m.Groups["from"].Index + m.Groups["from"].Length,
                m.Groups["to"].Index - (m.Groups["from"].Index + m.Groups["from"].Length))
            + BumpTail(m.Groups["to"].Value) + text.Substring(m.Groups["to"].Index + m.Groups["to"].Length);

        var lines = File.ReadAllLines(p.Csv, Encoding.UTF8);
        Assert.Contains(text, lines[row]);
        var idx = lines[row].IndexOf(text, StringComparison.Ordinal);
        lines[row] = lines[row].Substring(0, idx) + altered + lines[row].Substring(idx + text.Length);

        var copy = Path.Combine(Path.GetTempPath(), "altered_" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            File.WriteAllLines(copy, lines, new UTF8Encoding(false));
            _out.WriteLine($"{job}: row {row} lane 1 text '{text}' -> '{altered}'");
            var r = Run(p.Pdf, copy);
            Assert.Equal(VerificationOutcome.Blocked, r.Outcome);
            Assert.Contains(r.RollProblems, x => Regex.IsMatch(x, @"^lane 1 roll 2: roll text says \S+ - \S+, CSV roll runs \S+ - \S+$"));
        }
        finally { try { File.Delete(copy); } catch { } }
    }

    // Swaps the Kolom_1 and Kolom_2 values on every row (the file is plain comma-separated; fields are unquoted).
    private static void WriteSwapped(string src, string dst)
    {
        var lines = File.ReadAllLines(src, Encoding.UTF8);
        for (var i = 1; i < lines.Length; i++)
        {
            var f = lines[i].Split(',');
            if (f.Length >= 4) (f[0], f[3]) = (f[3], f[0]);
            lines[i] = string.Join(',', f);
        }
        File.WriteAllLines(dst, lines, new UTF8Encoding(false));
    }
}
