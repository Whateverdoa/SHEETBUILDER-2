using System.Text;
using System.Text.RegularExpressions;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>How a CSV's header was understood (see <see cref="VerificationCsv.Read"/>).</summary>
public enum CsvLayout { Supported, DfNaarCsv, Unrecognised }

/// <summary>One non-empty named cell of a row (used for diagnostics and the CSV-ownership check).</summary>
public sealed record CsvCell(int Lane, string Column, string Value);

/// <summary>
/// The result of reading a CSV: a supported layout carries the CSV; an unsupported but readable one carries why it
/// cannot be checked (the job is then Not checked, never Blocked). An unreadable file throws instead (fail closed).
/// </summary>
public sealed record CsvReadResult(CsvLayout Layout, VerificationCsv? Csv, string? ReasonCode, string? Headline)
{
    public bool IsSupported => Csv is not null;
    public DfNaarCsvData? DfNaarCsv { get; init; }
}

/// <summary>Stable codes for why a job was not checked (aggregated in reports; display text is separate).</summary>
public static class NotCheckedReasons
{
    public const string Off = "verification-off";
    public const string NoCsv = "no-csv";
    public const string UnknownLayout = "csv-layout-unknown";
    public const string DfNaarCsv = "csv-layout-df-naar-csv";
    public const string NothingVerifiable = "no-lane-verifiable";
    public const string Shadow = "shadow-advisory";
    public const string CsvUnconfirmed = "csv-unconfirmed";
    public const string CombinedPdf = "combined-pdf";
}

/// <summary>Stable codes for why a job was Blocked without a full check.</summary>
public static class BlockReasons
{
    public const string CsvContentMismatch = "csv-content-mismatch";
}

/// <summary>
/// A VDP CSV with one group of columns per lane, recognised by column name (case-insensitive, suffix _k):
/// the value <c>Kolom_k</c> (else the lowest <c>kolom&lt;n&gt;_k</c>), the background <c>pdf_k</c> (stans.pdf = no label),
/// the roll text <c>omschrijving_k</c> (optional) and the barcode payload <c>url_k</c> when present (else the value).
/// Other columns are kept for diagnostics. Column order and extra columns do not matter. Rows and lanes are 1-based.
/// </summary>
public sealed class VerificationCsv
{
    private sealed record Lane(int Value, int Background, int Description, int Barcode);

