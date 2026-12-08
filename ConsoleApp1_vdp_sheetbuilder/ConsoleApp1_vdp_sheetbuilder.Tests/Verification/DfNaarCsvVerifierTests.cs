using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public sealed class DfNaarCsvVerifierTests
{
    private const int OrderedCount = 12;
    private const int LastClose = 16;
    private const int PageCount = 17;
    private const float LaneWidth = 210;
    private const string Order = "A90001";
    private static readonly string[] EanValues = ["96385074", "12345670"];
    private static readonly VerificationOptions Options = new();

    [Fact]
    public void Standard_NumberedRolls_CheckBothClosingLabelsAndTheFirstAndLastFiveNumbers()
    {
        using var pages = new FakePages(PageCount, row => Page(row));

        var report = DfNaarCsvVerifier.Verify(Data(), pages, Order, Options);

        Assert.Equal(VerificationOutcome.Passed, report.Outcome);
        Assert.Equal(12, report.RowsChecked);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 9, 10, 11, 12, 13, LastClose },
            pages.ReadRows.Distinct().Order().ToArray());
        Assert.Equal(2, report.Lanes.Count);
        Assert.Empty(report.Examples);
    }

    [Fact]
    public void NumberFromOtherLane_BlocksEvenWhenTheClosingLabelsAreCorrect()
    {
        using var pages = new FakePages(PageCount, row => Page(row, swapLanes: row == 2));

        var report = DfNaarCsvVerifier.Verify(Data(), pages, Order, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Contains(report.Examples, example => example.Row == 2 && example.Lane == 1);
        Assert.Contains(report.Examples, example => example.Row == 2 && example.Lane == 2);
    }

    [Fact]
    public void TheSameArtworkListingEveryExpectedNumber_IsNotEvidenceOfVariableNumbering()
    {
        var artwork = Enumerable.Range(1, 2).SelectMany(lane =>
            Enumerable.Range(2, OrderedCount).Select(row =>
                new TextRun(Number(lane, row), (lane - 1) * LaneWidth + 18 + (row - 2) * 15))).ToArray();
        using var pages = new FakePages(PageCount,
            row => row is >= 2 and <= 13 ? Page(row) with { Text = artwork } : Page(row));

        var report = DfNaarCsvVerifier.Verify(Data(), pages, Order, Options);

        Assert.Equal(VerificationOutcome.NotChecked, report.Outcome);
        Assert.Equal(12, report.RowsChecked);
        Assert.All(report.Lanes, lane => Assert.True(lane.TextNotRead > 0));
    }

    [Fact]
    public void ClosingCountAtEndOfRoll_BlocksWhenItDiffersFromTheOrder()
    {
        using var pages = new FakePages(PageCount, row => Page(row, wrongCount: row == LastClose));

        var report = DfNaarCsvVerifier.Verify(Data(), pages, Order, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Contains(report.Examples, example => example.Row == LastClose && example.Lane == 1);
    }

    [Fact]
    public void WrongClosingQr_BlocksAgainstTrustedOrderNumber()
    {
        using var pages = new FakePages(PageCount, row => Page(row, qrOrder: "A99999"));

        var report = DfNaarCsvVerifier.Verify(Data(), pages, Order, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Contains(report.Examples, example => example.Row is 1 or LastClose && example.Actual == "A99999");
    }

    [Theory]
    [InlineData(null, VerificationOutcome.Passed)]
    [InlineData("73513537", VerificationOutcome.Blocked)]
    public void Engelvaart_ChecksEan8AgainstSluitbarcode(string? wrongEan, VerificationOutcome expected)
    {
        using var pages = new FakePages(PageCount, row => Page(row, engelvaart: true, wrongEan: wrongEan));

        var report = DfNaarCsvVerifier.Verify(Data(), pages, Order, Options);

        Assert.Equal(expected, report.Outcome);
        if (wrongEan is not null)
            Assert.Contains(report.Examples, example => example.Row is 1 or LastClose && example.Actual == wrongEan);
    }

    [Fact]
    public void WithoutLabelNumberColumn_DoesNotClaimFullVerification()
    {
        using var pages = new FakePages(PageCount, row => Page(row, numbered: false));

        var report = DfNaarCsvVerifier.Verify(Data(numbered: false), pages, Order, Options);

        Assert.Equal(VerificationOutcome.NotChecked, report.Outcome);
        Assert.Equal(2, report.RowsChecked);
        Assert.Equal(new[] { 1, LastClose }, pages.ReadRows.Distinct().Order().ToArray());
    }

    [Fact]
    public void LegacyWithoutExplicitRollMarkers_DoesNotSampleArbitraryArtwork()
    {
        var csv = new DfNaarCsvData(
            ["pdf_1", "omschrijving_1", "Artnr_1", "sluitbarcode_1"],
            new[] { new[] { "leeg.pdf", "Kalibratie", "", "00000000" },
                    new[] { "artwork.pdf", "", "ART", "00000000" } });
        using var pages = new FakePages(2, row => new PageReading(row, LaneWidth, [], []));

        var report = DfNaarCsvVerifier.Verify(csv, pages, Order, Options);

        Assert.Equal(VerificationOutcome.NotChecked, report.Outcome);
        Assert.Equal(0, report.RowsChecked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyRollMarker_EvenWhenItsTextMatches_ProvidesOnlyPartialCoverage(bool visible)
    {
        var csv = new DfNaarCsvData(
            ["pdf_1", "omschrijving_1", "Artnr_1", "sluitbarcode_1"],
            new[] { new[] { "leeg.pdf", "Test | Rol 1 | 1 etiketten", "", "00000000" },
                    new[] { "artwork.pdf", "", "ART", "00000000" } });
        var markerWords = new List<TextRun>();
        if (visible)
        {
            Append(markerWords, LaneWidth / 2, "Rol", "1", "|", "1", "etiketten");
        }
        using var pages = new FakePages(2, row => new PageReading(row, LaneWidth, [], row == 1 ? markerWords : []));

        var report = DfNaarCsvVerifier.Verify(csv, pages, Order, Options);

        Assert.Equal(VerificationOutcome.NotChecked, report.Outcome);
        Assert.Equal(DfNaarCsvVerifier.LegacyReason, report.NotCheckedReason);
        Assert.Equal(1, report.RowsChecked);
        Assert.Equal(new[] { 1 }, pages.ReadRows.Distinct().Order().ToArray());
        var lane = Assert.Single(report.Lanes);
        Assert.Equal(visible ? LaneVerifiedBy.Text : LaneVerifiedBy.NotChecked, lane.VerifiedBy);
        Assert.Equal(visible ? 0 : 1, lane.TextNotRead);
        if (visible) Assert.Contains("1/1", report.Headline);
    }

    [Fact]
    public void DifferentPdfAndCsvRowCounts_BlockBeforeReadingAnyPage()
    {
        using var pages = new FakePages(PageCount - 1, row => Page(row));

        var report = DfNaarCsvVerifier.Verify(Data(), pages, Order, Options);

        Assert.Equal(VerificationOutcome.Blocked, report.Outcome);
        Assert.Equal(PageCount, report.CsvRows);
        Assert.Equal(PageCount - 1, report.PdfPages);
        Assert.Equal(0, report.RowsChecked);
        Assert.Empty(pages.ReadRows);
    }

    [Fact]
    public void AClosingPdfWithoutTheMatchingEndCannotPass()
    {
        using var pages = new FakePages(PageCount, row => Page(row));

        var report = DfNaarCsvVerifier.Verify(Data(wrongClosingPair: true), pages, Order, Options);

        Assert.NotEqual(VerificationOutcome.Passed, report.Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ArtworkOutsideModernRolls_DoesNotPass(bool before)
    {
        using var pages = new FakePages(PageCount + (before ? 1 : 0),
            row => before && row == 1 ? new PageReading(row, 2 * LaneWidth, [], []) : Page(row - (before ? 1 : 0)));

        var report = DfNaarCsvVerifier.Verify(Data(strayArtwork: before ? "before" : "after"), pages, Order, Options);

        Assert.Equal(VerificationOutcome.NotChecked, report.Outcome);
    }

    [Theory]
    [InlineData(false, VerificationOutcome.Passed)]
    [InlineData(true, VerificationOutcome.NotChecked)]
    public void OnlyTheProvenMirroredCalibrationDoesNotReduceCoverage(bool noisy, VerificationOutcome expected)
    {
        const int calibrationRows = 11;
        using var pages = new FakePages(PageCount + 2 * calibrationRows,
            row => row > calibrationRows && row <= PageCount + calibrationRows
                ? Page(row - calibrationRows) : new PageReading(row, 2 * LaneWidth, [], []));

        var report = DfNaarCsvVerifier.Verify(Data(calibration: true, noisyCalibration: noisy), pages, Order, Options);

        Assert.Equal(expected, report.Outcome);
        if (!noisy)
        {
            Assert.Equal(12, report.RowsChecked);
            Assert.All(pages.ReadRows, row => Assert.InRange(row, calibrationRows + 1, calibrationRows + LastClose));
        }
    }

    private static DfNaarCsvData Data(bool numbered = true, bool wrongClosingPair = false, string? strayArtwork = null,
        bool calibration = false, bool noisyCalibration = false)
    {
        var columns = numbered
            ? new[] { "pdf", "omschrijving", "Artnr", "sluitbarcode", "etiketnummer" }
            : new[] { "pdf", "omschrijving", "Artnr", "sluitbarcode" };
        var header = Enumerable.Range(1, 2).SelectMany(lane => columns.Select(column => $"{column}_{lane}")).ToArray();
        var rows = new List<string[]>();
        for (var row = 1; row <= PageCount; row++)
        {
            var cells = new List<string>();
            for (var lane = 1; lane <= 2; lane++)
            {
                var close = row is 1 or LastClose;
                var roll = wrongClosingPair && lane == 1 && row == LastClose ? 9 : lane;
                var background = close ? $"sluitetiket_rol_{roll}.pdf"
                    : row == 15 ? "stans.pdf" : row == 17 ? "leeg.pdf" : "artwork.pdf";
                var description = close ? $"Testartikel | Rol {roll} | {OrderedCount} etiketten" : "";
                cells.AddRange([background, description, row is >= 2 and <= 14 ? "ART" : "", EanValues[lane - 1]]);
                if (numbered)
                    cells.Add(row is >= 2 and <= 13 ? Number(lane, row) : "");
            }
            rows.Add(cells.ToArray());
        }
        if (strayArtwork == "before")
            rows.Insert(0, ["orphan.pdf", "", "ART", EanValues[0], "", "leeg.pdf", "", "", EanValues[1], ""]);
        if (strayArtwork == "after")
            rows[^1][0] = "orphan.pdf";
        if (calibration)
        {
            string[] CalibrationCopy(string[] source, bool stencil = false)
            {
                var copy = source.ToArray();
                for (var lane = 0; lane < 2; lane++)
                {
                    if (stencil) copy[lane * columns.Length] = "stans.pdf";
                    if (numbered) copy[lane * columns.Length + 4] = "";
                }
                return copy;
            }

            var live = rows.Skip(1).Take(3).Select(row => CalibrationCopy(row)).ToArray();
            var stencil = rows.Take(7).Select(row => CalibrationCopy(row, stencil: true)).ToArray();
            var prefix = new[] { CalibrationCopy(rows[0]) }.Concat(live).Concat(stencil);
            var suffix = stencil.Concat(live.Select(row => row.ToArray())).Append(CalibrationCopy(rows[^2]));
            rows = prefix.Concat(rows).Concat(suffix).ToList();
            if (noisyCalibration) rows[^3][0] = "unexpected.pdf";
        }
        return new DfNaarCsvData(header, rows);
    }

    private static PageReading Page(int row, bool numbered = true, bool swapLanes = false, bool wrongCount = false,
        string qrOrder = Order, bool engelvaart = false, string? wrongEan = null)
    {
        var words = new List<TextRun>();
        var codes = new List<DecodedBarcode>();
        for (var lane = 1; lane <= 2; lane++)
        {
            var centre = (lane - .5f) * LaneWidth;
            if (row is 1 or LastClose)
            {
                Append(words, centre, "Rol", engelvaart ? $"{lane:00}" : lane.ToString());
                var countText = (OrderedCount + (wrongCount && lane == 1 ? 1 : 0)).ToString();
                if (engelvaart) Append(words, centre, countText, "netto", "besteld");
                else Append(words, centre, "Netto", "besteld:", countText, "etiketten");
                if (numbered)
                {
                    Append(words, centre, "Beginnummer:", Number(lane, 2));
                    Append(words, centre, "Eindnummer:", Number(lane, 13));
                }
                if (engelvaart)
                    codes.Add(new DecodedBarcode(wrongEan ?? EanValues[lane - 1], "EAN_8", centre));
                else
                {
                    Append(words, centre, qrOrder);
                    codes.Add(new DecodedBarcode(qrOrder, "QR_CODE", centre + 55));
                }
            }
            else if (numbered && row is >= 2 and <= 13)
            {
                Append(words, centre, Number(swapLanes ? 3 - lane : lane, row));
            }
        }
        return new PageReading(row, 2 * LaneWidth, codes, words);
    }

    private static void Append(List<TextRun> runs, float centre, params string[] tokens)
    {
        for (var i = 0; i < tokens.Length; i++)
            runs.Add(new TextRun(tokens[i], centre + (i - (tokens.Length - 1) / 2f) * 22));
    }

    private static string Number(int lane, int row) => $"{lane * 1000 + row - 1:000000}";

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
