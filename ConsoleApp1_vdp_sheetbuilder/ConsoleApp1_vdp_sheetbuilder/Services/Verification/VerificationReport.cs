namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum VerificationOutcome { Passed, PassedWithWarnings, Blocked, NotChecked }

/// <summary>
/// Per-lane totals over the checked rows. Ok/Wrong/NotRead count barcodes, TextWrong/TextNotRead count
/// printed numbers. ContainsColumn is the CSV column (e.g. "Kolom_1") most of the lane's wrong barcodes equal.
/// </summary>
public record LaneFinding(
    int Lane, int Ok, int Wrong, int NotRead, int TextWrong, int TextNotRead, string? ContainsColumn, string Summary)
{
    /// <summary>Barcode types determined for this lane (decoded values matched the CSV on enough rows); empty for text-only lanes.</summary>
    public IReadOnlyList<string> Symbologies { get; init; } = Array.Empty<string>();

    /// <summary>What verified the lane. Reports stored before Stage 1 read back as Barcode.</summary>
    public LaneVerifiedBy VerifiedBy { get; init; } = LaneVerifiedBy.Barcode;

    /// <summary>Why the lane could not be checked (only when <see cref="VerifiedBy"/> is NotChecked).</summary>
    public string? NotCheckedReason { get; init; }

    // Records compare lists by reference; two equal reports must compare equal (parallel vs sequential runs).
    public virtual bool Equals(LaneFinding? other) =>
        other is not null && Lane == other.Lane && Ok == other.Ok && Wrong == other.Wrong && NotRead == other.NotRead
        && TextWrong == other.TextWrong && TextNotRead == other.TextNotRead && ContainsColumn == other.ContainsColumn
        && Summary == other.Summary && VerifiedBy == other.VerifiedBy && NotCheckedReason == other.NotCheckedReason
        && Symbologies.SequenceEqual(other.Symbologies);

    public override int GetHashCode() => HashCode.Combine(Lane, Ok, Wrong, NotRead, Summary, VerifiedBy);
}

/// <summary>Evidence a lane was verified with.</summary>
public enum LaneVerifiedBy { Barcode, Text, Both, NotChecked }

/// <summary>One problem on one row and lane. Kind: wrong, not-read, text-wrong, text-not-read.</summary>
public record RowProblem(int Row, int Lane, string Expected, string? Actual, string Kind);

/// <summary>
/// An operator's confirmation that a barcode with this symbology and value is fixed artwork (matched ordinally on both).
/// </summary>
public record FixedBarcodeApproval(string Symbology, string Value, string ConfirmedBy, DateTime ConfirmedAt);

/// <summary>
/// A non-CSV barcode with the same value on at least half of the checked rows. Symbology is the format most of its
/// decodes have; Lanes are the lanes it was found in; Rows the checked rows it was on. Unconfirmed it blocks, and
/// Message asks whether it is fixed artwork; confirmed, ConfirmedBy/At are set and Message is the confirmation note.
/// </summary>
public record FixedBarcodeFinding(
    string Symbology, string Value, IReadOnlyList<int> Lanes, int Rows, string? ConfirmedBy, DateTime? ConfirmedAt,
    string Message);

/// <summary>The note shown for a fixed barcode an operator confirmed as fixed artwork.</summary>
public static class FixedBarcodeNote
{
    /// <summary>Dated with the server's local day (confirmations are stored in UTC).</summary>
    public static string Confirmed(string symbology, string value, string confirmedBy, DateTime confirmedAt) =>
        Confirmed(symbology, value, confirmedBy, confirmedAt, TimeZoneInfo.Local);

