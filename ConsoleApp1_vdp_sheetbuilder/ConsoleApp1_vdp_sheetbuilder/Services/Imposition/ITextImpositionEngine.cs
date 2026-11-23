using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using ITextPageSize = iText.Kernel.Geom.PageSize;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Imposition
{
    /// <summary>Imposition engine backed by iText 8 (each source page becomes a Form XObject).</summary>
    public sealed class ITextImpositionEngine : IImpositionEngine
    {
        public string Name => "itext";

        public IImpositionSource OpenSource(string sourcePath) => new Source(sourcePath);

        private sealed class Source : IImpositionSource
        {
            private static readonly PdfName DocumentPartKey = new("DPart");
            private readonly PdfDocument _document;

            public Source(string path)
            {
                _document = new PdfDocument(new PdfReader(path));
                int count = _document.GetNumberOfPages();
                var boxes = new PageBox[count];
                for (int i = 1; i <= count; i++)
                {
                    var page = _document.GetPage(i);
                    // PDF/VT exports (e.g. Esko VDP) give every page a /DPart link into a document-part
                    // tree that references all pages. Copying a page would otherwise drag that tree, and
                    // every original page with its content, into the output as unreachable objects.
                    // The reader is read-only, so this only changes the in-memory copy.
                    page.GetPdfObject().Remove(DocumentPartKey);
                    var size = page.GetPageSize();
                    boxes[i - 1] = new PageBox(size.GetWidth(), size.GetHeight());
                }
                PageBoxes = boxes;
            }

            public IReadOnlyList<PageBox> PageBoxes { get; }

            public void Impose(ImpositionPlan plan, string outputPath, Action<int, int>? onSheetCompleted = null)
            {
                var properties = new WriterProperties()
                    .SetCompressionLevel(CompressionConstants.BEST_COMPRESSION)
                    .SetFullCompressionMode(true);
                var writer = new PdfWriter(outputPath, properties);
                writer.SetSmartMode(true);

                var radians = Math.PI * plan.RotationAngle / 180.0;
                float cos = (float)Math.Cos(radians);
                float sin = (float)Math.Sin(radians);
                int sheetsDone = 0;
                int pagesPlaced = 0;

                using var output = new PdfDocument(writer);
                foreach (var sheet in plan.Sheets)
                {
                    var page = output.AddNewPage(new ITextPageSize(sheet.Width, sheet.Height));
                    var canvas = new PdfCanvas(page);

                    foreach (var p in sheet.Placements)
                    {
                        var form = _document.GetPage(p.SourcePageNumber).CopyAsFormXObject(output);
                        if (plan.RotationAngle != 0)
                        {
                            float centerX = p.X + (p.Width / 2);
                            float centerY = p.Y + (p.Height / 2);
                            canvas.SaveState();
                            canvas.ConcatMatrix(1, 0, 0, 1, centerX, centerY);
                            canvas.ConcatMatrix(cos, sin, -sin, cos, 0, 0);
                            canvas.ConcatMatrix(1, 0, 0, 1, -centerX, -centerY);
                            canvas.AddXObjectAt(form, p.X, p.Y);
                            canvas.RestoreState();
                        }
                        else
                        {
                            canvas.AddXObjectAt(form, p.X, p.Y);
                        }
                        pagesPlaced++;
                    }

                    canvas.Release();
                    onSheetCompleted?.Invoke(++sheetsDone, pagesPlaced);
                }
            }

            public void Dispose() => _document.Close();
        }
    }
}
