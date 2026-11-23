using System;
using System.IO;
using System.Threading.Tasks;
using ConsoleApp1_vdp_sheetbuilder.Services;
using ConsoleApp1_vdp_sheetbuilder.Services.Imposition;
using iText.Kernel.Pdf;
using PageSize = iText.Kernel.Geom.PageSize;
using Path = System.IO.Path;
using iText.Kernel.Pdf.Canvas;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests;

/// <summary>
/// Esko VDP exports (PDF/VT) give every page a /DPart reference into a document-part tree
/// that links back to all pages. Copying a page must not drag that tree, and with it every
/// original page plus its content, into the imposed output as unreachable objects.
/// </summary>
public sealed class DocumentPartBloatTests : IDisposable
{
    private const int SourcePageCount = 12;
    private readonly string _workDir = Path.Combine(Path.GetTempPath(), "sheetbuilder-dpart-" + Guid.NewGuid().ToString("N"));

    public DocumentPartBloatTests() => Directory.CreateDirectory(_workDir);

    public void Dispose()
    {
        try { Directory.Delete(_workDir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("Norm", 0)]
    [InlineData("Rev", 180)]
    public async Task Output_ContainsOnlyVisiblePages_WhenSourceHasDocumentParts(string order, int rotation)
    {
        var sourcePath = Path.Combine(_workDir, "vdp-source.pdf");
        CreatePdfWithDocumentParts(sourcePath, SourcePageCount);

        var service = new PdfProcessingService(new TestWebHostEnvironment(), new ITextImpositionEngine(), NullLogger<PdfProcessingService>.Instance,
            new PdfPageInspectorFactory(), new NullVerificationStore(), Options.Create(new VerificationOptions()));
        var progress = new ProgressService(NullLogger<ProgressService>.Instance);
        var jobId = progress.CreateJob();

        var result = await service.ProcessPdfWithProgressFromPath(sourcePath, "vdp-source.pdf", rotation, order, jobId, progress,
            csvPath: null, VerificationMode.Off);

        Assert.True(result.Success, result.Message);
        var outputPath = Path.Combine(_workDir, $"vdp-source_A{rotation}_{order.ToUpper()}.pdf");
        using var output = new PdfDocument(new PdfReader(outputPath));

        Assert.Equal(output.GetNumberOfPages(), CountPageObjects(output));
    }

    private static int CountPageObjects(PdfDocument document)
    {
        int count = 0;
        for (int i = 1; i < document.GetNumberOfPdfObjects(); i++)
        {
            if (document.GetPdfObject(i) is PdfDictionary dict && PdfName.Page.Equals(dict.GetAsName(PdfName.Type)))
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>Builds pages wired into a /DPartRoot tree the way Esko VDP output is.</summary>
    private static void CreatePdfWithDocumentParts(string path, int pageCount)
    {
        using var pdf = new PdfDocument(new PdfWriter(path));
        var dPartName = new PdfName("DPart");
        var parentNode = new PdfDictionary();
        parentNode.Put(PdfName.Type, dPartName);
        parentNode.MakeIndirect(pdf);
        var leaves = new PdfArray();

        for (int i = 0; i < pageCount; i++)
        {
            var page = pdf.AddNewPage(new PageSize(200, 50));
            new PdfCanvas(page).BeginText()
                .SetFontAndSize(iText.Kernel.Font.PdfFontFactory.CreateFont(), 10)
                .MoveText(10, 20).ShowText($"Label {i + 1:D5} unique variable data").EndText();

            var leaf = new PdfDictionary();
            leaf.Put(PdfName.Type, dPartName);
            leaf.Put(PdfName.Parent, parentNode);
            leaf.Put(new PdfName("Start"), page.GetPdfObject());
            leaf.MakeIndirect(pdf);
            leaves.Add(leaf);
            page.GetPdfObject().Put(dPartName, leaf);
        }

        parentNode.Put(new PdfName("DParts"), new PdfArray(leaves));
        var root = new PdfDictionary();
        root.Put(PdfName.Type, new PdfName("DPartRoot"));
        root.Put(new PdfName("DPartRootNode"), parentNode);
        pdf.GetCatalog().Put(new PdfName("DPartRoot"), root);
    }

    private sealed class NullVerificationStore : IJobVerificationStore
    {
        public Task SaveAsync(string jobId, string? csvPath, string outputFileName, VerificationReport report) => Task.CompletedTask;
        public Task<Data.Entities.JobVerificationEntity?> GetByJobAsync(string jobId) => Task.FromResult<Data.Entities.JobVerificationEntity?>(null);
        public Task<Data.Entities.JobVerificationEntity?> GetByOutputFileAsync(string outputFileName) => Task.FromResult<Data.Entities.JobVerificationEntity?>(null);
        public Task<bool> OverrideAsync(string jobId, string reason) => Task.FromResult(false);
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Test";
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
