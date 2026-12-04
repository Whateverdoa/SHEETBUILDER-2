using System.Text;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class CsvVerifierTests
{
    private static readonly VerificationOptions Options = new();

    // Value of lane k on row r: unique per lane, never a substring of another lane's value on the same row.
    private static string V(int row, int lane) => (lane * 1_000_000 + row).ToString();

    // Covered rows carry a roll text naming the next run of their lane (like real jobs), printed rows none.
    // text overrides the omschrijving of a row and lane when it returns non-null.
    private static VerificationCsv Csv(int rows, int lanes, Func<int, int, bool>? covered = null,
        Func<int, int, string?>? text = null)
    {
        bool Covered(int r, int k) => covered?.Invoke(r, k) ?? false;
        string RollText(int r, int k)
        {
            if (!Covered(r, k)) return "";
            var first = r;
            while (first <= rows && Covered(first, k)) first++;
            if (first > rows) return "";
            var last = first;
            while (last + 1 <= rows && !Covered(last + 1, k)) last++;
            return $"Rol | {V(first, k)} - {V(last, k)} | {last - first + 1} etiketten";
        }

        var sb = new StringBuilder(string.Join(",",
            Enumerable.Range(1, lanes).Select(k => $"Kolom_{k},pdf_{k},omschrijving_{k}")));
        sb.Append('\n');
        for (var r = 1; r <= rows; r++)
        {
            sb.Append(string.Join(",", Enumerable.Range(1, lanes).Select(k =>
                $"{V(r, k)},{(Covered(r, k) ? "stans.pdf" : "leeg.pdf")},{text?.Invoke(r, k) ?? RollText(r, k)}")));
            sb.Append('\n');
        }
        var path = Path.Combine(Path.GetTempPath(), $"verif-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, sb.ToString());
        return VerificationCsv.Load(path);
    }

    private sealed class FakePages : IPageInspector
    {
        private readonly Func<int, IReadOnlyList<(float Left, float Right)>?, IReadOnlyCollection<string>?, PageReading> _read;
        public FakePages(int pageCount, Func<int, IReadOnlyList<(float Left, float Right)>?, PageReading> read)
            : this(pageCount, (p, bands, _) => read(p, bands)) { }

        public FakePages(int pageCount,
            Func<int, IReadOnlyList<(float Left, float Right)>?, IReadOnlyCollection<string>?, PageReading> read)
        {
            PageCount = pageCount;
            _read = read;
        }

        public int PageCount { get; }
        public List<(int Page, IReadOnlyList<(float Left, float Right)>? Bands, IReadOnlyCollection<string>? Formats)> Calls { get; } = new();

        public PageReading Read(int pageNumber, IReadOnlyList<(float Left, float Right)>? retryBands = null,
            IReadOnlyCollection<string>? formats = null)
        {
            if (pageNumber < 1 || pageNumber > PageCount) throw new ArgumentOutOfRangeException(nameof(pageNumber));
            lock (Calls) Calls.Add((pageNumber, retryBands, formats));
            return _read(pageNumber, retryBands, formats);
        }

        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private static readonly float[] Centres = { 100, 300, 500, 700 };

    // A page with one barcode and one printed number per lane. barcode/text return null for "nothing there".
    private static PageReading Page(int row, int lanes,
        Func<int, string?>? barcode = null, Func<int, string?>? text = null,
        float[]? centres = null, float width = 800)
    {
        centres ??= Centres;
        var codes = new List<DecodedBarcode>();
        var words = new List<TextRun>();
        for (var k = 1; k <= lanes; k++)
        {
            var b = barcode is null ? V(row, k) : barcode(k);
            if (b is not null) codes.Add(new DecodedBarcode(b, "Code128", centres[k - 1]));
            var t = text is null ? V(row, k) : text(k);
            if (t is not null) words.Add(new TextRun(t, centres[k - 1] + 5));
        }
        return new PageReading(row, width, codes, words);
    }

    // 40 rows, rows 1 and 21 fully covered (like real jobs): Rolls checks rows 2-6, 16-20, 22-26, 36-40 = 20 rows.
    private static readonly int[] RealLikeCheckedRows =
        Enumerable.Range(2, 5).Concat(Enumerable.Range(16, 5)).Concat(Enumerable.Range(22, 5)).Concat(Enumerable.Range(36, 5)).ToArray();
    private static VerificationCsv RealLike(int lanes = 3) => Csv(40, lanes, (r, _) => r == 1 || r == 21);

    [Fact]
    public void AllMatch_Passes()
    {
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) => Page(p, 3));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Equal("Passed: 20 rows checked, all barcodes and printed numbers match the CSV", report.Headline);
        Assert.Equal(20, report.RowsChecked);
        Assert.Equal(40, report.CsvRows);
        Assert.Equal(40, report.PdfPages);
        Assert.Equal(VerificationMode.Rolls, report.Mode);
        Assert.Equal(3, report.Lanes.Count);
        Assert.Equal("lane 1: 20/20 OK", report.Lanes[0].Summary);
        Assert.Empty(report.Examples);
        Assert.Equal(20, pages.Calls.Count);
    }

    [Fact]
    public void SwappedColumns_BlocksWithDiagnosis()
    {
        var csv = RealLike();
        // Barcodes of lane 1 and 2 linked to each other's column; printed numbers are right.
        var pages = new FakePages(40, (p, _) => Page(p, 3, barcode: k => k switch
        {
            1 => V(p, 2),
            2 => V(p, 1),
            _ => V(p, k),
        }));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal("lane 1: 20/20 barcodes contain Kolom_2, expected Kolom_1", report.Lanes[0].Summary);
        Assert.Equal("lane 2: 20/20 barcodes contain Kolom_1, expected Kolom_2", report.Lanes[1].Summary);
        Assert.Equal("Kolom_1", report.Lanes[1].ContainsColumn);
        Assert.Equal(20, report.Lanes[1].Wrong);
        Assert.Equal(0, report.Lanes[1].Ok);
        Assert.Equal("lane 3: 20/20 OK", report.Lanes[2].Summary);
        Assert.Equal(
            "Blocked: lane 1: 20/20 barcodes contain Kolom_2, expected Kolom_1; lane 2: 20/20 barcodes contain Kolom_1, expected Kolom_2",
            report.Headline);
        Assert.Equal(20, report.Examples.Count); // 40 problems, capped
        var first = report.Examples[0];
        Assert.Equal(new RowProblem(2, 1, V(2, 1), V(2, 2), "wrong"), first);
    }

    [Fact]
    public void BothLanesLinkedToSameColumn_Blocks()
    {
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) => Page(p, 3, barcode: k => k == 2 ? V(p, 1) : V(p, k)));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal("lane 1: 20/20 OK", report.Lanes[0].Summary);
        Assert.Equal("lane 2: 20/20 barcodes contain Kolom_1, expected Kolom_2", report.Lanes[1].Summary);
    }

    [Fact]
    public void RowCountMismatch_Blocks()
    {
        var csv = Csv(100, 2);
        var pages = new FakePages(99, (p, _) => Page(p, 2));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal("CSV does not belong to this PDF: 100 rows, 99 pages", report.Headline);
        Assert.Equal(100, report.CsvRows);
        Assert.Equal(99, report.PdfPages);
        Assert.Equal(0, report.RowsChecked);
        Assert.Empty(pages.Calls);
    }

    [Fact]
    public void FirstCheckedRowNotOnPage_Blocks()
    {
        var csv = RealLike();
        // Values of another run: nothing from the CSV appears anywhere on the pages.
        var pages = new FakePages(40, (p, _) => Page(p, 3, barcode: k => "9" + V(p + 500, k), text: k => "9" + V(p + 500, k)));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.StartsWith("CSV does not belong to this PDF", report.Headline);
        Assert.Equal("CSV does not belong to this PDF: no value of row 2 found on page 2", report.Headline);
        Assert.Equal(1, report.RowsChecked);
        Assert.All(pages.Calls, c => Assert.Equal(2, c.Page)); // stops after the first checked row
    }

    [Fact]
    public void FirstCheckedRowSwapped_IsDiagnosedNotRejected()
    {
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) => Page(p, 3,
            barcode: k => V(p, 4 - k), text: k => V(p, 4 - k))); // lanes 1 and 3 swapped everywhere

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.DoesNotContain("does not belong", report.Headline);
        Assert.Equal("lane 1: 20/20 barcodes contain Kolom_3, expected Kolom_1", report.Lanes[0].Summary);
        Assert.Equal(20, report.RowsChecked);
    }

    [Fact]
    public void SomeNotRead_PassesWithWarning()
    {
        var csv = RealLike(lanes: 4); // 20 rows x 4 lanes = 80 expected barcodes
        var missing = new HashSet<(int Row, int Lane)> { (3, 2), (17, 4), (36, 1) };
        var pages = new FakePages(40, (p, _) => Page(p, 4, barcode: k => missing.Contains((p, k)) ? null : V(p, k)));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.PassedWithWarnings, report.Outcome);
        Assert.Equal("Passed with warnings: 20 rows checked, 3 barcodes not read", report.Headline);
        Assert.Equal(3, report.Lanes.Sum(l => l.NotRead));
        Assert.Equal(77, report.Lanes.Sum(l => l.Ok));
        Assert.Equal("lane 2: 19/20 OK, 1 barcode not read", report.Lanes[1].Summary);
        Assert.Equal(new RowProblem(3, 2, V(3, 2), null, "not-read"), report.Examples[0]);
        Assert.Equal(3, report.Examples.Count);
    }

    [Fact]
    public void NotRead_IsRetriedWithOnlyTheMissingLaneBand()
    {
        var csv = RealLike();
        // Row 5 lane 2 is only decoded on the retry.
        var pages = new FakePages(40, (p, bands) =>
            Page(p, 3, barcode: k => p == 5 && k == 2 && bands is null ? null : V(p, k)));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        var retries = pages.Calls.Where(c => c.Bands is not null).ToList();
        var retry = Assert.Single(retries);
        Assert.Equal(5, retry.Page);
        var band = Assert.Single(retry.Bands!);
        Assert.Equal(200f, band.Left);
        Assert.Equal(400f, band.Right);
    }

    [Fact]
    public void LaneNeverRead_IsRetried_ThenAWarningCheckedByText()
    {
        // Stage 1: a lane without barcodes no longer blocks on its own; its printed values are checked instead.
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) => Page(p, 3, barcode: k => k == 3 ? null : V(p, k)));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.PassedWithWarnings, report.Outcome);
        Assert.Equal("lane 3: no barcode found, 20/20 printed values OK", report.Lanes[2].Summary);
        Assert.Equal("Passed with warnings: 20 rows checked, 20 barcodes not read", report.Headline);
        Assert.Equal(20, report.Lanes[2].NotRead);
        // the missing lane was retried, with a band to the right of lane 2
        // lane 3's centre now comes from its printed numbers (x 505), so the band starts between lane 2 (300) and it
        Assert.All(pages.Calls.Where(c => c.Bands is not null), c => Assert.InRange(Assert.Single(c.Bands!).Left, 395f, 410f));
        Assert.Equal(20, pages.Calls.Count(c => c.Bands is not null));
    }

    [Fact]
    public void CoveredLanes_AreNotExpected()
    {
        // Row 1 fully covered; lane 2 covered on even rows: no barcode and no number there.
        var csv = Csv(40, 3, (r, k) => r == 1 || (k == 2 && r % 2 == 0));
        var pages = new FakePages(40, (p, _) => Page(p, 3,
            barcode: k => k == 2 && p % 2 == 0 ? null : V(p, k),
            text: k => k == 2 && p % 2 == 0 ? null : V(p, k)));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Equal("lane 2: 19/19 OK", report.Lanes[1].Summary);
        // Rows 2-6 and 36-40 (job and lane 1/3 roll boundaries) plus lane 2's one-row rolls on odd rows 7-35 (15).
        // Lane 2 expects a barcode on the odd checked rows: 3, 5, 7..35, 37, 39 = 19.
        Assert.Equal(25, report.RowsChecked);
        Assert.DoesNotContain(pages.Calls, c => c.Bands is not null);
    }

    [Fact]
    public void TextWrong_Blocks()
    {
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) => Page(p, 3, text: k => k == 1 ? V(p, 2) : V(p, k)));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal("lane 1: 20/20 printed numbers show Kolom_2, expected Kolom_1", report.Lanes[0].Summary);
        Assert.Equal(20, report.Lanes[0].TextWrong);
        Assert.Equal(20, report.Lanes[0].Ok);
        Assert.Equal(new RowProblem(2, 1, V(2, 1), V(2, 2), "text-wrong"), report.Examples[0]);
    }

    [Fact]
    public void RollTextWithOtherValues_DoesNotFoolTextCheck()
    {
        var csv = RealLike();
        // Lane 1 band shows its own number plus a roll text that names the lane 2 value.
        var pages = new FakePages(40, (p, _) =>
        {
            var page = Page(p, 3);
            var words = page.Text.Concat(new[] { new TextRun(V(p, 2), 90), new TextRun("-", 100), new TextRun(V(p, 3), 110) });
            return page with { Text = words.ToList() };
        });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
    }

    [Fact]
    public void TextMissing_IsWarningOnly()
    {
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) => Page(p, 3, text: _ => null));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.PassedWithWarnings, report.Outcome);
        Assert.Equal("Passed with warnings: 20 rows checked, 60 printed numbers not found", report.Headline);
        Assert.Equal("lane 1: 20/20 OK, 20 printed numbers not found", report.Lanes[0].Summary);
        Assert.Equal(20, report.Lanes[0].TextNotRead);
    }

    [Fact]
    public void ModeOff_NotChecked()
    {
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) => Page(p, 3));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Off, Options);

        Assert.Equal(VerificationOutcome.NotChecked, report.Outcome);
        Assert.Equal("Not checked: verification is off", report.Headline);
        Assert.Equal(0, report.RowsChecked);
        Assert.Empty(pages.Calls);
    }

    [Fact]
    public void LanesAssignedByPosition_NotPageWidth()
    {
        var csv = RealLike();
        var centres = new float[] { 60, 260, 460 };
        var pages = new FakePages(40, (p, _) => Page(p, 3, centres: centres, width: 900));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.All(report.Lanes, l => Assert.Equal(20, l.Ok));
    }

    [Fact]
    public void Rolls_ReportsProgress()
    {
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) => Page(p, 3));
        var progress = new List<(int Done, int Total)>();

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options, (d, t) => progress.Add((d, t)));

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Equal(20, report.RowsChecked);
        Assert.Equal(VerificationMode.Rolls, report.Mode);
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (i, 20)), progress);
    }

    [Fact]
    public void SecondBarcodeInLane_LinkedToOtherColumn_Blocks()
    {
        var csv = RealLike();
        // Lane 1 carries a QR with Kolom_1 and, next to it, a Code 128 linked to Kolom_2.
        var pages = new FakePages(40, (p, _) =>
        {
            var page = Page(p, 3);
            var codes = page.Barcodes.Append(new DecodedBarcode(V(p, 2), "CODE_128", 130)).ToList();
            return page with { Barcodes = codes };
        });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal("lane 1: 20/20 barcodes contain Kolom_2, expected Kolom_1", report.Lanes[0].Summary);
        Assert.Equal(20, report.Lanes[0].Wrong);
        Assert.Equal("Kolom_2", report.Lanes[0].ContainsColumn);
        Assert.Equal("lane 2: 20/20 OK", report.Lanes[1].Summary);
        Assert.Equal(new RowProblem(2, 1, V(2, 1), V(2, 2), "wrong"), report.Examples[0]);
    }

    [Fact]
    public void AllRowsCovered_NotChecked()
    {
        var csv = Csv(10, 2, (_, _) => true);
        var pages = new FakePages(10, (p, _) => Page(p, 2, barcode: _ => null, text: _ => null));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.NotChecked, report.Outcome);
        Assert.Equal("No visible barcodes to check: every checked row is covered", report.Headline);
        Assert.Empty(pages.Calls);
    }

    [Fact]
    public void Examples_ListBlockingProblemsBeforeWarnings()
    {
        var csv = RealLike();
        // No printed numbers anywhere (60 warnings), lane 2 barcode wrong on the last row only.
        var pages = new FakePages(40, (p, _) => Page(p, 3,
            barcode: k => p == 40 && k == 2 ? V(p, 3) : V(p, k), text: _ => null));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal(20, report.Examples.Count);
        Assert.Equal(new RowProblem(40, 2, V(40, 2), V(40, 3), "wrong"), report.Examples[0]);
        Assert.All(report.Examples.Skip(1), e => Assert.Equal("text-not-read", e.Kind));
        Assert.Equal(2, report.Examples[1].Row);
    }

    [Fact]
    public void Examples_LaneWithNothingToCompare_AreWarningsNotBlocking()
    {
        // No printed values anywhere and no barcode in lane 3: lanes 1-2 are verified by barcode, lane 3 is not checked.
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) => Page(p, 3, barcode: k => k == 3 ? null : V(p, k), text: _ => null));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.PassedWithWarnings, report.Outcome);
        Assert.Equal(LaneVerifiedBy.NotChecked, report.Lanes[2].VerifiedBy);
        Assert.All(report.Examples, e => Assert.Contains(e.Kind, new[] { "not-read", "text-not-read" }));
    }

    [Fact]
    public void Parallel_SameReportAsSequential()
    {
        var csv = Csv(200, 4, (r, k) => r == 1 || (k == 3 && r % 7 == 0));
        PageReading Read(int p, IReadOnlyList<(float Left, float Right)>? bands) => Page(p, 4,
            barcode: k => k == 3 && p % 7 == 0 ? null
                : p % 13 == 0 && k == 2 && bands is null ? null       // read only on retry
                : p % 17 == 0 && k == 4 ? null                        // never read
                : p % 23 == 0 && k == 1 ? V(p, 2)                     // wrong
                : V(p, k),
            text: k => k == 3 && p % 7 == 0 ? null : p % 11 == 0 ? null : V(p, k));

        var opened = new List<FakePages>();
        Func<IPageInspector> open = () => { var f = new FakePages(200, Read); lock (opened) opened.Add(f); return f; };

        var progress1 = new List<(int, int)>();
        var progress4 = new List<(int, int)>();
        var seq = CsvVerifier.Verify(csv, open, VerificationMode.Rolls, Options, (d, t) => progress1.Add((d, t)), 1);
        var par = CsvVerifier.Verify(csv, open, VerificationMode.Rolls, Options, (d, t) => { lock (progress4) progress4.Add((d, t)); }, 4);
        var single = CsvVerifier.Verify(csv, new FakePages(200, Read), VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, seq.Outcome);
        foreach (var other in new[] { par, single })
        {
            Assert.Equal(seq.Outcome, other.Outcome);
            Assert.Equal(seq.Headline, other.Headline);
            Assert.Equal(seq.RowsChecked, other.RowsChecked);
            Assert.Equal(seq.Lanes, other.Lanes);
            Assert.Equal(seq.Examples, other.Examples);
            Assert.Equal(seq.StaticBarcodes, other.StaticBarcodes);
            Assert.Equal(seq.FixedBarcodes.Select(f => f.Message), other.FixedBarcodes.Select(f => f.Message));
        }
        // Lane 3's rolls between its stans rows (multiples of 7) are at most 6 rows, so every row of them is a
        // boundary row: rows 2-200 minus 28 multiples of 7, plus row 196 (last 5 rows of lanes 1, 2, 4).
        const int total = 172;
        Assert.Equal(total, seq.RowsChecked);
        Assert.Equal(Enumerable.Range(1, total).Select(i => (i, total)), progress1);
        Assert.Equal(Enumerable.Range(1, total).Select(i => (i, total)), progress4);
        Assert.True(opened.Count > 2);
        Assert.All(opened, f => Assert.True(f.Disposed));
    }

    [Fact]
    public void RollTextProblem_BlocksAndIsInHeadline()
    {
        // Lane 1's roll 2 (rows 22-40) is introduced on row 21 with a range shifted by one.
        var csv = Csv(40, 3, (r, _) => r == 1 || r == 21,
            (r, k) => r == 21 && k == 1 ? $"Rol 02 | {V(23, 1)} - {V(41, 1)} | 19 etiketten" : null);
        var pages = new FakePages(40, (p, _) => Page(p, 3));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        var problem = Assert.Single(report.RollProblems);
        Assert.Equal($"lane 1 roll 2: roll text says {V(23, 1)} - {V(41, 1)}, CSV roll runs {V(22, 1)} - {V(40, 1)}", problem);
        Assert.StartsWith("Blocked: lane 1 roll 2: roll text says", report.Headline);
        Assert.Equal($"Blocked: {problem}", report.Headline);
        Assert.Empty(report.RollWarnings);
    }

    [Fact]
    public void RollTextProblems_HeadlineListsFirstThreeThenCount_BeforeLaneSummaries()
    {
        // Every lane's roll 2 is introduced with a wrong range (4 problems); lane 1's barcodes carry Kolom_2.
        var csv = Csv(40, 4, (r, _) => r == 1 || r == 21,
            (r, k) => r == 21 ? $"Rol 02 | {V(23, k)} - {V(41, k)} | 19 etiketten" : null);
        var pages = new FakePages(40, (p, _) => Page(p, 4, barcode: k => k == 1 ? V(p, 2) : V(p, k)));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal(4, report.RollProblems.Count);
        Assert.Equal("Blocked: " + string.Join("; ", report.RollProblems.Take(3)) + "; and 1 more; " + report.Lanes[0].Summary,
            report.Headline);
    }

    [Fact]
    public void RollTextWarning_PassesWithWarning()
    {
        var csv = Csv(40, 3, (r, _) => r == 1 || r == 21, (r, k) => r == 21 && k == 1 ? "" : null);
        var pages = new FakePages(40, (p, _) => Page(p, 3));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.PassedWithWarnings, report.Outcome);
        Assert.Equal(new[] { "lane 1 roll 2 (rows 22–40): no roll text" }, report.RollWarnings);
        Assert.Contains("1 roll text warning", report.Headline);
        Assert.Equal("Passed with warnings: 20 rows checked, 1 roll text warning", report.Headline);
        Assert.Empty(report.RollProblems);
    }

    [Fact]
    public void NoRollTextsAnywhere_PassesWithOneCsvWarning()
    {
        var csv = Csv(40, 3, (r, _) => r == 1 || r == 21, (_, _) => "");
        var pages = new FakePages(40, (p, _) => Page(p, 3));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.PassedWithWarnings, report.Outcome);
        Assert.Equal(new[] { "CSV has no roll texts — roll texts not checked" }, report.RollWarnings);
        Assert.Equal("Passed with warnings: 20 rows checked, 1 roll text warning", report.Headline);
    }

    [Fact]
    public void Report_FallbackRows_FollowsConfig()
    {
        var options = new VerificationOptions { FallbackRows = 7 };
        var plain = CsvVerifier.Verify(Csv(40, 3), new FakePages(40, (p, _) => Page(p, 3)), VerificationMode.Rolls, options);

        Assert.Equal(7, plain.FallbackRows);
        Assert.Equal(14, plain.RowsChecked);
    }

    [Fact]
    public void LaneWithoutStans_InCsvWithStans_Passes()
    {
        // Lanes 1 and 3 have stans rows 1 and 21 with roll texts; lane 2 is printed on every row.
        var csv = Csv(40, 3, (r, k) => k != 2 && (r == 1 || r == 21));
        var pages = new FakePages(40, (p, _) => Page(p, 3));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Empty(report.RollWarnings);
        Assert.Empty(report.RollProblems);
    }

    [Fact]
    public void Report_NamesRowSelection()
    {
        var stans = CsvVerifier.Verify(RealLike(), new FakePages(40, (p, _) => Page(p, 3)), VerificationMode.Rolls, Options);
        var plain = CsvVerifier.Verify(Csv(40, 3), new FakePages(40, (p, _) => Page(p, 3)), VerificationMode.Rolls, Options);

        Assert.Equal(RowSelectionKind.RollBoundaries, stans.Selection);
        Assert.Equal(RowSelectionKind.FirstAndLast, plain.Selection);
        Assert.Null(stans.FallbackRows);
        Assert.Equal(10, plain.FallbackRows);
        Assert.Equal(VerificationOutcome.Passed, plain.Outcome);
        Assert.Empty(plain.RollProblems);
        Assert.Empty(plain.RollWarnings);
    }

    [Fact]
    public void StoredReadings_KeepOnlyRelevantWords()
    {
        var csv = RealLike();
        // Lots of unrelated words on every page must not change the outcome.
        var pages = new FakePages(40, (p, _) =>
        {
            var page = Page(p, 3);
            var noise = Enumerable.Range(0, 200).Select(i => new TextRun($"noise{i}", i * 4f));
            return page with { Text = page.Text.Concat(noise).ToList() };
        });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
    }

    // Weber A17291 / Etiflex S-103096: ZXing (TryHarder) finds an EAN-8 in the printed text or in QR modules on a
    // few pages (32732238, 11196723). Only at 200 dpi, never at 150 or 300 dpi; nothing EAN-like is printed there.
    private static FakePages WithStray(int rows, Func<int, bool> on, string value, string format, float x) =>
        new(rows, (p, _) =>
        {
            var page = Page(p, 3);
            if (!on(p)) return page;
            return page with { Barcodes = page.Barcodes.Append(new DecodedBarcode(value, format, x)).ToList() };
        });

    [Fact]
    public void MisreadInSymbologyTheJobDoesNotUse_IsIgnoredAndCounted()
    {
        var csv = RealLike();
        var pages = WithStray(40, p => p is 2 or 3, "32732238", "EAN_8", 130);

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Equal("lane 1: 20/20 OK", report.Lanes[0].Summary);
        Assert.Equal(0, report.Lanes[0].Wrong);
        Assert.Equal(2, report.IgnoredMisreads);
        Assert.Equal(
            "Passed: 20 rows checked, all barcodes and printed numbers match the CSV (ignored 2 misreads in another symbology)",
            report.Headline);
    }

    [Fact]
    public void NonCsvValueInTheJobsOwnSymbology_StillBlocks()
    {
        var csv = RealLike();
        var pages = WithStray(40, p => p is 2 or 3, "32732238", "Code128", 130);

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal(2, report.Lanes[0].Wrong);
        Assert.Equal(0, report.IgnoredMisreads);
    }

    [Fact]
    public void OtherSymbologyCarryingACsvColumn_IsNotIgnored()
    {
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) =>
        {
            var page = Page(p, 3);
            return page with { Barcodes = page.Barcodes.Append(new DecodedBarcode(V(p, 2), "EAN_8", 130)).ToList() };
        });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal("lane 1: 20/20 barcodes contain Kolom_2, expected Kolom_1", report.Lanes[0].Summary);
    }

    [Fact]
    public void NoBarcodeMatchesTheCsv_NothingIsIgnored()
    {
        var csv = RealLike();
        // Every barcode carries a value that is in no column: no symbology is confirmed, so all of them count.
        var pages = new FakePages(40, (p, _) =>
        {
            var page = Page(p, 3);
            return page with { Barcodes = page.Barcodes.Select(b => b with { Value = "9" + b.Value, Format = "EAN_8" }).ToList() };
        });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.All(report.Lanes, l => Assert.Equal(20, l.Wrong));
        Assert.Equal(0, report.IgnoredMisreads);
    }

    [Fact]
    public void LaneClaimedByMisread_IsRetriedWithOnlyTheJobsSymbologies()
    {
        // Weber A17291 page 6033: ZXing's EAN-8 reader claims lane 3's Code 128 at every resolution (13189471),
        // so the Code 128 is never reported. Decoding with only the job's symbology reads it (51620055).
        var csv = RealLike();
        var pages = new FakePages(40, (p, bands, formats) =>
        {
            var restricted = formats is not null && !formats.Contains("EAN_8");
            return Page(p, 3, barcode: k => k == 3 && p == 5 && !restricted ? null : V(p, k)) is var page && p == 5 && !restricted
                ? page with { Barcodes = page.Barcodes.Append(new DecodedBarcode("13189471", "EAN_8", 500)).ToList() }
                : page;
        });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Equal("lane 3: 20/20 OK", report.Lanes[2].Summary);
        var retry = Assert.Single(pages.Calls, c => c.Bands is not null);
        Assert.Equal(5, retry.Page);
        Assert.Equal(new[] { "Code128" }, retry.Formats);
    }

    // Review probe (fix round 1): a dual-code label whose second barcode, in another symbology, is wired to a
    // value that is no Kolom column. Present on every row, so it is a real barcode, not a misread.
    [Fact]
    public void DualCodeLabel_SecondSymbologyWiredWrongOnEveryRow_Blocks()
    {
        var csv = RealLike();
        var pages = new FakePages(40, (p, _, formats) =>
        {
            var codes = new List<DecodedBarcode>();
            for (var k = 1; k <= 3; k++)
            {
                codes.Add(new DecodedBarcode(V(p, k), "QR_CODE", Centres[k - 1]));
                if (formats is null || formats.Contains("CODE_128"))
                    codes.Add(new DecodedBarcode("ORD" + (5000 + p), "CODE_128", Centres[k - 1] + 40));
            }
            return Page(p, 3) with { Barcodes = codes };
        });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.All(report.Lanes, l => Assert.Equal(20, l.Wrong));
        Assert.Equal(0, report.IgnoredMisreads);
    }

    // The guard: excluded decodes in a lane on at least half of its checked rows are real, like static artwork.
    // Measured misread rates per lane: A17291 Quick 2/20 (lane 1), Full <= 2.6%; Etiflex Full <= 0.12%.
    [Theory]
    [InlineData(9, VerificationOutcome.Passed)]
    [InlineData(10, VerificationOutcome.Blocked)]
    public void OtherSymbologyInALane_IgnoredOnlyWhenSporadic(int rowsWithIt, VerificationOutcome expected)
    {
        var csv = RealLike();
        var checkedRows = RealLikeCheckedRows.ToList();
        var on = checkedRows.Take(rowsWithIt).ToHashSet();
        // A different value per row (one value on half the rows would be static artwork, a separate rule).
        var pages = new FakePages(40, (p, _) =>
        {
            var page = Page(p, 3);
            if (!on.Contains(p)) return page;
            return page with { Barcodes = page.Barcodes.Append(new DecodedBarcode($"327322{p:D2}", "EAN_8", 130)).ToList() };
        });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(expected, report.Outcome);
        Assert.Equal(expected == VerificationOutcome.Passed ? rowsWithIt : 0, report.IgnoredMisreads);
        Assert.Equal(expected == VerificationOutcome.Passed ? 0 : rowsWithIt, report.Lanes[0].Wrong);
    }

    [Fact]
    public void EmptyMiddleCsvRow_IsFlaggedWithoutCrashing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"verif-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, "Kolom_1,pdf_1,omschrijving_1\n" +
            $"{V(1, 1)},leeg.pdf,\n,,\n{V(3, 1)},leeg.pdf,\n");
        var csv = VerificationCsv.Load(path);
        var pages = new FakePages(3, (p, _) => Page(p, 1));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(3, report.CsvRows);
        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Contains(report.Examples, e => e.Row == 2 && e.Expected == "" && e.Kind == "wrong");
        Assert.DoesNotContain(report.Examples, e => e.Row is 1 or 3 && e.Kind == "wrong");
    }

    // ---- Fixed barcodes (addendum 2026-11-24 §4): a non-CSV barcode with one value on at least half of the checked
    // rows blocks until an operator confirms it as fixed artwork.

    private const string Fixed = "ORD5001";

    // Every page as Page(), plus CODE_128 "ORD5001" next to the barcode of the given lanes on the given rows.
    // perLane(row, lane) overrides the lane barcodes (null = not read).
    private static FakePages WithFixed(int rows, Func<int, bool> on, int[] lanes,
        Func<int, int, string?>? perLane = null) =>
        new(rows, (p, _) =>
        {
            var page = Page(p, 3, barcode: perLane is null ? null : k => perLane(p, k));
            if (!on(p)) return page;
            var extra = lanes.Select(k => new DecodedBarcode(Fixed, "CODE_128", Centres[k - 1] + 40));
            return page with { Barcodes = page.Barcodes.Concat(extra).ToList() };
        });

    private static readonly int[] AllLanes = { 1, 2, 3 };

    private static readonly FixedBarcodeApproval MikeApproval =
        new("CODE_128", Fixed, "Mike", new DateTime(2026, 11, 24, 14, 30, 0));

    [Fact]
    public void FixedBarcode_Unconfirmed_Blocks()
    {
        var csv = RealLike();
        var pages = WithFixed(40, _ => true, AllLanes);

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        const string message =
            "extra barcode found in lanes 1–3: CODE_128 'ORD5001', same on every label — is this fixed artwork?";
        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal($"Blocked: {message}", report.Headline);
        var finding = Assert.Single(report.FixedBarcodes);
        Assert.Equal(message, finding.Message);
        Assert.Equal("CODE_128", finding.Symbology);
        Assert.Equal(Fixed, finding.Value);
        Assert.Equal(new[] { 1, 2, 3 }, finding.Lanes);
        Assert.Equal(20, finding.Rows);
        Assert.Null(finding.ConfirmedBy);
        Assert.Null(finding.ConfirmedAt);
        Assert.Equal(VerificationOutcome.Passed, report.OutcomeIfFixedConfirmed);
        Assert.Equal("Passed: 20 rows checked, all barcodes and printed numbers match the CSV", report.HeadlineIfFixedConfirmed);
        Assert.Null(report.HeadlineWithoutFixed);
        Assert.Equal(new[] { Fixed }, report.StaticBarcodes);
        Assert.Empty(report.Notes);
        // Neither wrong nor a misread: the fixed barcode is reported once, as a fixed barcode.
        Assert.All(report.Lanes, l => Assert.Equal("lane " + l.Lane + ": 20/20 OK", l.Summary));
        Assert.Equal(0, report.IgnoredMisreads);
        Assert.Empty(report.Examples);
    }

    // Two label rows without roll structure: the fallback checks both. A non-CSV value on one of them is an odd
    // barcode, not a fixed one, and must stay in the lane check (it cannot be confirmed away).
    [Fact]
    public void TwoRows_OddBarcodeOnOneRow_IsWrong_NotFixed()
    {
        var csv = Csv(2, 3);
        var pages = WithFixed(2, p => p == 1, new[] { 2 });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(2, report.RowsChecked);
        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal(1, report.Lanes[1].Wrong);
        Assert.Contains(report.Examples, e => e.Row == 1 && e.Lane == 2 && e.Kind == "wrong" && e.Actual == Fixed);
        Assert.Empty(report.FixedBarcodes);
        Assert.Empty(report.StaticBarcodes);
        Assert.Null(report.OutcomeIfFixedConfirmed);
        Assert.Null(report.HeadlineIfFixedConfirmed);
    }

    [Fact]
    public void TwoRows_SameExtraBarcodeOnBoth_IsFixed()
    {
        var csv = Csv(2, 3);
        var pages = WithFixed(2, _ => true, new[] { 2 });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        var finding = Assert.Single(report.FixedBarcodes);
        Assert.Equal(2, finding.Rows);
        Assert.Equal(0, report.Lanes[1].Wrong);
        Assert.Equal(VerificationOutcome.Passed, report.OutcomeIfFixedConfirmed);
    }

    [Fact]
    public void FixedBarcode_OnSomeRows_SaysHowMany()
    {
        var csv = RealLike();
        var on = RealLikeCheckedRows.Take(15).ToHashSet();
        var pages = WithFixed(40, on.Contains, new[] { 2 });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        var finding = Assert.Single(report.FixedBarcodes);
        Assert.Equal(
            "extra barcode found in lane 2: CODE_128 'ORD5001', same on 15 of 20 checked labels — is this fixed artwork?",
            finding.Message);
        Assert.Equal(15, finding.Rows);
        Assert.Equal(new[] { 2 }, finding.Lanes);
    }

    [Fact]
    public void FixedBarcode_InLanesApart_ListsThemWithComma()
    {
        var csv = RealLike();
        var pages = WithFixed(40, _ => true, new[] { 1, 3 });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(
            "extra barcode found in lanes 1, 3: CODE_128 'ORD5001', same on every label — is this fixed artwork?",
            Assert.Single(report.FixedBarcodes).Message);
    }

    [Fact]
    public void FixedBarcode_Approved_PassesWithNote()
    {
        var csv = RealLike();
        var pages = WithFixed(40, _ => true, AllLanes);

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options, approvals: new[] { MikeApproval });

        const string note = "fixed barcode CODE_128 'ORD5001' confirmed by Mike on 2026-11-24";
        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Equal("Passed: 20 rows checked, all barcodes and printed numbers match the CSV", report.Headline);
        Assert.Equal(new[] { note }, report.Notes);
        var finding = Assert.Single(report.FixedBarcodes);
        Assert.Equal(note, finding.Message);
        Assert.Equal("Mike", finding.ConfirmedBy);
        Assert.Equal(MikeApproval.ConfirmedAt, finding.ConfirmedAt);
        Assert.Null(report.OutcomeIfFixedConfirmed);
        Assert.Null(report.HeadlineIfFixedConfirmed);
        Assert.Equal(new[] { Fixed }, report.StaticBarcodes);
    }

    // Confirmations are stored in UTC; the note names the server's local day, so a confirmation just after local
    // midnight is not dated the day before.
    [Fact]
    public void ConfirmationNote_UsesLocalDate()
    {
        var plusOne = TimeZoneInfo.CreateCustomTimeZone("UTC+1", TimeSpan.FromHours(1), "UTC+1", "UTC+1");
        var justAfterMidnight = new DateTime(2026, 11, 23, 23, 30, 0, DateTimeKind.Utc);

        Assert.Equal("fixed barcode CODE_128 'ORD5001' confirmed by Mike on 2026-11-24",
            FixedBarcodeNote.Confirmed("CODE_128", Fixed, "Mike", justAfterMidnight, plusOne));
        // SQLite hands the stored UTC value back unspecified: still read as UTC.
        Assert.Equal("fixed barcode CODE_128 'ORD5001' confirmed by Mike on 2026-11-24",
            FixedBarcodeNote.Confirmed("CODE_128", Fixed, "Mike", DateTime.SpecifyKind(justAfterMidnight, DateTimeKind.Unspecified), plusOne));
    }

    [Fact]
    public void FixedBarcode_Approved_NoteHasServerLocalDate()
    {
        var csv = RealLike();
        var at = new DateTime(2026, 11, 23, 23, 30, 0, DateTimeKind.Utc);
        var approval = MikeApproval with { ConfirmedAt = DateTime.SpecifyKind(at, DateTimeKind.Unspecified) };

        var report = CsvVerifier.Verify(csv, WithFixed(40, _ => true, AllLanes), VerificationMode.Rolls, Options,
            approvals: new[] { approval });

        var localDay = TimeZoneInfo.ConvertTimeFromUtc(at, TimeZoneInfo.Local).ToString("yyyy-MM-dd");
        Assert.Equal(new[] { $"fixed barcode CODE_128 'ORD5001' confirmed by Mike on {localDay}" }, report.Notes);
    }

    [Fact]
    public void FixedBarcode_Approved_ViaParallelOverload()
    {
        var csv = RealLike();
        var report = CsvVerifier.Verify(csv, () => WithFixed(40, _ => true, AllLanes), VerificationMode.Rolls, Options,
            maxDegreeOfParallelism: 2, approvals: new[] { MikeApproval });

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Equal("Mike", Assert.Single(report.FixedBarcodes).ConfirmedBy);
    }

    [Theory]
    [InlineData("QR_CODE", Fixed)]
    [InlineData("code_128", Fixed)]
    [InlineData("CODE_128", "ord5001")]
    public void FixedBarcode_ApprovalForOtherSymbologyOrValue_StillBlocks(string symbology, string value)
    {
        var csv = RealLike();
        var pages = WithFixed(40, _ => true, AllLanes);

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options,
            approvals: new[] { new FixedBarcodeApproval(symbology, value, "Mike", new DateTime(2026, 11, 24)) });

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Null(Assert.Single(report.FixedBarcodes).ConfirmedBy);
        Assert.Empty(report.Notes);
    }

    [Fact]
    public void FixedBarcode_PlusWrongLane_NoReleaseOutcome()
    {
        var csv = RealLike();
        // Lane 2's barcode carries Kolom_1.
        var pages = WithFixed(40, _ => true, AllLanes, perLane: (p, k) => k == 2 ? V(p, 1) : V(p, k));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Single(report.FixedBarcodes);
        Assert.Equal("Blocked: lane 2: 20/20 barcodes contain Kolom_1, expected Kolom_2; "
            + report.FixedBarcodes[0].Message, report.Headline);
        Assert.Null(report.OutcomeIfFixedConfirmed);
        Assert.Null(report.HeadlineIfFixedConfirmed);
        Assert.Equal("Blocked: lane 2: 20/20 barcodes contain Kolom_1, expected Kolom_2", report.HeadlineWithoutFixed);
    }

    [Fact]
    public void FixedBarcode_PlusRollTextProblem_NoReleaseOutcome()
    {
        // Lane 1's roll 2 is introduced with a range shifted by one (see RollTextProblem_BlocksAndIsInHeadline).
        var csv = Csv(40, 3, (r, _) => r == 1 || r == 21,
            (r, k) => r == 21 && k == 1 ? $"Rol 02 | {V(23, 1)} - {V(41, 1)} | 19 etiketten" : null);
        var pages = WithFixed(40, _ => true, AllLanes);

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Single(report.RollProblems);
        Assert.Single(report.FixedBarcodes);
        Assert.Equal($"Blocked: {report.RollProblems[0]}; {report.FixedBarcodes[0].Message}", report.Headline);
        Assert.Null(report.OutcomeIfFixedConfirmed);
        Assert.Null(report.HeadlineIfFixedConfirmed);
        Assert.Equal($"Blocked: {report.RollProblems[0]}", report.HeadlineWithoutFixed);
    }

    [Fact]
    public void FixedBarcode_PlusNotReadWarning_ReleaseIsPassedWithWarnings()
    {
        var csv = RealLike();
        var pages = WithFixed(40, _ => true, AllLanes, perLane: (p, k) => p == 3 && k == 2 ? null : V(p, k));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal(VerificationOutcome.PassedWithWarnings, report.OutcomeIfFixedConfirmed);
        Assert.Equal("Passed with warnings: 20 rows checked, 1 barcode not read", report.HeadlineIfFixedConfirmed);
    }

    [Fact]
    public void FixedBarcode_Approved_ButWrongLane_StillBlocksWithNote()
    {
        var csv = RealLike();
        var pages = WithFixed(40, _ => true, AllLanes, perLane: (p, k) => k == 2 ? V(p, 1) : V(p, k));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options, approvals: new[] { MikeApproval });

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal("Blocked: lane 2: 20/20 barcodes contain Kolom_1, expected Kolom_2", report.Headline);
        Assert.Equal(new[] { "fixed barcode CODE_128 'ORD5001' confirmed by Mike on 2026-11-24" }, report.Notes);
        Assert.Null(report.OutcomeIfFixedConfirmed);
    }

    [Fact]
    public void VariableNonCsvBarcode_StillWrong()
    {
        var csv = RealLike();
        // Another symbology in lane 2 on every row, a different non-CSV value per row: a real barcode wired wrong.
        var pages = new FakePages(40, (p, _) =>
        {
            var page = Page(p, 3);
            return page with { Barcodes = page.Barcodes.Append(new DecodedBarcode("ORD" + (5000 + p), "CODE_128", 340)).ToList() };
        });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal(20, report.Lanes[1].Wrong);
        Assert.Empty(report.FixedBarcodes);
        Assert.Empty(report.StaticBarcodes);
        Assert.Null(report.OutcomeIfFixedConfirmed);
    }

    [Fact]
    public void SporadicMisread_StillIgnored()
    {
        var csv = RealLike();
        var pages = WithStray(40, p => p is 2 or 3, "32732238", "EAN_8", 130);

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Equal(2, report.IgnoredMisreads);
        Assert.Empty(report.FixedBarcodes);
        Assert.Null(report.OutcomeIfFixedConfirmed);
    }

    [Fact]
    public void FixedBarcode_AndSporadicMisread_HeadlinesKeepTheMisreadCount()
    {
        var csv = RealLike();
        var pages = new FakePages(40, (p, _) =>
        {
            var page = Page(p, 3);
            var codes = page.Barcodes.Append(new DecodedBarcode(Fixed, "CODE_128", 340));
            if (p is 2 or 3) codes = codes.Append(new DecodedBarcode("32732238", "EAN_8", 130));
            return page with { Barcodes = codes.ToList() };
        });

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal(2, report.IgnoredMisreads);
        Assert.Equal("Blocked: " + report.FixedBarcodes.Single().Message + " (ignored 2 misreads in another symbology)",
            report.Headline);
        Assert.Equal("Passed: 20 rows checked, all barcodes and printed numbers match the CSV"
            + " (ignored 2 misreads in another symbology)", report.HeadlineIfFixedConfirmed);
    }

    // ---------- Stage 1 (2026-12-04): determine the barcode first, text-only lanes, parts, url payloads ----------

    // A CSV with named columns per lane; cells(r, k) returns the lane's cells in header order.
    private static VerificationCsv NamedCsv(string[] laneColumns, int rows, int lanes, Func<int, int, string[]> cells)
    {
        var sb = new StringBuilder(string.Join(",", Enumerable.Range(1, lanes).SelectMany(k => laneColumns.Select(c => $"{c}_{k}"))));
        sb.Append('\n');
        for (var r = 1; r <= rows; r++)
            sb.Append(string.Join(",", Enumerable.Range(1, lanes).SelectMany(k => cells(r, k)))).Append('\n');
        var path = Path.Combine(Path.GetTempPath(), $"verif-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, sb.ToString());
        return VerificationCsv.Load(path);
    }

    private static bool Cover(int r) => r == 1 || r == 21;

    [Fact]
    public void LaneFindings_NameTheDeterminedTypeAndEvidence()
    {
        var report = CsvVerifier.Verify(RealLike(), new FakePages(40, (p, _) => Page(p, 3)), VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.All(report.Lanes, l =>
        {
            Assert.Equal(new[] { "Code128" }, l.Symbologies);
            Assert.Equal(LaneVerifiedBy.Both, l.VerifiedBy);
            Assert.Null(l.NotCheckedReason);
        });
    }

    [Fact]
    public void TextOnlyJob_PassesVerifiedByText()
    {
        var report = CsvVerifier.Verify(RealLike(), new FakePages(40, (p, _) => Page(p, 3, barcode: _ => null)),
            VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.All(report.Lanes, l => { Assert.Equal(LaneVerifiedBy.Text, l.VerifiedBy); Assert.Empty(l.Symbologies); Assert.Equal(0, l.NotRead); });
    }

    [Fact]
    public void TextOnlyLane_WrongValueAtTheTextPosition_Blocks()
    {
        // Row 36 shows another number of the same shape where lane 1's number belongs (a wrong digit).
        var pages = new FakePages(40, (p, _) => Page(p, 3, barcode: _ => null,
            text: k => p == 36 && k == 1 ? (1_001_000 + p).ToString() : V(p, k)));

        var report = CsvVerifier.Verify(RealLike(), pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal(1, report.Lanes[0].TextWrong);
        Assert.Contains(report.Examples, e => e.Row == 36 && e.Lane == 1 && e.Kind == "text-wrong");
    }

    [Fact]
    public void LaneWithoutBarcodeWhileOthersHaveOne_WarnsAndIsVerifiedByText()
    {
        var pages = new FakePages(40, (p, _) => Page(p, 3, barcode: k => k == 3 ? null : V(p, k)));

        var report = CsvVerifier.Verify(RealLike(), pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.PassedWithWarnings, report.Outcome);
        Assert.Equal(LaneVerifiedBy.Text, report.Lanes[2].VerifiedBy);
        Assert.StartsWith("lane 3: no barcode found", report.Lanes[2].Summary);
    }

    [Fact]
    public void LaneWithNothingToCompare_IsNotChecked_JobPassesWithWarnings()
    {
        var pages = new FakePages(40, (p, _) => Page(p, 3, barcode: k => k == 3 ? null : V(p, k), text: k => k == 3 ? null : V(p, k)));

        var report = CsvVerifier.Verify(RealLike(), pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.PassedWithWarnings, report.Outcome);
        Assert.Equal(LaneVerifiedBy.NotChecked, report.Lanes[2].VerifiedBy);
        Assert.NotNull(report.Lanes[2].NotCheckedReason);
        Assert.Contains("lane 3 not checked", report.Headline);
    }

    [Fact]
    public void NoLaneVerifiable_IsNotChecked()
    {
        // The first row's values are on the page (ownership holds), every other row shows nothing usable.
        var pages = new FakePages(40, (p, _) => p == 2 ? Page(p, 3, barcode: _ => null) : Page(p, 3, barcode: _ => null, text: _ => null));

        var report = CsvVerifier.Verify(RealLike(), pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.NotChecked, report.Outcome);
        Assert.Equal(NotCheckedReasons.NothingVerifiable, report.NotCheckedReason);
        Assert.StartsWith("Not checked:", report.Headline);
    }

    [Fact]
    public void TypeMatchingOnTwoRowsOnly_DoesNotBecomeTheLaneType()
    {
        // A lenient reader decodes lane 1's value on two rows; the lane is still a text lane, not a barcode lane.
        var pages = new FakePages(40, (p, _) =>
        {
            var page = Page(p, 3, barcode: _ => null);
            return p is 3 or 4 ? page with { Barcodes = new[] { new DecodedBarcode(V(p, 1), "CODABAR", 100) } } : page;
        });

        var report = CsvVerifier.Verify(RealLike(), pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Empty(report.Lanes[0].Symbologies);
        Assert.Equal(LaneVerifiedBy.Text, report.Lanes[0].VerifiedBy);
    }

    [Fact]
    public void Discovery_TriesEveryTypeOnAtMostTenRows_ThenReadsWithTheDeterminedType()
    {
        var pages = new FakePages(40, (p, _) => Page(p, 3));

        CsvVerifier.Verify(RealLike(), pages, VerificationMode.Rolls, Options);

        var determined = pages.Calls.Where(c => c.Formats is { Count: 1 } f && f.Contains("Code128") && c.Bands is null).ToList();
        Assert.Equal(10, determined.Count); // 20 checked rows: 10 discovery rows, the other 10 with the determined type
        Assert.Equal(RealLikeCheckedRows.Skip(10), determined.Select(c => c.Page).OrderBy(x => x));
    }

    [Fact]
    public void ValuePrintedInParts_Passes()
    {
        var csv = NamedCsv(new[] { "Kolom", "hoofdtekst", "pdf", "datum" }, 40, 2,
            (r, k) => new[] { $"P{r:D3}{k} - {k}.03.27", $"P{r:D3}{k}", Cover(r) ? "stans.pdf" : "leeg.pdf", $"{k}.03.27" });
        var pages = new FakePages(40, (p, _) => new PageReading(p, 800, Array.Empty<DecodedBarcode>(),
            Enumerable.Range(1, 2).SelectMany(k => new[] { new TextRun($"P{p:D3}{k}", Centres[k - 1]), new TextRun($"{k}.03.27", Centres[k - 1] + 10) }).ToList()));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal("Passed with warnings: 20 rows checked, 1 roll text warning", report.Headline); // no roll texts in the fixture
        Assert.All(report.Lanes, l => Assert.Equal(LaneVerifiedBy.Text, l.VerifiedBy));
    }

    [Fact]
    public void ValuePrintedInParts_LanesSwapped_Blocks()
    {
        var csv = NamedCsv(new[] { "Kolom", "pdf" }, 40, 2,
            (r, k) => new[] { $"P{r:D3}{k} - {k}.03.27", Cover(r) ? "stans.pdf" : "leeg.pdf" });
        // Lane 1 prints lane 2's parts and vice versa.
        var pages = new FakePages(40, (p, _) => new PageReading(p, 800, Array.Empty<DecodedBarcode>(),
            Enumerable.Range(1, 2).SelectMany(k => { var o = 3 - k; return new[] { new TextRun($"P{p:D3}{o}", Centres[k - 1]), new TextRun($"{o}.03.27", Centres[k - 1] + 10) }; }).ToList()));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.True(report.Lanes[0].TextWrong > 0);
    }

    [Fact]
    public void FirstRowSharesOnlyADateWithThePage_DoesNotBelong()
    {
        var csv = NamedCsv(new[] { "Kolom", "pdf" }, 40, 1, (r, _) => new[] { $"H{r:D3} - 18.03.27", Cover(r) ? "stans.pdf" : "leeg.pdf" });
        var pages = new FakePages(40, (p, _) => new PageReading(p, 800, Array.Empty<DecodedBarcode>(),
            new[] { new TextRun($"P{p:D3}", 100), new TextRun("18.03.27", 110) }));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.StartsWith("CSV does not belong to this PDF", report.Headline);
    }

    private static VerificationCsv UrlCsv() => NamedCsv(new[] { "Kolom", "url", "pdf", "omschrijving" }, 40, 2,
        (r, k) => new[] { $"C{r:D3}{k}", $"https://x.nl/q/C{r:D3}{k}", Cover(r) ? "stans.pdf" : "leeg.pdf", "" });

    private static PageReading UrlPage(int p, Func<int, string>? url = null) => new(p, 800,
        Enumerable.Range(1, 2).Select(k => new DecodedBarcode(url?.Invoke(k) ?? $"https://x.nl/q/C{p:D3}{k}", "QR_CODE", Centres[k - 1])).ToList(),
        Enumerable.Range(1, 2).Select(k => new TextRun($"C{p:D3}{k}", Centres[k - 1] + 5)).ToList());

    [Fact]
    public void QrHoldsTheUrlColumn_Passes()
    {
        var report = CsvVerifier.Verify(UrlCsv(), new FakePages(40, (p, _) => UrlPage(p)), VerificationMode.Rolls, Options);

        // The fixture has no roll texts: the CSV-level warning is the only one.
        Assert.Equal("Passed with warnings: 20 rows checked, 1 roll text warning", report.Headline);
        Assert.All(report.Lanes, l => Assert.Equal(LaneVerifiedBy.Both, l.VerifiedBy));
    }

    [Fact]
    public void QrWithWrongUrl_TextRight_Blocks()
    {
        // url shifted by one row: the printed code is right, the QR is not.
        var pages = new FakePages(40, (p, _) => UrlPage(p, k => p == 2 ? $"https://x.nl/q/C{p:D3}{k}" : $"https://x.nl/q/C{p - 1:D3}{k}"));

        var report = CsvVerifier.Verify(UrlCsv(), pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.True(report.Lanes[0].Wrong > 0);
    }

    [Fact]
    public void BarcodeWiredToAnotherColumnOnEveryRow_Blocks_EvenThoughTheTextIsRight()
    {
        var csv = NamedCsv(new[] { "Kolom", "hoofdtekst", "pdf" }, 40, 2,
            (r, k) => new[] { $"K{r:D3}{k}", $"H{r:D3}{k}", Cover(r) ? "stans.pdf" : "leeg.pdf" });
        var pages = new FakePages(40, (p, _) => new PageReading(p, 800,
            Enumerable.Range(1, 2).Select(k => new DecodedBarcode($"H{p:D3}{k}", "CODE_128", Centres[k - 1])).ToList(),
            Enumerable.Range(1, 2).Select(k => new TextRun($"K{p:D3}{k}", Centres[k - 1] + 5)).ToList()));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal("hoofdtekst_1", report.Lanes[0].ContainsColumn);
    }

    // A sticker sheet: 4 lanes in 2 rows of 2 (lanes 1 and 3 share a column, as do 2 and 4; Kerstman A23129).
    private static readonly float[] GridX = { 100, 300, 100, 300 };

    private static PageReading GridPage(int p, Func<int, string>? barcode = null) => new(p, 800,
        Enumerable.Range(1, 4).Select(k => new DecodedBarcode(barcode?.Invoke(k) ?? V(p, k), "QR_CODE", GridX[k - 1])).ToList(),
        Enumerable.Range(1, 4).Select(k => new TextRun(V(p, k), GridX[k - 1] + 5)).ToList());

    [Fact]
    public void GridLayout_ValuesAreCheckedPerPage_AndTheReportSaysSo()
    {
        var report = CsvVerifier.Verify(RealLike(4), new FakePages(40, (p, _) => GridPage(p)), VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Contains(report.Notes, n => n.StartsWith("labels in a grid"));
        Assert.All(report.Lanes, l => Assert.Equal(20, l.Ok));
    }

    [Fact]
    public void GridLayout_ValuesOfAnotherRow_Block()
    {
        var pages = new FakePages(40, (p, _) => p == 2 ? GridPage(p) : GridPage(p, k => V(p - 1, k)));

        var report = CsvVerifier.Verify(RealLike(4), pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.All(report.Lanes, l => Assert.True(l.Wrong > 0));
    }

    // ---------- final review fixes ----------

    [Fact]
    public void BarcodesReadableOnlyOnTheHighResolutionRetry_WithWrongValues_Block()
    {
        // Small codes: nothing at 200 dpi, wrong values at 300 dpi (bands); the printed numbers are right.
        var pages = new FakePages(40, (p, bands) => Page(p, 3,
            barcode: k => bands is null ? null : "9" + V(p, k)));

        var report = CsvVerifier.Verify(RealLike(), pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.All(report.Lanes, l => Assert.True(l.Wrong > 0));
    }

    [Fact]
    public void GridLayout_LaneWiredToItsNeighboursValue_Blocks()
    {
        var pages = new FakePages(40, (p, _) => GridPage(p, k => k == 3 ? V(p, 4) : V(p, k)));

        var report = CsvVerifier.Verify(RealLike(4), pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.True(report.Lanes[2].Wrong > 0);
        Assert.Equal("Kolom_4", report.Lanes[2].ContainsColumn);
    }

    [Fact]
    public void TextOnlyLane_WiredToAnotherColumnOnEveryRow_Blocks()
    {
        var csv = NamedCsv(new[] { "Kolom", "alt", "pdf" }, 40, 2,
            (r, k) => new[] { $"1{r:D4}{k}", $"9{r:D4}{k}", Cover(r) ? "stans.pdf" : "leeg.pdf" });
        // Lane 1 prints its value; lane 2 prints its alt_2 value on every row.
        var pages = new FakePages(40, (p, _) => new PageReading(p, 800, Array.Empty<DecodedBarcode>(), new[]
        {
            new TextRun($"1{p:D4}1", Centres[0]), new TextRun($"9{p:D4}2", Centres[1])
        }));

        var report = CsvVerifier.Verify(csv, pages, VerificationMode.Rolls, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.True(report.Lanes[1].TextWrong > 0);
        Assert.Contains("alt_2", report.Lanes[1].Summary);
    }
}

