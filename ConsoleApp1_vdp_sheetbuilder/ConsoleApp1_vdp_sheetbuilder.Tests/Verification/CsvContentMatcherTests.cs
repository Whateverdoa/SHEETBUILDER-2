using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class CsvContentMatcherTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("csvmatch").FullName;
    private readonly VerificationOptions _options = new();

    public void Dispose() => Directory.Delete(_dir, true);

    private (string, string) Csv(string name, params string[] lines)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllLines(path, lines);
        return (name, path);
    }

    private static ContentMatchResult Run(FakePages pages, VerificationOptions o, params (string, string)[] c) =>
        CsvContentMatcher.Match(pages, c, o, CancellationToken.None);

    // Two lanes, page width 200: lane 1 = x<100, lane 2 = x>=100.
    private static PageReading Page(int n, params (string Value, float X)[] codes) =>
        new(n, 200f, codes.Select(c => new DecodedBarcode(c.Value, "Code128", c.X)).ToArray(), Array.Empty<TextRun>());

    private const string Header = "Kolom_1,pdf_1,Kolom_2,pdf_2";

    [Fact]
    public void Match_OneCandidateHoldsTheBarcodes_IsConfirmed()
    {
        var a = Csv("a.csv", Header, "A1,x.pdf,A2,x.pdf", "A3,x.pdf,A4,x.pdf");
        var b = Csv("b.csv", Header, "B1,x.pdf,B2,x.pdf");
        using var pages = new FakePages(3, p => Page(p, ("A1", 50), ("A2", 150)));

        var r = Run(pages, _options, a, b);

        Assert.Equal(ContentVerdict.Confirmed, r.Verdict);
        Assert.Equal("a.csv", r.CsvPath);
        Assert.Equal(2, r.Samples.Count);
    }

    [Fact]
    public void Match_ValuesInWrongLane_DoNotCount()
    {
        var a = Csv("a.csv", Header, "A1,x.pdf,A2,x.pdf");
        using var pages = new FakePages(3, p => Page(p, ("A2", 50), ("A1", 150)));

        Assert.Equal(ContentVerdict.Mismatch, Run(pages, _options, a).Verdict);
    }

    [Fact]
    public void Match_GridLayoutWithFewerColumnsThanLanes_MatchesAnyLane()
    {
        // 8-lane CSV printed as a 2 x 4 grid: only 2 x-columns per page, so the lane formula does not apply.
        var header = string.Join(",", Enumerable.Range(1, 8).Select(k => $"Kolom_{k}"));
        var a = Csv("a.csv", header, string.Join(",", Enumerable.Range(1, 8).Select(k => $"V{k}")));
        using var pages = new FakePages(3, p => new PageReading(p, 800f,
            Enumerable.Range(1, 8).Select(k => new DecodedBarcode($"V{k}", "QR_CODE", k % 2 == 1 ? 200f : 600f)).ToArray(),
            Array.Empty<TextRun>()));

        var r = Run(pages, _options, a);

        Assert.Equal(ContentVerdict.Confirmed, r.Verdict);
        Assert.Equal(24, r.Samples[0].Matched);
    }

    [Fact]
    public void Match_NoBarcodes_UsesNumericText_IsConfirmed()
    {
        var a = Csv("a.csv", Header, "100001,x.pdf,200001,x.pdf");
        using var pages = new FakePages(3, p => new PageReading(p, 200f, Array.Empty<DecodedBarcode>(),
            new[] { new TextRun("100001", 50), new TextRun("200001", 150), new TextRun("abc", 20), new TextRun("12", 30) }));

        var r = Run(pages, _options, a);

        Assert.Equal(ContentVerdict.Confirmed, r.Verdict);
        Assert.Equal(6, r.Samples[0].Sampled);
    }

    [Fact]
    public void Match_OnePagePdf_ReadsPageOnce()
    {
        var a = Csv("a.csv", Header, "A1,x.pdf,A2,x.pdf");
        using var pages = new FakePages(1, p => Page(p, ("A1", 50), ("A2", 150), ("A1", 60)));

        var r = Run(pages, _options, a);

        Assert.Equal(ContentVerdict.Confirmed, r.Verdict);
        Assert.Equal(new[] { 1 }, pages.ReadRows);
    }

    [Fact]
    public void Match_LargePdf_ReadsThreePages()
    {
        var a = Csv("a.csv", Header, "A1,x.pdf,A2,x.pdf");
        using var pages = new FakePages(7648, p => Page(p, ("A1", 50), ("A2", 150)));

        Run(pages, _options, a);

        Assert.Equal(new[] { 1, 2, 7648 }, pages.ReadRows.Order().ToArray());
    }

    [Fact]
    public void Match_FirstPagesOneCsv_LastPageOther_IsCombined()
    {
        var a = Csv("a.csv", Header, "A1,x.pdf,A2,x.pdf");
        var b = Csv("b.csv", Header, "B1,x.pdf,B2,x.pdf");
        using var pages = new FakePages(9, p => p == 9 ? Page(p, ("B1", 50), ("B2", 150)) : Page(p, ("A1", 50), ("A2", 150)));

        var r = Run(pages, _options, a, b);

        Assert.Equal(ContentVerdict.Combined, r.Verdict);
        Assert.Null(r.CsvPath);
    }

    [Fact]
    public void Match_TwoCandidatesBothHoldValues_IsAmbiguous()
    {
        var a = Csv("a.csv", Header, "A1,x.pdf,A2,x.pdf");
        var b = Csv("b.csv", Header, "A1,y.pdf,A2,y.pdf", "A3,y.pdf,A4,y.pdf");
        using var pages = new FakePages(3, p => Page(p, ("A1", 50), ("A2", 150)));

        Assert.Equal(ContentVerdict.Ambiguous, Run(pages, _options, a, b).Verdict);
    }

    [Fact]
    public void Match_FewerThanThreeValues_IsUnavailable()
    {
        var a = Csv("a.csv", Header, "A1,x.pdf,A2,x.pdf");
        using var pages = new FakePages(1, p => Page(p, ("A1", 50), ("A2", 150)));

        Assert.Equal(ContentVerdict.Unavailable, Run(pages, _options, a).Verdict);
    }

    [Fact]
    public void Match_InspectorThrows_IsUnavailable()
    {
        var a = Csv("a.csv", Header, "A1,x.pdf,A2,x.pdf");
        using var pages = new FakePages(3, _ => throw new InvalidOperationException("boom"));

        Assert.Equal(ContentVerdict.Unavailable, Run(pages, _options, a).Verdict);
    }

    [Fact]
    public void Match_OnlyFirstMaxCandidatesAreChecked()
    {
        var cs = Enumerable.Range(0, 7).Select(i => Csv($"c{i}.csv", Header, $"Z{i},x.pdf,Z{i},x.pdf")).ToArray();
        using var pages = new FakePages(3, p => Page(p, ($"A{p}1", 50), ($"A{p}2", 150)));

        Assert.Equal(5, Run(pages, _options, cs).Samples.Count);
    }

    [Fact]
    public void Match_FixedBarcodeOnEveryLabel_InNoCsv_IsLeftOut_IsConfirmed()
    {
        // Every label carries a fixed artwork barcode (FIX) besides its own: half the sampled values are in no CSV.
        var a = Csv("a.csv", Header, "A11,x.pdf,A12,x.pdf", "A21,x.pdf,A22,x.pdf", "A31,x.pdf,A32,x.pdf");
        using var pages = new FakePages(3, p => Page(p, ($"A{p}1", 50), ("FIX", 40), ($"A{p}2", 150), ("FIX", 140)));

        var r = Run(pages, _options, a);

        Assert.Equal(ContentVerdict.Confirmed, r.Verdict);
        Assert.Equal((6, 6), (r.Samples[0].Sampled, r.Samples[0].Matched));
    }

    [Fact]
    public void Match_RepeatedValueThatIsInTheCsv_StillCounts()
    {
        // A value on every page that the CSV does hold is evidence, not a fixed barcode.
        var a = Csv("a.csv", Header, "A1,x.pdf,A2,x.pdf");
        var b = Csv("b.csv", Header, "B1,x.pdf,B2,x.pdf");
        using var pages = new FakePages(3, p => Page(p, ("B1", 50), ("B2", 150)));

        var r = Run(pages, _options, a, b);

        Assert.Equal(ContentVerdict.Confirmed, r.Verdict);
        Assert.Equal("b.csv", r.CsvPath);
        Assert.Equal(0, r.Samples[0].Matched);
    }

    [Fact]
    public void Match_Gs1Barcode_MatchesTheBracketedCsvValue()
    {
        var a = Csv("a.csv", Header,
            "(01)08712345000011(10)L1,x.pdf,(01)08712345000012(10)L1,x.pdf",
            "(01)08712345000021(10)L2,x.pdf,(01)08712345000022(10)L2,x.pdf",
            "(01)08712345000031(10)L3,x.pdf,(01)08712345000032(10)L3,x.pdf");
        using var pages = new FakePages(3, p => Page(p,
            ($"]C101087123450000{p}1\u001d10L{p}", 50),
            ($"01087123450000{p}2\u001d10L{p}", 150)));

        var r = Run(pages, _options, a);

        Assert.Equal(ContentVerdict.Confirmed, r.Verdict);
        Assert.Equal(r.Samples[0].Sampled, r.Samples[0].Matched);
    }

    [Fact]
    public void Match_TextOnlyEvidence_NoMatch_IsUnavailableNotMismatch()
    {
        // No barcodes: numbers in no CSV are not enough evidence for a D1 block.
        var a = Csv("a.csv", Header, "100001,x.pdf,200001,x.pdf");
        using var pages = new FakePages(3, p => new PageReading(p, 200f, Array.Empty<DecodedBarcode>(),
            new[] { new TextRun($"90000{p}", 50), new TextRun($"80000{p}", 150) }));

        var r = Run(pages, _options, a);

        Assert.Equal(ContentVerdict.Unavailable, r.Verdict);
        Assert.Equal(0, Assert.Single(r.Samples).Matched);
    }

    [RealJobFact(RealJobMatrixTests.Variable)]
    public void Match_RealFixtures_NegativeCsvIsMismatch()
    {
        var dir = Environment.GetEnvironmentVariable(RealJobMatrixTests.Variable)!;
        ContentMatchResult Check(string pdf, string csv)
        {
            using var pages = new PdfPageInspectorFactory().Open(Path.Combine(dir, pdf));
            var path = Path.Combine(dir, csv);
            var r = CsvContentMatcher.Match(pages, new[] { (csv, path) }, new VerificationOptions(), CancellationToken.None);
            Console.WriteLine($"{pdf} x {csv}: {r.Verdict} {string.Join(" | ", r.Samples.Select(s => $"{s.Matched}/{s.Sampled} pages[{string.Join(",", s.PagesMatched)}] rows={s.CsvRows}"))}");
            return r;
        }

        Assert.Equal(ContentVerdict.Mismatch, Check("a20435-blauw-vdp1.pdf", "neg-a20435-blauw-with-groen.csv").Verdict);
        Assert.Equal(ContentVerdict.Confirmed, Check("a20435-blauw-vdp1.pdf", "a20435-blauw-vdp1.csv").Verdict);
        Assert.Equal(ContentVerdict.Confirmed, Check("a20975-nummering.pdf", "a20975-nummering.csv").Verdict);
        // A5 sticker sheet: 8-lane CSV printed as a grid with 4 x-columns, so values match in any lane.
        Assert.Equal(ContentVerdict.Confirmed, Check("a23129-kerstman.pdf", "a23129-kerstman.csv").Verdict);
        // url_1 shifted one row: every sampled URL is still in the CSV, only at another row. R4 compares value
        // sets, not rows, so it confirms this CSV; the full check then blocks the job on the row shift.
        Assert.Equal(ContentVerdict.Confirmed, Check("a23129-kerstman.pdf", "neg-a23129-url-shifted.csv").Verdict);
        // A different job's CSV next to the kerstman PDF is still a mismatch.
        Assert.Equal(ContentVerdict.Mismatch, Check("a23129-kerstman.pdf", "a20435-blauw-vdp1.csv").Verdict);
    }

    private sealed class RealJobFactAttribute : FactAttribute
    {
        public RealJobFactAttribute(string variable)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
                Skip = $"Set {variable} to the real-jobs fixtures folder.";
        }
    }

    private sealed class FakePages(int pageCount, Func<int, PageReading> read) : IPageInspector
    {
        public int PageCount { get; } = pageCount;
        public List<int> ReadRows { get; } = [];

        public PageReading Read(int pageNumber, IReadOnlyList<(float Left, float Right)>? retryBands = null,
            IReadOnlyCollection<string>? formats = null)
        {
            Assert.InRange(pageNumber, 1, PageCount);
            ReadRows.Add(pageNumber);
            return read(pageNumber);
        }

        public void Dispose() { }
    }
}
