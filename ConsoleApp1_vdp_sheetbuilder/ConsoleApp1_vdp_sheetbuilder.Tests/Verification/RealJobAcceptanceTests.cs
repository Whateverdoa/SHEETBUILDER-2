using System.Diagnostics;
using System.Text;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using Xunit.Abstractions;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

/// <summary>Skipped unless SHEETBUILDER_REAL_JOBS points to a folder with pairs &lt;name&gt;.pdf + &lt;name&gt;.csv.</summary>
public sealed class RealJobTheoryAttribute : TheoryAttribute
{
    public RealJobTheoryAttribute()
    {
        var dir = Environment.GetEnvironmentVariable("SHEETBUILDER_REAL_JOBS");
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            Skip = "Set SHEETBUILDER_REAL_JOBS to a folder with <name>.pdf + <name>.csv pairs.";
    }
}

public class RealJobAcceptanceTests
{
    private readonly ITestOutputHelper _out;
    public RealJobAcceptanceTests(ITestOutputHelper output) => _out = output;

    private static string Dir => Environment.GetEnvironmentVariable("SHEETBUILDER_REAL_JOBS")!;

    // SHEETBUILDER_REAL_JOBS_FULL=1 also runs Full mode on every job (~0.2 s/page/worker; 48k pages is ~40 min).
    private static bool FullEverywhere => Environment.GetEnvironmentVariable("SHEETBUILDER_REAL_JOBS_FULL") == "1";

    private static readonly string[] SmallJobs = { "weber-A17291-vdp1", "etiflex-S103096-vdp1" };

    public static IEnumerable<object[]> AllJobs() =>
        new[] { "weber-916202-vdp1", "weber-A17291-vdp1", "weber-A06234", "etiflex-S103096-vdp1" }.Select(j => new object[] { j });

    private static (string Pdf, string Csv)? Paths(string job)
    {
        var pdf = Path.Combine(Dir, job + ".pdf");
        var csv = Path.Combine(Dir, job + ".csv");
        return File.Exists(pdf) && File.Exists(csv) ? (pdf, csv) : null;
    }

    private VerificationReport Run(string pdf, string csvPath, VerificationMode mode)
    {
        var csv = VerificationCsv.Load(csvPath);
        var sw = Stopwatch.StartNew();
        var report = CsvVerifier.Verify(csv, () => new PdfPageInspectorFactory().Open(pdf), mode,
            new VerificationOptions(), maxDegreeOfParallelism: 4);
        _out.WriteLine($"{Path.GetFileNameWithoutExtension(pdf)} {mode}: {report.Outcome} in {sw.Elapsed.TotalSeconds:F1}s " +
                       $"({report.RowsChecked} rows of {report.CsvRows}, {report.PdfPages} pages) - {report.Headline}");
        foreach (var l in report.Lanes)
            _out.WriteLine($"  {l.Summary} [ok {l.Ok}, wrong {l.Wrong}, not read {l.NotRead}, text wrong {l.TextWrong}]");
        foreach (var e in report.Examples.Take(5))
            _out.WriteLine($"  example row {e.Row} lane {e.Lane} {e.Kind}: expected {e.Expected}, actual {e.Actual}");
        return report;
    }

    private static void AssertPassed(VerificationReport r)
    {
        Assert.True(r.Outcome is VerificationOutcome.Passed or VerificationOutcome.PassedWithWarnings,
            $"{r.Outcome}: {r.Headline}; " + string.Join("; ", r.Lanes.Select(l => l.Summary)));
        Assert.All(r.Lanes, l => { Assert.Equal(0, l.Wrong); Assert.Equal(0, l.TextWrong); });
    }

    [RealJobTheory, MemberData(nameof(AllJobs))]
    public void Quick_RealJob_Passes(string job)
    {
        {
            var p = Paths(job);
            if (p is null) { _out.WriteLine($"{job}: files not found, skipped"); return; }
            AssertPassed(Run(p.Value.Pdf, p.Value.Csv, VerificationMode.Quick));
        }
    }

    [RealJobTheory, MemberData(nameof(AllJobs))]
    public void Full_RealJob_Passes(string job)
    {
        {
            if (!FullEverywhere && !SmallJobs.Contains(job)) { _out.WriteLine($"{job}: Full skipped (set SHEETBUILDER_REAL_JOBS_FULL=1)"); return; }
            var p = Paths(job);
            if (p is null) { _out.WriteLine($"{job}: files not found, skipped"); return; }
            AssertPassed(Run(p.Value.Pdf, p.Value.Csv, VerificationMode.Full));
        }
    }

    [RealJobTheory, MemberData(nameof(AllJobs))]
    public void Quick_SwappedKolom1AndKolom2_IsBlockedWithLane1Summary(string job)
    {
        {
            var p = Paths(job);
            if (p is null) { _out.WriteLine($"{job}: files not found, skipped"); return; }
            var swapped = Path.Combine(Path.GetTempPath(), "swap_" + Guid.NewGuid().ToString("N") + ".csv");
            try
            {
                WriteSwapped(p.Value.Csv, swapped);
                var r = Run(p.Value.Pdf, swapped, VerificationMode.Quick);
                Assert.Equal(VerificationOutcome.Blocked, r.Outcome);
                var lane1 = r.Lanes.Single(l => l.Lane == 1).Summary;
                Assert.Matches(@"^lane 1: \d+/\d+ barcodes contain Kolom_2, expected Kolom_1$", lane1);
            }
            finally { try { File.Delete(swapped); } catch { } }
        }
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
