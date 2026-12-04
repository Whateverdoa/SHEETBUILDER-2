using ConsoleApp1_vdp_sheetbuilder.Services.Verification;
using iText.Barcodes;
using iText.Kernel.Font;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.IO.Font.Constants;
using iText.Kernel.Colors;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class PdfPageInspectorTests : IDisposable
{
    private readonly List<string> _files = new();

    public void Dispose()
    {
        foreach (var f in _files) { try { File.Delete(f); } catch { } }
    }

    private string Fixture(Action<PdfDocument, PdfCanvas> draw, int pages = 1, Action<PdfPage>? configure = null)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"inspector-{Guid.NewGuid():N}.pdf");
        _files.Add(path);
        using (var doc = new PdfDocument(new PdfWriter(path)))
        {
            for (var i = 0; i < pages; i++)
            {
                var page = doc.AddNewPage(new iText.Kernel.Geom.PageSize(595, 400));
                configure?.Invoke(page);
                draw(doc, new PdfCanvas(page));
            }
        }
        return path;
    }

    private static void DrawCode128(PdfDocument doc, PdfCanvas canvas, string value, float x, float y, float height = 40, float bar = 1.2f)
    {
        var bc = new Barcode128(doc);
        bc.SetCode(value); bc.SetCodeType(Barcode128.CODE128); bc.SetBarHeight(height); bc.SetX(bar); bc.SetFont(null);
        var form = bc.CreateFormXObject(ColorConstants.BLACK, null, doc);
        canvas.AddXObjectAt(form, x, y);
    }

    private static IPageInspector Open(string path) => new PdfPageInspectorFactory().Open(path);

    [Fact]
    public void Read_DecodesCode128AndQrWithPositions()
    {
        var path = Fixture((doc, canvas) =>
        {
            DrawCode128(doc, canvas, "D2640001", 50, 300);
            var qr = new BarcodeQRCode("11880001");
            var form = qr.CreateFormXObject(ColorConstants.BLACK, 3, doc);
            canvas.AddXObjectAt(form, 300, 250);
        });
        using var inspector = Open(path);
        var r = inspector.Read(1);
        Assert.Equal(new[] { "D2640001", "11880001" }, r.Barcodes.OrderBy(b => b.CentreX).Select(b => b.Value));
        Assert.InRange(r.Barcodes.OrderBy(b => b.CentreX).First().CentreX, 30, 120);
        Assert.Equal(595f, r.PageWidth, 1);
        Assert.Equal(1, r.PageNumber);
    }

    [Fact]
    public void Read_ReturnsTextRunsWithPositions()
    {
        var path = Fixture((doc, canvas) =>
        {
            var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
            canvas.BeginText().SetFontAndSize(font, 12).MoveText(400, 100).ShowText("2761991211").EndText();
        });
        using var inspector = Open(path);
        var run = Assert.Single(inspector.Read(1).Text, t => t.Text == "2761991211");
        Assert.InRange(run.CentreX, 380, 460);
    }

    [Fact]
    public void Read_RetryBandFindsBarcodeMissedOnFirstPass()
    {
        // 0.5pt modules: not decodable at the 200 dpi first pass, but readable at 300 dpi.
        var path = Fixture((doc, canvas) => DrawCode128(doc, canvas, "D2640001", 400, 200, height: 30, bar: 0.5f));
        using var inspector = Open(path);
        Assert.DoesNotContain(inspector.Read(1).Barcodes, b => b.Value == "D2640001");

        var hit = Assert.Single(inspector.Read(1, new[] { (380f, 520f) }).Barcodes, b => b.Value == "D2640001");
        Assert.InRange(hit.CentreX, 400, 460);
    }

        [Fact]
    public void Read_StripsCodabarStartStop()
    {
        var path = Fixture((doc, canvas) =>
        {
            var bc = new BarcodeCodabar(doc);
            bc.SetCode("A12345B"); bc.SetBarHeight(40); bc.SetX(1.5f); bc.SetFont(null); bc.SetGenerateChecksum(false);
            canvas.AddXObjectAt(bc.CreateFormXObject(ColorConstants.BLACK, null, doc), 100, 300);
        });
        using var inspector = Open(path);
        var r = inspector.Read(1);
        Assert.Contains(r.Barcodes, b => b.Value == "12345");
    }

    [Fact]
    public void PageCount_MatchesPdf()
    {
        var path = Fixture((doc, canvas) => { }, pages: 3);
        using var inspector = Open(path);
        Assert.Equal(3, inspector.PageCount);
    }

    // Draws a QR and, below it, a text word with the same horizontal centre (user space).
    // Returns the user-space centres of both; the text's is the middle of its glyph box (base line to ascent).
    private static ((float X, float Y) Qr, (float X, float Y) Text) DrawQrAndText(PdfDocument doc, PdfCanvas canvas, float qrX, float qrY)
    {
        var form = new BarcodeQRCode("11880001").CreateFormXObject(ColorConstants.BLACK, 3, doc);
        canvas.AddXObjectAt(form, qrX, qrY);
        var cx = qrX + form.GetWidth() / 2;
        var cy = qrY + form.GetHeight() / 2;
        var textY = qrY - 25;
        var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
        var tw = font.GetWidth("2761991211", 12);
        canvas.BeginText().SetFontAndSize(font, 12).MoveText(cx - tw / 2, textY).ShowText("2761991211").EndText();
        return ((cx, cy), (cx, textY + font.GetAscent("2761991211", 12) / 2));
    }

    [Fact]
    public void Read_CropBoxOffsetAndMediaBoxNotAtOrigin_BarcodeAndTextShareFrame()
    {
        float cx = 0;
        var path = Fixture((doc, canvas) => cx = DrawQrAndText(doc, canvas, 300, 150).Qr.X,
            configure: page =>
            {
                page.SetMediaBox(new iText.Kernel.Geom.Rectangle(-50, -20, 595, 400));
                page.SetCropBox(new iText.Kernel.Geom.Rectangle(100, 50, 400, 250));
            });
        using var inspector = Open(path);
        var r = inspector.Read(1);
        var expected = cx - 100;
        Assert.Equal(400f, r.PageWidth, 1);
        Assert.InRange(Assert.Single(r.Barcodes).CentreX, expected - 3, expected + 3);
        Assert.InRange(Assert.Single(r.Text, t => t.Text == "2761991211").CentreX, expected - 3, expected + 3);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void Read_RotatedPage_BarcodeAndTextShareFrame(int rotation)
    {
        ((float X, float Y) Qr, (float X, float Y) Text) c = default;
        var path = Fixture((doc, canvas) => c = DrawQrAndText(doc, canvas, 300, 150),
            configure: page => page.SetRotation(rotation));
        using var inspector = Open(path);
        var r = inspector.Read(1);
        Func<(float X, float Y), float> map = p => rotation switch
        {
            90 => p.Y,
            180 => 595f - p.X,
            _ => 400f - p.Y
        };
        Assert.Equal(rotation == 180 ? 595f : 400f, r.PageWidth, 1);
        Assert.InRange(Assert.Single(r.Barcodes).CentreX, map(c.Qr) - 3, map(c.Qr) + 3);
        Assert.InRange(Assert.Single(r.Text, t => t.Text == "2761991211").CentreX, map(c.Text) - 3, map(c.Text) + 3);
    }

    [Fact]
    public void Read_TextRunWithTwoWords_GivesEachWordItsOwnCentre()
    {
        var path = Fixture((doc, canvas) =>
        {
            var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
            canvas.BeginText().SetFontAndSize(font, 12).MoveText(100, 100)
                .ShowText("11880001" + new string(' ', 20) + "11882501").EndText();
        });
        using var inspector = Open(path);
        var text = inspector.Read(1).Text;
        var first = Assert.Single(text, t => t.Text == "11880001");
        var second = Assert.Single(text, t => t.Text == "11882501");
        Assert.InRange(first.CentreX, 120, 134);
        Assert.InRange(second.CentreX, 240, 256);
    }

    [Fact]
    public void Read_PageOutOfRange_Throws()
    {
        var path = Fixture((doc, canvas) => { });
        using var inspector = Open(path);
        Assert.Throws<ArgumentOutOfRangeException>(() => inspector.Read(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => inspector.Read(2));
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var inspector = Open(Fixture((doc, canvas) => { }));
        inspector.Dispose();
        inspector.Dispose();
    }

    // Code 128 turned 90 degrees (bars horizontal), as on Weber A17291 and A06234. Its bars span x0..x0+length.
    private static void DrawRotatedCode128(PdfDocument doc, PdfCanvas canvas, string value, float x0, float y0,
        float length, float bar)
    {
        var bc = new Barcode128(doc);
        bc.SetCode(value); bc.SetCodeType(Barcode128.CODE128); bc.SetBarHeight(length); bc.SetX(bar); bc.SetFont(null);
        var form = bc.CreateFormXObject(ColorConstants.BLACK, null, doc);
        // 90 degrees counter-clockwise: form (x, y) lands at (x0 + length - y, y0 + x).
        canvas.AddXObjectWithTransformationMatrix(form, 0, 1, -1, 0, x0 + length, y0);
    }

    // Text reading top to bottom; its glyphs lie right of the base line at x (up points to +x).
    private static void DrawDownwardText(PdfCanvas canvas, string text, float x, float yTop, float size)
    {
        var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
        canvas.BeginText().SetFontAndSize(font, size).SetTextMatrix(0, -1, 1, 0, x, yTop).ShowText(text).EndText();
    }

    [Fact]
    public void Read_RotatedCode128_CentreIsSymbolCentreNotScanLine()
    {
        // ZXing reads a turned 1D code along one vertical scan line, so both result points share that line's x,
        // which can be anywhere across the bars. The lane needs the symbol's centre.
        var path = Fixture((doc, canvas) => DrawRotatedCode128(doc, canvas, "51600369", 100, 60, length: 120, bar: 1.2f));
        using var inspector = Open(path);
        var hit = Assert.Single(inspector.Read(1).Barcodes, b => b.Value == "51600369");
        Assert.InRange(hit.CentreX, 155, 165);
    }

    [Fact]
    public void Read_RotatedCode128InRetryBand_CentreIsSymbolCentre()
    {
        var path = Fixture((doc, canvas) => DrawRotatedCode128(doc, canvas, "51600369", 100, 60, length: 120, bar: 1.2f));
        using var inspector = Open(path);
        var hit = Assert.Single(inspector.Read(1, new[] { (50f, 300f) }).Barcodes, b => b.Value == "51600369");
        Assert.InRange(hit.CentreX, 155, 165);
    }

    [Fact]
    public void Read_RotatedText_CentreIsGlyphCentreNotBaseLine()
    {
        // 20 pt Helvetica: glyphs from the base line (x = 400) up to the ascent line (x = 400 + 14.4).
        var path = Fixture((doc, canvas) => DrawDownwardText(canvas, "2761993711", 400, 350, 20));
        using var inspector = Open(path);
        var run = Assert.Single(inspector.Read(1).Text, t => t.Text == "2761993711");
        Assert.InRange(run.CentreX, 404, 411);
    }

    [Fact]
    public void Verify_SevenLanesOfTurnedCode128WithNumberBeside_Passes()
    {
        // Weber A06234 layout: 884 x 179 pt, 7 lanes 122 pt apart; each label has its number reading downwards
        // left of a turned Code 128 (bars 15..80 pt right of the number's base line).
        static string Value(int row, int lane) => $"2761{lane}{row:D5}";
        const int rows = 4, lanes = 7;
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"inspector-{Guid.NewGuid():N}.pdf");
        _files.Add(path);
        using (var doc = new PdfDocument(new PdfWriter(path)))
        {
            for (var r = 1; r <= rows; r++)
            {
                var canvas = new PdfCanvas(doc.AddNewPage(new iText.Kernel.Geom.PageSize(884.41f, 178.58f)));
                for (var k = 1; k <= lanes; k++)
                {
                    var x = 33.5f + 122f * (k - 1);
                    DrawDownwardText(canvas, Value(r, k), x, 135, 17);
                    DrawRotatedCode128(doc, canvas, Value(r, k), x + 15, 40, length: 65, bar: 0.9f);
                }
            }
        }
        var csvPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"inspector-{Guid.NewGuid():N}.csv");
        _files.Add(csvPath);
        File.WriteAllLines(csvPath, new[] { string.Join(",", Enumerable.Range(1, lanes).Select(k => $"Kolom_{k},pdf_{k},omschrijving_{k}")) }
            .Concat(Enumerable.Range(1, rows).Select(r => string.Join(",", Enumerable.Range(1, lanes).Select(k => $"{Value(r, k)},leeg.pdf,")))));

        var report = CsvVerifier.Verify(VerificationCsv.Load(csvPath), () => Open(path), VerificationMode.Quick,
            new VerificationOptions());

        Assert.True(report.Outcome == VerificationOutcome.Passed,
            report.Headline + "; " + string.Join("; ", report.Lanes.Select(l => l.Summary)));
    }

    [Fact]
    public void Read_WithFormats_DecodesOnlyThoseSymbologies()
    {
        var path = Fixture((doc, canvas) =>
        {
            DrawCode128(doc, canvas, "D2640001", 50, 300);
            var ean = new BarcodeEAN(doc);
            ean.SetCodeType(BarcodeEAN.EAN8); ean.SetCode("32732238"); ean.SetBarHeight(40); ean.SetX(1.2f); ean.SetFont(null);
            canvas.AddXObjectAt(ean.CreateFormXObject(ColorConstants.BLACK, null, doc), 350, 300);
        });
        using var inspector = Open(path);
        Assert.Contains(inspector.Read(1).Barcodes, b => b.Value == "32732238" && b.Format == "EAN_8");

        var r = inspector.Read(1, new[] { (300f, 595f) }, new[] { "CODE_128" });

        var only = Assert.Single(r.Barcodes);
        Assert.Equal("D2640001", only.Value);
    }
    private static void DrawCode39(PdfDocument doc, PdfCanvas canvas, string value, float x, float y)
    {
        var bc = new Barcode39(doc);
        bc.SetCode(value); bc.SetBarHeight(40); bc.SetX(1.2f); bc.SetFont(null);
        canvas.AddXObjectAt(bc.CreateFormXObject(ColorConstants.BLACK, null, doc), x, y);
    }

    [Fact]
    public void Read_DecodesCode39()
    {
        var path = Fixture((doc, canvas) => DrawCode39(doc, canvas, "LUT001", 60, 300));
        using var inspector = Open(path);
        Assert.Contains(inspector.Read(1).Barcodes, b => b.Value == "LUT001" && b.Format == "CODE_39");
    }

    [Fact]
    public void Read_WithEmptyFormats_DecodesNoBarcodes_ButStillReadsText()
    {
        var path = Fixture((doc, canvas) =>
        {
            DrawCode128(doc, canvas, "D2640001", 50, 300);
            canvas.BeginText().SetFontAndSize(iText.Kernel.Font.PdfFontFactory.CreateFont(), 12).MoveText(50, 200).ShowText("71000").EndText();
        });
        using var inspector = Open(path);
        var r = inspector.Read(1, null, Array.Empty<string>());
        Assert.Empty(r.Barcodes);
        Assert.Contains(r.Text, t => t.Text == "71000");
    }

    [Fact]
    public void Discover_FindsEverySymbologyOnThePage()
    {
        var path = Fixture((doc, canvas) =>
        {
            DrawCode128(doc, canvas, "D2640001", 30, 300);
            DrawCode39(doc, canvas, "LUT001", 300, 300);
            var ean = new BarcodeEAN(doc);
            ean.SetCodeType(BarcodeEAN.EAN8); ean.SetCode("32732238"); ean.SetBarHeight(40); ean.SetX(1.2f); ean.SetFont(null);
            canvas.AddXObjectAt(ean.CreateFormXObject(ColorConstants.BLACK, null, doc), 60, 120);
        });
        using var inspector = Open(path);
        var formats = inspector.Discover(1).Barcodes.Select(b => (b.Format, b.Value)).Distinct().ToList();
        Assert.Contains(("CODE_128", "D2640001"), formats);
        Assert.Contains(("CODE_39", "LUT001"), formats);
        Assert.Contains(("EAN_8", "32732238"), formats);
    }

    // Draws text one glyph per BeginText/ShowText/EndText, as Esko does for Etiflex numbers: each glyph at its
    // natural advance plus extraGap, along the text matrix direction (a, b); up is (-b, a).
    private static void DrawPerGlyph(PdfCanvas canvas, string text, float x, float y, float size,
        float extraGap = 0, float a = 1, float b = 0, Func<int, float>? lift = null)
    {
        var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
        var along = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            var up = lift?.Invoke(i) ?? 0;
            var gx = x + a * along - b * up;
            var gy = y + b * along + a * up;
            canvas.BeginText().SetFontAndSize(font, size).SetTextMatrix(a, b, -b, a, gx, gy)
                .ShowText(text[i].ToString()).EndText();
            along += font.GetWidth(text[i].ToString(), size) + extraGap;
        }
    }

    private float SingleShowCentre(string text, float x, float y, float size, float a = 1, float b = 0)
    {
        var path = Fixture((doc, canvas) =>
        {
            var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
            canvas.BeginText().SetFontAndSize(font, size).SetTextMatrix(a, b, -b, a, x, y).ShowText(text).EndText();
        });
        using var inspector = Open(path);
        return Assert.Single(inspector.Read(1).Text, t => t.Text == text).CentreX;
    }

    [Fact]
    public void Read_DigitsShownOneByOne_AreJoinedIntoOneWord()
    {
        var path = Fixture((doc, canvas) => DrawPerGlyph(canvas, "11880001", 200, 100, 10));
        using var inspector = Open(path);
        var r = inspector.Read(1);
        var word = Assert.Single(r.Text, t => t.Text == "11880001");
        var expected = SingleShowCentre("11880001", 200, 100, 10);
        Assert.InRange(word.CentreX, expected - 2, expected + 2);
    }

    [Fact]
    public void Read_DigitsOneByOne_WithSmallKerningGap_Joined()
    {
        var path = Fixture((doc, canvas) => DrawPerGlyph(canvas, "11880001", 200, 100, 10, extraGap: 1.5f));
        using var inspector = Open(path);
        Assert.Single(inspector.Read(1).Text, t => t.Text == "11880001");
    }

    [Fact]
    public void Read_NumbersInNeighbouringLanes_NotJoined()
    {
        // "1188" at 10 pt from x = 200 ends at x = 222.24; "2250" starts at x = 260 (gap > 3.5 x size).
        var path = Fixture((doc, canvas) =>
        {
            DrawPerGlyph(canvas, "1188", 200, 100, 10);
            DrawPerGlyph(canvas, "2250", 260, 100, 10);
        });
        using var inspector = Open(path);
        var text = inspector.Read(1).Text;
        Assert.Single(text, t => t.Text == "1188");
        Assert.Single(text, t => t.Text == "2250");
        Assert.DoesNotContain(text, t => t.Text.Contains("11882250"));
    }

    [Fact]
    public void Read_DifferentBaselines_NotJoined()
    {
        var path = Fixture((doc, canvas) => DrawPerGlyph(canvas, "12", 200, 100, 10, lift: i => i == 1 ? 4 : 0));
        using var inspector = Open(path);
        var text = inspector.Read(1).Text;
        Assert.Single(text, t => t.Text == "1");
        Assert.Single(text, t => t.Text == "2");
        Assert.DoesNotContain(text, t => t.Text == "12");
    }

    [Fact]
    public void Read_RotatedDigitsOneByOne_Joined()
    {
        // Reading top to bottom: direction (0, -1).
        var path = Fixture((doc, canvas) => DrawPerGlyph(canvas, "11880001", 300, 350, 10, a: 0, b: -1));
        using var inspector = Open(path);
        var word = Assert.Single(inspector.Read(1).Text, t => t.Text == "11880001");
        var expected = SingleShowCentre("11880001", 300, 350, 10, a: 0, b: -1);
        Assert.InRange(word.CentreX, expected - 2, expected + 2);
    }

    [Fact]
    public void Verify_PerDigitNumbers_Pass()
    {
        // Etiflex S103096 layout in small: 3 lanes, a Code 128 per label and its number below, drawn digit by digit.
        static string Value(int row, int lane) => $"118{lane}{row:D4}";
        const int rows = 12, lanes = 3;
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"inspector-{Guid.NewGuid():N}.pdf");
        _files.Add(path);
        using (var doc = new PdfDocument(new PdfWriter(path)))
        {
            for (var r = 1; r <= rows; r++)
            {
                var canvas = new PdfCanvas(doc.AddNewPage(new iText.Kernel.Geom.PageSize(600, 200)));
                for (var k = 1; k <= lanes; k++)
                {
                    var x = 40f + 200f * (k - 1);
                    DrawCode128(doc, canvas, Value(r, k), x, 100, height: 40, bar: 1.2f);
                    DrawPerGlyph(canvas, Value(r, k), x + 10, 70, 10);
                }
            }
        }
        var csvPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"inspector-{Guid.NewGuid():N}.csv");
        _files.Add(csvPath);
        File.WriteAllLines(csvPath, new[] { string.Join(",", Enumerable.Range(1, lanes).Select(k => $"Kolom_{k},pdf_{k},omschrijving_{k}")) }
            .Concat(Enumerable.Range(1, rows).Select(r => string.Join(",", Enumerable.Range(1, lanes).Select(k => $"{Value(r, k)},leeg.pdf,")))));

        var report = CsvVerifier.Verify(VerificationCsv.Load(csvPath), () => Open(path), VerificationMode.Rolls,
            new VerificationOptions());

        Assert.True(report.Outcome == VerificationOutcome.Passed,
            report.Headline + "; " + string.Join("; ", report.Lanes.Select(l => l.Summary)));
    }
    // Join rule on bare geometry: previous glyph from (0, 0) to (5.76, 0); next glyph starts gap pt after it.
    private static bool JoinsAfterGap(float gap, float height, float fontSize) =>
        PdfPageInspector.ContinuesWord((0, 0), (5.76f, 0), height, fontSize, (5.76f + gap, 0), (11.52f + gap, 0));

    [Fact]
    public void ContinuesWord_TallAscentFont_SpaceGapNotJoined()
    {
        // Ascent 0.95 em at 10 pt: 0.3 h = 2.85 pt would let a 0.25 em space (2.5 pt) through; the font-size cap
        // (0.2 em = 2 pt) must not.
        Assert.False(JoinsAfterGap(2.5f, 9.5f, 10));
        Assert.False(JoinsAfterGap(2.8f, 9.5f, 10));
    }

    [Fact]
    public void ContinuesWord_EtiflexGeometry_Joined()
    {
        // Frutiger LT Std Cn 12 pt as measured on S103096: h = 11.148, digits abut (gap 0).
        Assert.True(JoinsAfterGap(0, 11.148f, 12));
    }

    [Theory]
    [InlineData(1.95f, 9.5f, true)]   // tall ascent: font-size cap 2.0 pt binds
    [InlineData(2.05f, 9.5f, false)]
    [InlineData(1.75f, 6f, true)]     // short ascent 0.6 em: 0.3 h = 1.8 pt binds
    [InlineData(1.85f, 6f, false)]
    [InlineData(-1.85f, 9.5f, true)]  // overlap down to -0.2 h
    [InlineData(-1.95f, 9.5f, false)]
    public void ContinuesWord_NearThreshold(float gap, float height, bool joined) =>
        Assert.Equal(joined, JoinsAfterGap(gap, height, 10));

    [Fact]
    public void Read_StaticTextThenNumberAfterSpaceGap_NotJoined()
    {
        // "Lot" in one show, then the number digit by digit one space width (0.278 em at 10 pt) further on.
        var path = Fixture((doc, canvas) =>
        {
            var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
            canvas.BeginText().SetFontAndSize(font, 10).MoveText(200, 100).ShowText("Lot").EndText();
            DrawPerGlyph(canvas, "11880001", 200 + font.GetWidth("Lot", 10) + font.GetWidth(" ", 10), 100, 10);
        });
        using var inspector = Open(path);
        var text = inspector.Read(1).Text;
        Assert.Single(text, t => t.Text == "Lot");
        Assert.Single(text, t => t.Text == "11880001");
    }
}
