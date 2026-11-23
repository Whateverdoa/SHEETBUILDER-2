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

    private string Fixture(Action<PdfDocument, PdfCanvas> draw, int pages = 1)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"inspector-{Guid.NewGuid():N}.pdf");
        _files.Add(path);
        using (var doc = new PdfDocument(new PdfWriter(path)))
        {
            for (var i = 0; i < pages; i++)
            {
                var page = doc.AddNewPage(new iText.Kernel.Geom.PageSize(595, 400));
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
}
