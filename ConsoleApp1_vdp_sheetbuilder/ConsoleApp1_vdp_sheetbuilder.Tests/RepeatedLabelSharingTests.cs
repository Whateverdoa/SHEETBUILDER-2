using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;
using ConsoleApp1_vdp_sheetbuilder.Tests.Infrastructure;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Xobject;
using PageSize = iText.Kernel.Geom.PageSize;
using Path = System.IO.Path;

namespace ConsoleApp1_vdp_sheetbuilder.Tests;

/// <summary>
/// VDP exports reuse one content stream for identical labels. The engine should place one shared
/// Form XObject for those labels, but never share when anything else about the page differs.
/// </summary>
public sealed class RepeatedLabelSharingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sb-share-" + Guid.NewGuid().ToString("N"));

    public RepeatedLabelSharingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("itext")]
    [InlineData("qpdf")]
    public void IdenticalLabels_ShareOneForm_ButLabelsWithDifferentResourcesDoNot(string engineName)
    {
        if (!TestEngines.IsAvailable(engineName)) return; // native helper not built on this machine

        var source = Path.Combine(_dir, "source.pdf");
        CreateSource(source);
        var output = Path.Combine(_dir, "output.pdf");

        var engine = TestEngines.Create(engineName);
        using (var src = engine.OpenSource(source))
        {
            src.Impose(ImpositionPlanner.Create(src.PageBoxes, 0, reverseOrder: false), output);
        }

        using var pdf = new PdfDocument(new PdfReader(output));
        var placedForms = Enumerable.Range(1, pdf.GetNumberOfPages())
            .SelectMany(i => pdf.GetPage(i).GetResources().GetResourceNames(PdfName.XObject)
                .Select(n => pdf.GetPage(i).GetResources().GetResourceObject(PdfName.XObject, n).GetIndirectReference()))
            .Distinct()
            .Count();

        // 9 identical-by-group labels over 3 streams => 3 forms; 3 labels sharing a stream but
        // each with its own /X1 => 3 forms. 12 labels placed, 6 distinct forms.
        Assert.Equal(6, placedForms);
    }

    private static void CreateSource(string path)
    {
        using var pdf = new PdfDocument(new PdfWriter(path));

        var sharedResources = new PdfDictionary();
        sharedResources.MakeIndirect(pdf);
        var designs = Enumerable.Range(0, 3)
            .Select(i => Stream(pdf, $"0 0 m {10 * (i + 1)} 40 l S"))
            .ToArray();
        for (int i = 0; i < 9; i++)
        {
            var page = pdf.AddNewPage(new PageSize(200, 50)).GetPdfObject();
            page.Put(PdfName.Contents, designs[i % 3]);
            page.Put(PdfName.Resources, sharedResources);
        }

        // Same drawing instructions, different variable element behind /X1.
        var variableContent = Stream(pdf, "/X1 Do");
        for (int i = 0; i < 3; i++)
        {
            var variable = new PdfFormXObject(new iText.Kernel.Geom.Rectangle(200, 50));
            variable.GetPdfObject().SetData(System.Text.Encoding.ASCII.GetBytes($"0 0 m {50 + i} 20 l S"));
            var resources = new PdfDictionary();
            resources.Put(PdfName.XObject, new PdfDictionary(new Dictionary<PdfName, PdfObject> { [new PdfName("X1")] = variable.GetPdfObject() }));
            var page = pdf.AddNewPage(new PageSize(200, 50)).GetPdfObject();
            page.Put(PdfName.Contents, variableContent);
            page.Put(PdfName.Resources, resources);
        }
    }

    private static PdfStream Stream(PdfDocument pdf, string content)
    {
        var stream = new PdfStream(System.Text.Encoding.ASCII.GetBytes(content));
        stream.MakeIndirect(pdf);
        return stream;
    }
}
