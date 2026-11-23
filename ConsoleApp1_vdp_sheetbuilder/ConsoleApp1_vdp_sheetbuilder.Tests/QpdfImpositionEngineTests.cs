using System;
using System.IO;
using System.Linq;
using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;
using ConsoleApp1_vdp_sheetbuilder.Tests.Infrastructure;
using iText.Kernel.Pdf;
using Microsoft.Extensions.Logging.Abstractions;
using PageSize = iText.Kernel.Geom.PageSize;
using Path = System.IO.Path;

namespace ConsoleApp1_vdp_sheetbuilder.Tests;

public sealed class QpdfImpositionEngineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sb-qpdf-" + Guid.NewGuid().ToString("N"));

    public QpdfImpositionEngineTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void SelectingQpdf_WithoutHelper_FallsBackToIText()
    {
        var engine = ImpositionEngines.Create("qpdf", NullLogger.Instance, qpdfHelperPath: Path.Combine(_dir, "missing"));

        Assert.Equal("itext", engine.Name);
    }

    [Fact]
    public void SameSheets_AndPageSizes_AsIText()
    {
        if (!TestEngines.IsAvailable("qpdf")) return;
        var source = Path.Combine(_dir, "source.pdf");
        using (var pdf = new PdfDocument(new PdfWriter(source)))
        {
            for (int i = 0; i < 40; i++)
            {
                var page = pdf.AddNewPage(new PageSize(200 + i % 3, 120));
                new iText.Kernel.Pdf.Canvas.PdfCanvas(page).Rectangle(5, 5, 20 + i, 30).Fill();
            }
        }

        var itext = Impose("itext", source, "itext.pdf");
        var qpdf = Impose("qpdf", source, "qpdf.pdf");

        using var a = new PdfDocument(new PdfReader(itext));
        using var b = new PdfDocument(new PdfReader(qpdf));
        Assert.Equal(a.GetNumberOfPages(), b.GetNumberOfPages());
        for (int i = 1; i <= a.GetNumberOfPages(); i++)
        {
            Assert.Equal(a.GetPage(i).GetPageSize().GetHeight(), b.GetPage(i).GetPageSize().GetHeight(), 1);
            Assert.Equal(a.GetPage(i).GetResources().GetResourceNames(PdfName.XObject).Count,
                         b.GetPage(i).GetResources().GetResourceNames(PdfName.XObject).Count);
        }
    }

    [Fact]
    public void BrokenSource_ReportsHelperError()
    {
        if (!TestEngines.IsAvailable("qpdf")) return;
        var source = Path.Combine(_dir, "broken.pdf");
        File.WriteAllText(source, "not a pdf");

        var ex = Assert.Throws<InvalidOperationException>(() => TestEngines.Create("qpdf").OpenSource(source));
        Assert.Contains("qpdf imposition failed", ex.Message);
    }

    private string Impose(string engine, string source, string name)
    {
        var output = Path.Combine(_dir, name);
        using var src = TestEngines.Create(engine).OpenSource(source);
        src.Impose(ImpositionPlanner.Create(src.PageBoxes, 180, reverseOrder: true), output);
        return output;
    }
}
