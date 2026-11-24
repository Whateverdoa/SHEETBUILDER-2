namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum VerificationOutcome { Passed, PassedWithWarnings, Blocked, NotChecked }

/// <summary>
/// Per-lane totals over the checked rows. Ok/Wrong/NotRead count barcodes, TextWrong/TextNotRead count
/// printed numbers. ContainsColumn is the CSV column (e.g. "Kolom_1") most of the lane's wrong barcodes equal.
/// </summary>
public record LaneFinding(
    int Lane, int Ok, int Wrong, int NotRead, int TextWrong, int TextNotRead, string? ContainsColumn, string Summary);

/// <summary>One problem on one row and lane. Kind: wrong, not-read, text-wrong, text-not-read.</summary>
public record RowProblem(int Row, int Lane, string Expected, string? Actual, string Kind);

public record VerificationReport(
    VerificationOutcome Outcome,
    string Headline,
    VerificationMode Mode,
    int CsvRows,
    int PdfPages,
    int RowsChecked,
    IReadOnlyList<LaneFinding> Lanes,
    IReadOnlyList<RowProblem> Examples)
{
    public const int MaxExamples = 20;

    /// <summary>Barcodes with the same value on every checked row that match no CSV column: ignored as artwork.</summary>
    public IReadOnlyList<string> StaticBarcodes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Decodes ignored as misreads: in a symbology none of this job's CSV-matching barcodes use, with a value that
    /// is no CSV column of its row (ZXing finds EAN-8 in printed text and QR modules).
    /// </summary>
    public int IgnoredMisreads { get; init; }

    /// <summary>The CSV this report was checked against, relative to the Cerm root with '/' separators (null when none).</summary>
    public string? CsvPath { get; init; }

    /// <summary>Which row selection produced the checked rows (roll boundaries, or first and last rows without roll structure).</summary>
    public RowSelectionKind Selection { get; init; }

    /// <summary>Roll texts that disagree with the rolls of their lane: blocking.</summary>
    public IReadOnlyList<string> RollProblems { get; init; } = Array.Empty<string>();

    /// <summary>Rolls without roll text, or whose roll text has no number range: warnings only.</summary>
    public IReadOnlyList<string> RollWarnings { get; init; } = Array.Empty<string>();
}
