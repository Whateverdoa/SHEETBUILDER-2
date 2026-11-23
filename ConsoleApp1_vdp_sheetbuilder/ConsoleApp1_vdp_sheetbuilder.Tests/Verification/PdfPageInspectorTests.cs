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
    // Returns the user-space centres of both.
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
        return ((cx, cy), (cx, textY));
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
}
