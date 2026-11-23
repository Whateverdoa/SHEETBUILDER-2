using System;
using System.IO;
using System.Linq;
using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;
using iText.Kernel.Pdf;
using PageSize = iText.Kernel.Geom.PageSize;
using Path = System.IO.Path;

namespace ConsoleApp1_vdp_sheetbuilder.Tests;

public sealed class EskoMetadataTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sb-esko-" + Guid.NewGuid().ToString("N"));

    public EskoMetadataTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    public void PieceInfoAndLastModified_AreKeptByDefault_AndStrippedWhenEnabled(bool strip, int expectedFormsWithEskoData)
    {
        var source = Path.Combine(_dir, "source.pdf");
        using (var pdf = new PdfDocument(new PdfWriter(source)))
        {
            for (int i = 0; i < 3; i++)
            {
                var page = pdf.AddNewPage(new PageSize(200, 50));
                new iText.Kernel.Pdf.Canvas.PdfCanvas(page).MoveTo(0, 0).LineTo(10 * (i + 1), 40).Stroke();
                var pieceInfo = new PdfDictionary();
                pieceInfo.Put(new PdfName("Esko_Crosshair"), new PdfDictionary());
                page.GetPdfObject().Put(PdfName.PieceInfo, pieceInfo);
                page.GetPdfObject().Put(PdfName.LastModified, new PdfString("D:20261106091419+01'00'"));
            }
        }

        var output = Path.Combine(_dir, "output.pdf");
        using (var src = new ITextImpositionEngine(stripEskoMetadata: strip).OpenSource(source))
        {
            src.Impose(ImpositionPlanner.Create(src.PageBoxes, 0, false), output);
        }

        using var result = new PdfDocument(new PdfReader(output));
        var forms = Enumerable.Range(1, result.GetNumberOfPdfObjects() - 1)
            .Select(result.GetPdfObject)
            .OfType<PdfStream>()
            .Where(s => PdfName.Form.Equals(s.GetAsName(PdfName.Subtype)))
            .ToList();
        Assert.Equal(3, forms.Count);
        Assert.Equal(expectedFormsWithEskoData, forms.Count(f => f.ContainsKey(PdfName.PieceInfo) && f.ContainsKey(PdfName.LastModified)));
    }
}
