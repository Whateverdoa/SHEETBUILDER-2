namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

public interface IPageInspector : IDisposable
{
    int PageCount { get; }

    /// <summary>
    /// Reads barcodes and positioned text from a 1-based page. Each retry band (left/right in PDF points)
    /// is re-rendered at a higher resolution and decoded separately to catch barcodes missed on the full pass.
    /// </summary>
    PageReading Read(int pageNumber, IReadOnlyList<(float Left, float Right)>? retryBands = null);
}

public interface IPageInspectorFactory
{
    IPageInspector Open(string pdfPath);
}
