using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using PDFtoImage;
using SkiaSharp;
using ZXing;
using ZXing.SkiaSharp;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

public class PdfPageInspectorFactory : IPageInspectorFactory
{
    public IPageInspector Open(string pdfPath) => new PdfPageInspector(pdfPath);
}

/// <summary>Renders a PDF page and decodes barcodes with ZXing; extracts positioned text with iText.</summary>
public sealed class PdfPageInspector : IPageInspector
{
    private const int FirstPassDpi = 200;
    private const int RetryDpi = 300;

    /// <summary>
    /// Every Esko Dynamic Barcodes type ZXing.Net reads reliably (design 2026-12-04). MSI and Laetus Pharmacode are
    /// left out on purpose: without start/stop pattern or check digit they read die-lines and stripes as codes.
    /// </summary>
    private static readonly BarcodeFormat[] Formats =
    {
        BarcodeFormat.QR_CODE, BarcodeFormat.DATA_MATRIX, BarcodeFormat.CODE_128,
        BarcodeFormat.CODABAR, BarcodeFormat.EAN_13, BarcodeFormat.EAN_8, BarcodeFormat.UPC_A,
        BarcodeFormat.UPC_E, BarcodeFormat.CODE_39, BarcodeFormat.CODE_93, BarcodeFormat.ITF,
        BarcodeFormat.RSS_14, BarcodeFormat.RSS_EXPANDED, BarcodeFormat.PDF_417
    };

    private readonly byte[] _pdfBytes;
    private readonly MemoryStream _stream;
    private readonly PdfDocument _doc;
    private bool _disposed;

    public PdfPageInspector(string pdfPath)
    {
        _pdfBytes = File.ReadAllBytes(pdfPath);
        _stream = new MemoryStream(_pdfBytes, writable: false);
        _doc = new PdfDocument(new PdfReader(_stream));
    }

    public int PageCount => _doc.GetNumberOfPages();

    public PageReading Read(int pageNumber, IReadOnlyList<(float Left, float Right)>? retryBands = null,
        IReadOnlyCollection<string>? formats = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (pageNumber < 1 || pageNumber > PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageNumber), pageNumber, $"Page must be 1..{PageCount}.");

        var page = _doc.GetPage(pageNumber);
        var frame = PageFrame.For(page);
        var pageWidth = frame.RenderedWidth;

        var possible = PossibleFormats(formats);
        var barcodes = new List<DecodedBarcode>();
        if (possible.Length > 0)
        {
            using var bmp = Render(pageNumber, FirstPassDpi);
            foreach (var r in CreateReader(possible).DecodeMultiple(bmp) ?? Array.Empty<Result>())
                AddResult(barcodes, r, bmp, FirstPassDpi, 0);
        }

        if (retryBands is { Count: > 0 } && possible.Length > 0)
        {
            using var bmp = Render(pageNumber, RetryDpi);
            foreach (var (left, right) in retryBands)
            {
                var x0 = Math.Clamp((int)Math.Floor(left * RetryDpi / 72f), 0, bmp.Width - 1);
                var x1 = Math.Clamp((int)Math.Ceiling(right * RetryDpi / 72f), x0 + 1, bmp.Width);
                var rect = new SKRectI(x0, 0, x1, bmp.Height);
                // Draw into a fresh bitmap: ExtractSubset shares pixels with the source and ZXing misreads it.
                using var crop = new SKBitmap(rect.Width, rect.Height);
                using (var canvas = new SKCanvas(crop))
                {
                    using var image = SKImage.FromBitmap(bmp);
                    canvas.DrawImage(image, -rect.Left, 0, new SKSamplingOptions(), null);
                }
                var r = CreateReader(possible).Decode(crop);
                if (r != null) AddResult(barcodes, r, crop, RetryDpi, x0);
            }
        }

        return new PageReading(pageNumber, pageWidth, barcodes, ExtractText(page, frame));
    }

    // PDFtoImage is annotated for Android/iOS/browser/Linux/macOS/Windows, which covers every platform we deploy to.
#pragma warning disable CA1416
    private SKBitmap Render(int pageNumber, int dpi) =>
        Conversion.ToImage(_pdfBytes, page: pageNumber - 1, options: new RenderOptions(Dpi: dpi));
