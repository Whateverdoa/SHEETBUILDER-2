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

    private static readonly BarcodeFormat[] Formats =
    {
        BarcodeFormat.QR_CODE, BarcodeFormat.DATA_MATRIX, BarcodeFormat.CODE_128,
        BarcodeFormat.CODABAR, BarcodeFormat.EAN_13, BarcodeFormat.EAN_8, BarcodeFormat.UPC_A
    };

    private readonly byte[] _pdfBytes;
    private readonly PdfDocument _doc;

    public PdfPageInspector(string pdfPath)
    {
        _pdfBytes = File.ReadAllBytes(pdfPath);
        _doc = new PdfDocument(new PdfReader(new MemoryStream(_pdfBytes)));
    }

    public int PageCount => _doc.GetNumberOfPages();

    public PageReading Read(int pageNumber, IReadOnlyList<(float Left, float Right)>? retryBands = null)
    {
        var page = _doc.GetPage(pageNumber);
        var box = page.GetPageSize();
        var pageWidth = box.GetWidth();

        var barcodes = new List<DecodedBarcode>();
        using (var bmp = Render(pageNumber, FirstPassDpi))
        {
            foreach (var r in CreateReader().DecodeMultiple(bmp) ?? Array.Empty<Result>())
                AddResult(barcodes, r, FirstPassDpi, 0);
        }

        if (retryBands is { Count: > 0 })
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
                var r = CreateReader().Decode(crop);
                if (r != null) AddResult(barcodes, r, RetryDpi, x0);
            }
        }

        return new PageReading(pageNumber, pageWidth, barcodes, ExtractText(page, box.GetLeft()));
    }

    // PDFtoImage is annotated for Android/iOS/browser/Linux/macOS/Windows, which covers every platform we deploy to.
#pragma warning disable CA1416
    private SKBitmap Render(int pageNumber, int dpi) =>
        Conversion.ToImage(_pdfBytes, page: pageNumber - 1, options: new RenderOptions(Dpi: dpi));
#pragma warning restore CA1416

    private static BarcodeReader CreateReader() => new()
    {
        AutoRotate = false,
        Options = new ZXing.Common.DecodingOptions { TryHarder = true, PossibleFormats = Formats }
    };

    private static void AddResult(List<DecodedBarcode> into, Result r, int dpi, int pixelOffsetX)
    {
        if (r.ResultPoints is not { Length: > 0 }) return;
        var minX = r.ResultPoints.Min(p => p.X);
        var maxX = r.ResultPoints.Max(p => p.X);
        var centre = (pixelOffsetX + (minX + maxX) / 2f) * 72f / dpi;

        var value = r.Text ?? "";
        if (r.BarcodeFormat == BarcodeFormat.CODABAR) value = StripCodabarStartStop(value);

        // Skip duplicates from the retry pass (same value at roughly the same place).
        if (into.Any(b => b.Value == value && Math.Abs(b.CentreX - centre) < 20f)) return;
        into.Add(new DecodedBarcode(value, r.BarcodeFormat.ToString(), centre));
    }

    private static string StripCodabarStartStop(string v)
    {
        if (v.Length >= 2 && IsCodabarGuard(v[0]) && IsCodabarGuard(v[^1])) return v[1..^1];
        return v;
    }

    private static bool IsCodabarGuard(char c) => char.ToUpperInvariant(c) is >= 'A' and <= 'D';

    private static IReadOnlyList<TextRun> ExtractText(PdfPage page, float pageLeft)
    {
        var listener = new WordListener(pageLeft);
        new PdfCanvasProcessor(listener).ProcessPageContent(page);
        return listener.Runs;
    }

    private sealed class WordListener : IEventListener
    {
        private readonly float _pageLeft;
        public List<TextRun> Runs { get; } = new();

        public WordListener(float pageLeft) => _pageLeft = pageLeft;

        public void EventOccurred(IEventData data, EventType type)
        {
            if (type != EventType.RENDER_TEXT || data is not TextRenderInfo info) return;
            var text = info.GetText();
            if (string.IsNullOrWhiteSpace(text)) return;
            var a = info.GetBaseline().GetStartPoint();
            var b = info.GetBaseline().GetEndPoint();
            var centre = (a.Get(0) + b.Get(0)) / 2f - _pageLeft;
            foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                Runs.Add(new TextRun(word, centre));
        }

        public ICollection<EventType> GetSupportedEvents() => new[] { EventType.RENDER_TEXT };
    }

    public void Dispose() => _doc.Close();
}