    private static readonly Regex LaneColumn = new(@"^(?<base>.+)_(?<k>\d+)$", RegexOptions.CultureInvariant);
    private static readonly Regex NumberedKolom = new(@"^kolom(?<n>\d+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly string[] DfNaarCsvColumns = { "pdf", "omschrijving", "artnr", "sluitbarcode" };

    private readonly string[] _header;
    private readonly int[] _laneOf;
    private readonly Lane[] _lanes;
    private readonly List<string[]> _rows;

    private VerificationCsv(string[] header, int[] laneOf, Lane[] lanes, List<string[]> rows)
    {
        _header = header;
        _laneOf = laneOf;
        _lanes = lanes;
        _rows = rows;
    }

    public int LaneCount => _lanes.Length;
    public int RowCount => _rows.Count;

    public string Value(int row, int lane) => Cell(row, Of(lane).Value);
    public string Background(int row, int lane) => Cell(row, Of(lane).Background);
    public string Description(int row, int lane) => Of(lane).Description < 0 ? string.Empty : Cell(row, Of(lane).Description);
    public string BarcodeValue(int row, int lane) => Cell(row, Of(lane).Barcode);
    public string ValueColumn(int lane) => _header[Of(lane).Value];
    public string BarcodeColumn(int lane) => _header[Of(lane).Barcode];

    public bool IsCovered(int row, int lane, IReadOnlyCollection<string> covering)
    {
        var bg = Background(row, lane).Trim();
        return covering.Any(c => string.Equals(c.Trim(), bg, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Every non-empty cell of the row that belongs to a lane, in header order.</summary>
    public IReadOnlyList<CsvCell> Cells(int row)
    {
        CheckRow(row);
        var fields = _rows[row - 1];
        var cells = new List<CsvCell>();
        for (var i = 0; i < _header.Length; i++)
        {
            if (_laneOf[i] == 0 || i >= fields.Length || string.IsNullOrWhiteSpace(fields[i])) continue;
            cells.Add(new CsvCell(_laneOf[i], _header[i], fields[i]));
        }
        return cells;
    }

    private Lane Of(int lane)
    {
        if (lane < 1 || lane > LaneCount) throw new ArgumentOutOfRangeException(nameof(lane));
        return _lanes[lane - 1];
    }

    private void CheckRow(int row)
    {
        if (row < 1 || row > RowCount) throw new ArgumentOutOfRangeException(nameof(row));
    }

    private string Cell(int row, int index)
    {
        CheckRow(row);
        var fields = _rows[row - 1];
        return index < fields.Length ? fields[index] : string.Empty;
    }

    /// <summary>A supported CSV, or an <see cref="InvalidDataException"/> saying why its layout cannot be checked.</summary>
    public static VerificationCsv Load(string path)
    {
        var result = Read(path);
        return result.Csv ?? throw new InvalidDataException(result.Headline);
    }

    /// <summary>
    /// Reads the file and recognises its layout. Throws for an unreadable or empty file (the caller fails closed);
    /// a readable file whose header is not a supported layout returns the reason instead.
    /// </summary>
    public static CsvReadResult Read(string path) => Read(path, includeDfNaarCsvData: false);

    public static CsvReadResult Read(string path, bool includeDfNaarCsvData)
    {
        var records = ReadRecords(path);
        if (records.Count == 0 || records[0].All(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("CSV is empty; expected a header such as Kolom_1,pdf_1,omschrijving_1,...");
        var header = records[0].Select(h => h.Trim()).ToArray();

        // Row r = page r: only trailing blank lines (editor/CRLF leftovers) are dropped; a blank row in the
        // middle stays a row so every later row keeps its page.
        var rows = records.Skip(1).ToList();
        while (rows.Count > 0 && rows[^1].All(f => string.IsNullOrWhiteSpace(f))) rows.RemoveAt(rows.Count - 1);

        var laneOf = new int[header.Length];
        var byLane = new SortedDictionary<int, List<(string Base, int Index)>>();
        for (var i = 0; i < header.Length; i++)
        {
            var m = LaneColumn.Match(header[i]);
            if (!m.Success || !int.TryParse(m.Groups["k"].Value, out var k) || k < 1) continue;
            laneOf[i] = k;
            if (!byLane.TryGetValue(k, out var list)) byLane[k] = list = new();
            list.Add((m.Groups["base"].Value, i));
        }

        if (byLane.Count == 0)
            return Unrecognised($"no lane columns (expected names such as Kolom_1, pdf_1, omschrijving_1; found: {Found(header)})");
        if (byLane.Keys.First() != 1 || byLane.Keys.Last() != byLane.Count)
            return Unrecognised($"lanes must run 1..n without gaps (found lanes {string.Join(", ", byLane.Keys)})");

        if (byLane.Values.All(IsDfNaarCsvLane))
            return new CsvReadResult(CsvLayout.DfNaarCsv, null, NotCheckedReasons.DfNaarCsv,
                "Not checked: df_naar_csv CSV (pdf, omschrijving, Artnr, sluitbarcode per lane) is not supported by the check yet")
            {
                DfNaarCsv = includeDfNaarCsvData ? new DfNaarCsvData(header, rows) : null
            };

        var lanes = new Lane[byLane.Count];
        foreach (var (k, columns) in byLane)
        {
            var problem = RecogniseLane(k, columns, header, out var lane);
            if (problem is not null) return Unrecognised(problem);
            lanes[k - 1] = lane!;
        }
        return new CsvReadResult(CsvLayout.Supported, new VerificationCsv(header, laneOf, lanes, rows), null, null);
    }

    /// <summary>Every record of the file (header first), split like <see cref="Read(string)"/> does.</summary>
    internal static List<string[]> ReadRecords(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8).TrimStart('﻿');
        var firstLineEnd = text.IndexOfAny(new[] { '\r', '\n' });
        var headerLine = firstLineEnd < 0 ? text : text[..firstLineEnd];
        var delimiter = headerLine.Contains(',') ? ',' : headerLine.Contains(';') ? ';' : ',';
        return Parse(text, delimiter);
    }

    private static string? RecogniseLane(int k, List<(string Base, int Index)> columns, string[] header, out Lane? lane)
    {
        lane = null;
        int? Single(string name, out string? problem)
        {
            var hits = columns.Where(c => string.Equals(c.Base, name, StringComparison.OrdinalIgnoreCase)).ToList();
            problem = hits.Count > 1 ? $"lane {k} has two {name} columns ({string.Join(", ", hits.Select(h => header[h.Index]))})" : null;
            return hits.Count == 1 ? hits[0].Index : null;
        }

        var kolom = Single("kolom", out var problem);
        if (problem is not null) return problem;
        var value = kolom ?? columns
            .Select(c => (c.Index, M: NumberedKolom.Match(c.Base)))
            .Where(c => c.M.Success)
            .OrderBy(c => int.Parse(c.M.Groups["n"].Value))
            .Select(c => (int?)c.Index)
            .FirstOrDefault();
        if (value is null) return $"lane {k} has no Kolom_{k} column (found: {Found(columns.Select(c => header[c.Index]))})";

        var pdf = Single("pdf", out problem);
        if (problem is not null) return problem;
        if (pdf is null) return $"lane {k} has no pdf column (pdf_{k}; found: {Found(columns.Select(c => header[c.Index]))})";

        var description = Single("omschrijving", out problem);
        if (problem is not null) return problem;
        var url = Single("url", out problem);
        if (problem is not null) return problem;

        lane = new Lane(value.Value, pdf.Value, description ?? -1, url ?? value.Value);
        return null;
    }

    private static bool IsDfNaarCsvLane(List<(string Base, int Index)> columns) =>
        !columns.Any(c => string.Equals(c.Base, "kolom", StringComparison.OrdinalIgnoreCase) || NumberedKolom.IsMatch(c.Base))
        && DfNaarCsvColumns.All(n => columns.Any(c => string.Equals(c.Base, n, StringComparison.OrdinalIgnoreCase)));

    private static string Found(IEnumerable<string> names)
    {
        var list = names.Where(n => n.Length > 0).ToList();
        return list.Count <= 8 ? string.Join(", ", list) : string.Join(", ", list.Take(8)) + $", … ({list.Count} columns)";
    }

    private static CsvReadResult Unrecognised(string explanation) =>
        new(CsvLayout.Unrecognised, null, NotCheckedReasons.UnknownLayout, $"Not checked: CSV layout not recognised — {explanation}");

    // RFC-4180 parser: quoted fields, doubled quotes, CR/LF/CRLF record separators.
    private static List<string[]> Parse(string text, char delimiter)
    {
        var records = new List<string[]>();
        var fields = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;

        void EndField() { fields.Add(sb.ToString()); sb.Clear(); }
        void EndRecord() { EndField(); records.Add(fields.ToArray()); fields.Clear(); }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = false;
                }
                else sb.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == delimiter) EndField();
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                EndRecord();
            }
            else sb.Append(c);
        }
        if (sb.Length > 0 || fields.Count > 0) EndRecord();
        return records;
    }
}