#pragma warning restore CA1416

    /// <summary>
    /// The page rendered once at the first-pass resolution and decoded by one reader per supported symbology,
    /// so a lenient reader cannot claim another type's barcode. Identical results of two readers are kept once.
    /// </summary>
    public PageReading Discover(int pageNumber)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (pageNumber < 1 || pageNumber > PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageNumber), pageNumber, $"Page must be 1..{PageCount}.");

        var page = _doc.GetPage(pageNumber);
        var frame = PageFrame.For(page);
        var barcodes = new List<DecodedBarcode>();
        using (var bmp = Render(pageNumber, FirstPassDpi))
        {
            foreach (var format in Formats)
                foreach (var r in CreateReader(new[] { format }).DecodeMultiple(bmp) ?? Array.Empty<Result>())
                    AddResult(barcodes, r, bmp, FirstPassDpi, 0);
        }
        var unique = barcodes
            .GroupBy(b => (b.Value, b.Format, X: MathF.Round(b.CentreX / 2f)))
            .Select(g => g.First())
            .ToList();
        return new PageReading(pageNumber, frame.RenderedWidth, unique, ExtractText(page, frame));
    }

    /// <summary>null decodes every supported symbology; an empty list decodes none (text only);
    /// a list with no known name decodes every supported one (older callers).</summary>
    private static BarcodeFormat[] PossibleFormats(IReadOnlyCollection<string>? names)
    {
        if (names is null) return Formats;
        if (names.Count == 0) return Array.Empty<BarcodeFormat>();
        var chosen = Formats.Where(f => names.Contains(f.ToString())).ToArray();
        return chosen.Length > 0 ? chosen : Formats;
    }

    private static BarcodeReader CreateReader(BarcodeFormat[] formats) => new()
    {
        AutoRotate = false,
        Options = new ZXing.Common.DecodingOptions { TryHarder = true, PossibleFormats = formats }
    };

    private static void AddResult(List<DecodedBarcode> into, Result r, SKBitmap bmp, int dpi, int pixelOffsetX)
    {
        if (r.ResultPoints is not { Length: > 0 }) return;
        var minX = r.ResultPoints.Min(p => p.X);
        var maxX = r.ResultPoints.Max(p => p.X);
        var minY = r.ResultPoints.Min(p => p.Y);
        var maxY = r.ResultPoints.Max(p => p.Y);
        var mid = (minX + maxX) / 2f;
        // A 1D code is read along one scan line; its result points are the ends of the symbol on that line.
        // When the code is turned (bars horizontal) that line is vertical, so the points only give the x of the
        // line, which can be anywhere across the bars. Measure the bars' horizontal extent instead.
        if (!Is2D(r.BarcodeFormat) && maxY - minY > maxX - minX && BarExtentX(bmp, mid, minY, maxY) is { } bars)
            mid = (bars.Left + bars.Right) / 2f;
        var centre = (pixelOffsetX + mid) * 72f / dpi;

        var value = r.Text ?? "";
        if (r.BarcodeFormat == BarcodeFormat.CODABAR) value = StripCodabarStartStop(value);

        // Skip duplicates from the retry pass (same value at roughly the same place).
        if (into.Any(b => b.Value == value && Math.Abs(b.CentreX - centre) < 20f)) return;
        into.Add(new DecodedBarcode(value, r.BarcodeFormat.ToString(), centre));
    }

    private static bool Is2D(BarcodeFormat f) => f is BarcodeFormat.QR_CODE or BarcodeFormat.DATA_MATRIX;

    /// <summary>
    /// Horizontal extent (pixels) of the dark bars crossed by a vertical scan line at x between y0 and y1:
    /// on every second row where the line is on (or within 3 pixels of) a bar, walk left and right to the bar's
    /// ends; the median ends win, so a bar touching other artwork on a few rows does not move the result.
    /// </summary>
    private static (float Left, float Right)? BarExtentX(SKBitmap bmp, float x, float y0, float y1)
    {
        var cx = Math.Clamp((int)MathF.Round(x), 0, bmp.Width - 1);
        var top = Math.Clamp((int)MathF.Floor(y0), 0, bmp.Height - 1);
        var bottom = Math.Clamp((int)MathF.Ceiling(y1), 0, bmp.Height - 1);
        var lefts = new List<int>();
        var rights = new List<int>();
        for (var y = top; y <= bottom; y += 2)
        {
            // The line can sit on the symbol's outer edge (ZXing reports it there for the outermost code),
            // where anti-aliasing leaves it light: start from the nearest dark pixel within 3 pixels.
            var start = Enumerable.Range(0, 7).Select(d => cx + (d % 2 == 0 ? d / 2 : -(d + 1) / 2))
                .Where(px => px >= 0 && px < bmp.Width).FirstOrDefault(px => IsDark(bmp.GetPixel(px, y)), -1);
            if (start < 0) continue;
            var l = start;
            while (l > 0 && IsDark(bmp.GetPixel(l - 1, y))) l--;
            var r = start;
            while (r < bmp.Width - 1 && IsDark(bmp.GetPixel(r + 1, y))) r++;
            lefts.Add(l);
            rights.Add(r + 1);
        }
        if (lefts.Count == 0) return null;
        lefts.Sort();
        rights.Sort();
        return (lefts[lefts.Count / 2], rights[rights.Count / 2]);
    }

    private static bool IsDark(SKColor c) => c.Alpha > 0 && (c.Red * 299 + c.Green * 587 + c.Blue * 114) / 1000 < 128;

    private static string StripCodabarStartStop(string v)
    {
        if (v.Length >= 2 && IsCodabarGuard(v[0]) && IsCodabarGuard(v[^1])) return v[1..^1];
        return v;
    }

    private static bool IsCodabarGuard(char c) => char.ToUpperInvariant(c) is >= 'A' and <= 'D';

    private static IReadOnlyList<TextRun> ExtractText(PdfPage page, PageFrame frame)
    {
        var listener = new WordListener(frame);
        new PdfCanvasProcessor(listener).ProcessPageContent(page);
        return listener.BuildWords();
    }

    /// <summary>
    /// The page as PDFium renders it: CropBox (intersected with MediaBox) with /Rotate applied.
    /// Maps user-space points to a horizontal offset from the rendered page's left edge.
    /// </summary>
    private readonly record struct PageFrame(float Left, float Bottom, float Width, float Height, int Rotation)
    {
        public float RenderedWidth => Rotation is 90 or 270 ? Height : Width;

        public static PageFrame For(PdfPage page)
        {
            var media = page.GetMediaBox();
            var crop = page.GetCropBox() ?? media;
            var left = Math.Max(media.GetLeft(), crop.GetLeft());
            var bottom = Math.Max(media.GetBottom(), crop.GetBottom());
            var right = Math.Min(media.GetRight(), crop.GetRight());
            var top = Math.Min(media.GetTop(), crop.GetTop());
            if (right <= left || top <= bottom)
            {
                left = media.GetLeft(); bottom = media.GetBottom(); right = media.GetRight(); top = media.GetTop();
            }
            var rotation = ((page.GetRotation() % 360) + 360) % 360;
            return new PageFrame(left, bottom, right - left, top - bottom, rotation);
        }

        public float RenderedX(float x, float y)
        {
            var dx = x - Left;
            var dy = y - Bottom;
            return Rotation switch
            {
                90 => dy,
                180 => Width - dx,
                270 => Height - dy,
                _ => dx
            };
        }
    }

    /// <summary>
    /// Collects the page's glyphs and builds words from them. Within one text-show a word ends at whitespace.
    /// Across text-shows a glyph continues the word when it sits on the previous glyph's base line, right after
    /// it: Esko draws each digit of a number as its own text-show, and those digits must form one number.
    /// </summary>
    // Thresholds for joining glyphs of different text-shows, relative to the previous glyph's height h.
    private const float MinDirectionDot = 0.9998f;
    private const float MaxBaselineOffset = 0.2f;
    private const float MinGap = -0.2f;
    private const float MaxGap = 0.3f;
    // The gap is also capped at 0.2 em: with a tall ascent (Frutiger LT Std Cn, 0.93 em) 0.3 h would be 0.28 em,
    // wider than a space (≥ 0.25 em), and "Lot" followed by a number in its own text-show would become one word.
    private const float MaxGapEm = 0.2f;

    /// <summary>
    /// Whether a glyph drawn in a later text-show continues the word ending in the previous glyph: same base-line
    /// direction, on the previous base line and starting right after it. Points are user-space base-line ends;
    /// prevHeight is the previous glyph's base-line-to-ascent distance, prevFontSize its font size in user space.
    /// </summary>
    internal static bool ContinuesWord((float X, float Y) prevStart, (float X, float Y) prevEnd, float prevHeight,
        float prevFontSize, (float X, float Y) start, (float X, float Y) end)
    {
        var (px, py) = (prevEnd.X - prevStart.X, prevEnd.Y - prevStart.Y);
        var (gx, gy) = (end.X - start.X, end.Y - start.Y);
        var pl = MathF.Sqrt(px * px + py * py);
        var gl = MathF.Sqrt(gx * gx + gy * gy);
        if (pl <= 0 || gl <= 0) return false;
        var (ux, uy) = (px / pl, py / pl);
        if (ux * gx / gl + uy * gy / gl < MinDirectionDot) return false;
        var h = prevHeight > 0 ? prevHeight : prevFontSize;
        var (dx, dy) = (start.X - prevEnd.X, start.Y - prevEnd.Y);
        var along = ux * dx + uy * dy;
        var across = MathF.Abs(ux * dy - uy * dx);
        return across <= MaxBaselineOffset * h && along >= MinGap * h
            && along <= MathF.Min(MaxGap * h, MaxGapEm * (prevFontSize > 0 ? prevFontSize : h));
    }

    private sealed class WordListener : IEventListener
    {
        private readonly PageFrame _frame;
        private readonly List<Glyph> _glyphs = new();
        private int _show;

        public WordListener(PageFrame frame) => _frame = frame;

        /// <summary>A glyph in content order (base line in user space, rendered x of its box's left and right
        /// middles), or a whitespace break when Text is null.</summary>
        private readonly record struct Glyph(string? Text, int Show, Vector? Start, Vector? End, float Height,
            float FontSize, float Xa, float Xb);

        /// <summary>The page's words in content order; call after the page content has been processed.</summary>
        public List<TextRun> BuildWords()
        {
            var runs = new List<TextRun>();
            var word = new System.Text.StringBuilder();
            Glyph? first = null, last = null;
            void Flush()
            {
                if (word.Length > 0 && first is { } f && last is { } l)
                    runs.Add(new TextRun(word.ToString(), (f.Xa + l.Xb) / 2f));
                word.Clear(); first = null; last = null;
            }

            foreach (var g in _glyphs)
            {
                if (g.Text is null) { Flush(); continue; }
                if (last is { } prev && prev.Show != g.Show && !Continues(prev, g)) Flush();
                first ??= g;
                last = g;
                word.Append(g.Text);
            }
            Flush();
            return runs;
        }

        private static bool Continues(Glyph prev, Glyph g) =>
            ContinuesWord((prev.Start!.Get(0), prev.Start.Get(1)), (prev.End!.Get(0), prev.End.Get(1)), prev.Height,
                prev.FontSize, (g.Start!.Get(0), g.Start.Get(1)), (g.End!.Get(0), g.End.Get(1)));

        public void EventOccurred(IEventData data, EventType type)
        {
            if (type != EventType.RENDER_TEXT || data is not TextRenderInfo info) return;
            var show = _show++;
            var fontSize = FontSizeInUserSpace(info);

            foreach (var ch in info.GetCharacterRenderInfos())
            {
                var text = ch.GetText();
                if (string.IsNullOrEmpty(text) || text.All(char.IsWhiteSpace))
                {
                    _glyphs.Add(new Glyph(null, show, null, null, 0, 0, 0, 0));
                    continue;
                }
                var baseline = ch.GetBaseline();
                var ascent = ch.GetAscentLine();
                // Each word gets its own centre: the middle of its glyph box, i.e. halfway between base line and
                // ascent line across the word. For turned text the base line alone is one side of the glyphs.
                var xa = Mid(baseline.GetStartPoint(), ascent.GetStartPoint());
                var xb = Mid(baseline.GetEndPoint(), ascent.GetEndPoint());
                var height = ascent.GetStartPoint().Subtract(baseline.GetStartPoint()).Length();
                if (height <= 0) height = fontSize;
                _glyphs.Add(new Glyph(text, show, baseline.GetStartPoint(), baseline.GetEndPoint(), height, fontSize,
                    xa, xb));
            }
        }

        private static float FontSizeInUserSpace(TextRenderInfo info)
        {
            var m = info.GetTextMatrix().Multiply(info.GetGraphicsState().GetCtm());
            return new Vector(0, info.GetFontSize(), 0).Cross(m).Length();
        }

        private float Mid(Vector baseline, Vector ascent) =>
            (_frame.RenderedX(baseline.Get(0), baseline.Get(1)) + _frame.RenderedX(ascent.Get(0), ascent.Get(1))) / 2f;

        public ICollection<EventType> GetSupportedEvents() => new[] { EventType.RENDER_TEXT };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _doc.Close();
        _stream.Dispose();
    }
}