    /// <summary>
    /// <paramref name="confirmedAt"/> is UTC; an unspecified kind (as SQLite returns it) is read as UTC too. A local
    /// value is used as is. The date is the day in <paramref name="zone"/>, as yyyy-MM-dd.
    /// </summary>
    public static string Confirmed(string symbology, string value, string confirmedBy, DateTime confirmedAt,
        TimeZoneInfo zone)
    {
        var local = confirmedAt.Kind == DateTimeKind.Local
            ? confirmedAt
            : TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(confirmedAt, DateTimeKind.Utc), zone);
        return $"fixed barcode {symbology} '{value}' confirmed by {confirmedBy} on " +
               local.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }
}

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

    /// <summary>Why the job was Not checked, as a stable code from <see cref="NotCheckedReasons"/> (null otherwise).</summary>
    public string? NotCheckedReason { get; init; }

    /// <summary>Values of all <see cref="FixedBarcodes"/>, confirmed or not (kept for older readers).</summary>
    public IReadOnlyList<string> StaticBarcodes { get; init; } = Array.Empty<string>();

    /// <summary>Non-CSV barcodes with one value on at least half of the checked rows; unconfirmed ones block.</summary>
    public IReadOnlyList<FixedBarcodeFinding> FixedBarcodes { get; init; } = Array.Empty<FixedBarcodeFinding>();

    /// <summary>Informational notes, such as fixed barcodes confirmed earlier.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The outcome once every unconfirmed fixed barcode is confirmed. Set only when unconfirmed fixed barcodes are
    /// the only blocking reason; null otherwise (confirming them would not release the job).
    /// </summary>
    public VerificationOutcome? OutcomeIfFixedConfirmed { get; init; }

    /// <summary>The headline that goes with <see cref="OutcomeIfFixedConfirmed"/>; null whenever that is null.</summary>
    public string? HeadlineIfFixedConfirmed { get; init; }

    /// <summary>
    /// The headline once every unconfirmed fixed barcode is confirmed while other reasons still block the job: the
    /// blocking reasons without the "is this fixed artwork?" messages. Set only when unconfirmed fixed barcodes come
    /// with other blocking reasons (otherwise <see cref="HeadlineIfFixedConfirmed"/> applies); null otherwise.
    /// </summary>
    public string? HeadlineWithoutFixed { get; init; }

    /// <summary>
    /// Decodes ignored as misreads: in a symbology none of this job's CSV-matching barcodes use, with a value that
    /// is no CSV column of its row (ZXing finds EAN-8 in printed text and QR modules).
    /// </summary>
    public int IgnoredMisreads { get; init; }

    /// <summary>The CSV this report was checked against, relative to the Cerm root with '/' separators (null when none).</summary>
    public string? CsvPath { get; init; }

    /// <summary>Which row selection produced the checked rows (roll boundaries, or first and last rows without roll structure).</summary>
    public RowSelectionKind Selection { get; init; }

    /// <summary>
    /// With <see cref="RowSelectionKind.FirstAndLast"/> (no roll structure): how many rows were taken from the start
    /// and from the end (Verification:FallbackRows). Null otherwise.
    /// </summary>
    public int? FallbackRows { get; init; }

    /// <summary>Roll texts that disagree with the rolls of their lane: blocking.</summary>
    public IReadOnlyList<string> RollProblems { get; init; } = Array.Empty<string>();

    /// <summary>Rolls without roll text, or whose roll text has no number range: warnings only.</summary>
    public IReadOnlyList<string> RollWarnings { get; init; } = Array.Empty<string>();

    /// <summary>How the CSV was chosen (Shadow), with the candidates and the content samples; null when not recorded.</summary>
    public CsvChoice? CsvChoice { get; init; }

    /// <summary>Why the job was Blocked without a full check, as a code from <see cref="BlockReasons"/> (null otherwise).</summary>
    public string? BlockReason { get; init; }
}

/// <summary>
/// How Shadow chose the CSV. ChosenBy: operator, folder, name, content or name+content. Candidates are the CSVs the
/// lookup considered (best first), Samples the R4 content samples. NamePointedTo is the name pick when content chose
/// another CSV. OperatorMessage is the D1 message when the picked CSV did not match the PDF.
/// </summary>
public sealed record CsvChoice(
    string ChosenBy,
    IReadOnlyList<CsvCandidate> Candidates,
    IReadOnlyList<ContentSample> Samples,
    string? NamePointedTo,
    string? OperatorMessage);
