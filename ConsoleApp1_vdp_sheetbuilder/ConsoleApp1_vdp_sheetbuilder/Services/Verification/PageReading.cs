namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>A decoded barcode. CentreX is in PDF points from the page's left edge.</summary>
public record DecodedBarcode(string Value, string Format, float CentreX);

/// <summary>A word of text with the horizontal centre of its base line, in PDF points from the left edge.</summary>
public record TextRun(string Text, float CentreX);

public record PageReading(
    int PageNumber,
    float PageWidth,
    IReadOnlyList<DecodedBarcode> Barcodes,
    IReadOnlyList<TextRun> Text);
