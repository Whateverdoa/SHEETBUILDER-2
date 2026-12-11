namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

public interface IPageInspector : IDisposable
{
    int PageCount { get; }

    /// <summary>
    /// Reads barcodes and positioned text from a 1-based page. Each retry band (left/right in PDF points)
    /// is re-rendered at a higher resolution and decoded separately to catch barcodes missed on the full pass.
    /// <paramref name="formats"/> (BarcodeFormat names as in <see cref="DecodedBarcode.Format"/>) limits decoding
    /// to those symbologies; null or no known name decodes every supported one.
    /// </summary>
    PageReading Read(int pageNumber, IReadOnlyList<(float Left, float Right)>? retryBands = null,
        IReadOnlyCollection<string>? formats = null);

    /// <summary>
    /// Reads a page to determine which barcode types it carries: one reader per supported symbology, so a lenient
    /// reader cannot claim another type's barcode. Slower than <see cref="Read"/>; used on a few rows per lane.
    /// </summary>
    PageReading Discover(int pageNumber) => Read(pageNumber);
}

public interface IPageInspectorFactory
{
    IPageInspector Open(string pdfPath);
}
