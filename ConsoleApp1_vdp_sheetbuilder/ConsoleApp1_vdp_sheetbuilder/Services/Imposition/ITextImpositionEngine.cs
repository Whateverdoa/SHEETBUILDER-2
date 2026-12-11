using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Xobject;
using ITextPageSize = iText.Kernel.Geom.PageSize;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Imposition
{
    /// <summary>Imposition engine backed by iText 8 (each source page becomes a Form XObject).</summary>
    public sealed class ITextImpositionEngine : IImpositionEngine
    {
        private readonly bool _stripEskoMetadata;

        /// <param name="stripEskoMetadata">
        /// Drop the per-label /PieceInfo (Esko crosshair data) and /LastModified that VDP exports put on
        /// every page. Renderers ignore both; off by default so output matches what production expects.
        /// </param>
        public ITextImpositionEngine(bool stripEskoMetadata = false) => _stripEskoMetadata = stripEskoMetadata;

        public string Name => "itext";

        public IImpositionSource OpenSource(string sourcePath) => new Source(sourcePath, _stripEskoMetadata);

        private sealed class Source : IImpositionSource
        {
            private static readonly PdfName DocumentPartKey = new("DPart");
            private readonly PdfDocument _document;

            public Source(string path, bool stripEskoMetadata)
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
                    if (stripEskoMetadata)
                    {
                        page.GetPdfObject().Remove(PdfName.PieceInfo);
                        page.GetPdfObject().Remove(PdfName.LastModified);
                    }
                    var size = page.GetPageSize();
                    boxes[i - 1] = new PageBox(size.GetWidth(), size.GetHeight());

                    if (page.GetPdfObject().Get(PdfName.Contents, false) is PdfIndirectReference contents)
                    {
                        _contentUseCount[contents.GetObjNumber()] = _contentUseCount.GetValueOrDefault(contents.GetObjNumber()) + 1;
                    }
                }
                PageBoxes = boxes;
            }

            // How many pages use each single content stream (by object number). Pages whose stream is
            // used once can never share a form, so they skip the identity bookkeeping entirely.
            private readonly Dictionary<int, int> _contentUseCount = new();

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

                // Identical labels (same content stream, resources and page keys) share one form.
                var formsByIdentity = new Dictionary<string, PdfFormXObject>(StringComparer.Ordinal);

                using var output = new PdfDocument(writer);
                foreach (var sheet in plan.Sheets)
                {
                    var page = output.AddNewPage(new ITextPageSize(sheet.Width, sheet.Height));
                    var canvas = new PdfCanvas(page);

                    foreach (var p in sheet.Placements)
                    {
                        var sourcePage = _document.GetPage(p.SourcePageNumber);
                        var identity = FormIdentity(sourcePage);
                        if (identity == null || !formsByIdentity.TryGetValue(identity, out var form))
                        {
                            form = sourcePage.CopyAsFormXObject(output);
                            if (identity != null)
                            {
                                formsByIdentity[identity] = form;
                            }
                        }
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

            // Page keys that CopyAsFormXObject leaves out of the form, so they may differ between sharers.
            private static readonly HashSet<PdfName> KeysNotInForm = new()
            {
                PdfName.Parent, PdfName.Annots, PdfName.StructParents, PdfName.B, DocumentPartKey,
            };

            /// <summary>
            /// Everything that ends up in the Form XObject CopyAsFormXObject builds from this page:
            /// content stream reference(s), the page's own keys, and the inherited resources, crop box
            /// and rotation. Two pages with the same identity produce identical forms. Returns null
            /// (never share) when the content is not an indirect stream or array of streams.
            /// </summary>
            private string? FormIdentity(PdfPage page)
            {
                var dict = page.GetPdfObject();
                switch (dict.Get(PdfName.Contents, false))
                {
                    case PdfIndirectReference single when _contentUseCount.GetValueOrDefault(single.GetObjNumber()) < 2:
                        return null; // unique content: nothing to share with
                    case PdfIndirectReference or PdfArray:
                        break;
                    default:
                        return null;
                }

                var key = new System.Text.StringBuilder();
                foreach (var name in dict.KeySet())
                {
                    if (KeysNotInForm.Contains(name))
                    {
                        continue;
                    }
                    var value = dict.Get(name, false);
                    key.Append(name).Append('=').Append(Describe(value)).Append('\n');
                }

                var resources = page.GetResources().GetPdfObject();
                var crop = page.GetCropBox();
                key.Append("@R=").Append(Describe(resources))
                   .Append("@C=").Append(crop.GetX()).Append(',').Append(crop.GetY()).Append(',')
                   .Append(crop.GetWidth()).Append(',').Append(crop.GetHeight())
                   .Append("@Rot=").Append(page.GetRotation());
                return key.ToString();
            }

            /// <summary>Indirect objects by reference (unique within the source); direct ones by value.</summary>
            private static string Describe(PdfObject? value)
            {
                if (value == null)
                {
                    return "null";
                }
                var reference = value as PdfIndirectReference ?? value.GetIndirectReference();
                if (reference != null)
                {
                    return $"{reference.GetObjNumber()} {reference.GetGenNumber()} R";
                }
                switch (value)
                {
                    case PdfDictionary d:
                        return "<<" + string.Join(" ", d.KeySet().Select(k => $"{k} {Describe(d.Get(k, false))}")) + ">>";
                    case PdfArray a:
                        var items = new List<string>(a.Size());
                        for (int i = 0; i < a.Size(); i++)
                        {
                            items.Add(Describe(a.Get(i, false)));
                        }
                        return "[" + string.Join(" ", items) + "]";
                    default:
                        return value.ToString() ?? "";
                }
            }

            public void Dispose() => _document.Close();
        }
    }
}
