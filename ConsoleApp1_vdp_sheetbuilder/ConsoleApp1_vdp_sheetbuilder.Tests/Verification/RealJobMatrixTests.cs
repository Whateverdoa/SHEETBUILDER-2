using System.Diagnostics;
using System.Text.Json;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using Xunit.Abstractions;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

/// <summary>
/// Stage 1 acceptance matrix (2026-12-04): real production jobs and negative controls, described by manifest.json
/// in the private folder named by SHEETBUILDER_REAL_JOBS (customer files never enter the repo). Each case runs the
/// verification the way PdfProcessingService does (CSV load and verify; errors fail closed) and must end in one of
/// the outcomes the manifest allows.
/// </summary>
public class RealJobMatrixTests
{
    public const string Variable = "SHEETBUILDER_REAL_JOBS";
    private const string NotConfigured = "(not configured)";

    private readonly ITestOutputHelper _out;
    public RealJobMatrixTests(ITestOutputHelper output) => _out = output;

    private sealed record MatrixCase(string Alias, string Pdf, string Csv, string[] Expected, string Note);

    private static string Dir => Environment.GetEnvironmentVariable(Variable) ?? "";

    private static IReadOnlyList<MatrixCase> Manifest()
    {
        var path = Path.Combine(Dir, "manifest.json");
        if (!File.Exists(path)) Assert.Fail($"{Variable} has no manifest.json: {path}");
        return JsonSerializer.Deserialize<List<MatrixCase>>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    public static IEnumerable<object[]> Cases()
    {
        if (string.IsNullOrWhiteSpace(Dir) || !File.Exists(Path.Combine(Dir, "manifest.json")))
            return new[] { new object[] { NotConfigured } };
        return Manifest().Select(c => new object[] { c.Alias });
    }

    [RealJobTheory(Variable), MemberData(nameof(Cases))]
    public void Case_ends_in_an_allowed_outcome(string alias)
    {
        if (alias == NotConfigured) Assert.Fail($"{Variable} is set but its folder has no manifest.json: {Dir}");
        var c = Manifest().Single(m => m.Alias == alias);
        var pdf = Path.Combine(Dir, c.Pdf);
        var csv = Path.Combine(Dir, c.Csv);
        Assert.True(File.Exists(pdf), $"{alias}: missing {pdf}");
        Assert.True(File.Exists(csv), $"{alias}: missing {csv}");

        var sw = Stopwatch.StartNew();
        var report = RunLikeTheService(pdf, csv);
        var lanes = string.Join("; ", report.Lanes.Select(l => l.Summary));
        _out.WriteLine($"MATRIX {alias} | {report.Outcome} | {sw.Elapsed.TotalSeconds:F1}s | {report.Headline} | {lanes}");

        Assert.True(c.Expected.Contains(report.Outcome.ToString()),
            $"{alias} ({c.Note}): expected {string.Join("/", c.Expected)}, got {report.Outcome}: {report.Headline}; {lanes}");
    }

    // Mirrors PdfProcessingService.Verify: an unreadable CSV and a check that cannot run both fail closed.
    private static VerificationReport RunLikeTheService(string pdf, string csvPath)
    {
        var options = new VerificationOptions();
        VerificationReport Ended(VerificationOutcome outcome, string headline) =>
            new(outcome, headline, VerificationMode.Rolls, 0, 0, 0, Array.Empty<LaneFinding>(), Array.Empty<RowProblem>());
        CsvReadResult read;
        try { read = VerificationCsv.Read(csvPath); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Ended(VerificationOutcome.Blocked, $"CSV could not be read: {ex.Message}");
        }
        if (read.Csv is null) return Ended(VerificationOutcome.NotChecked, read.Headline!) with { NotCheckedReason = read.ReasonCode };
        var csv = read.Csv;
        try
        {
            return CsvVerifier.Verify(csv, () => new PdfPageInspectorFactory().Open(pdf), VerificationMode.Rolls,
                options, maxDegreeOfParallelism: 4);
        }
        catch (Exception ex)
        {
            return Ended(VerificationOutcome.Blocked, $"Verification could not run: {ex.Message}");
        }
    }
}
