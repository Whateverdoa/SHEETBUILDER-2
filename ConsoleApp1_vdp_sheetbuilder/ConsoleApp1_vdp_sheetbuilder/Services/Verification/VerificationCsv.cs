using System.Text;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>
/// Standard VDP CSV: header Kolom_1,pdf_1,omschrijving_1,Kolom_2,... (lanes of 3 columns).
/// Rows and lanes are 1-based.
/// </summary>
public sealed class VerificationCsv
{
    private readonly List<string[]> _rows;

    private VerificationCsv(int laneCount, List<string[]> rows)
    {
        LaneCount = laneCount;
        _rows = rows;
    }

    public int LaneCount { get; }
    public int RowCount => _rows.Count;

    public string Value(int row, int lane) => Cell(row, lane, 0);
    public string Background(int row, int lane) => Cell(row, lane, 1);
    public string Description(int row, int lane) => Cell(row, lane, 2);

    public bool IsCovered(int row, int lane, IReadOnlyCollection<string> covering)
    {
        var bg = Background(row, lane).Trim();
        return covering.Any(c => string.Equals(c.Trim(), bg, StringComparison.OrdinalIgnoreCase));
    }

    private string Cell(int row, int lane, int offset)
    {
        if (row < 1 || row > RowCount) throw new ArgumentOutOfRangeException(nameof(row));
        if (lane < 1 || lane > LaneCount) throw new ArgumentOutOfRangeException(nameof(lane));
        var fields = _rows[row - 1];
        var idx = (lane - 1) * 3 + offset;
        return idx < fields.Length ? fields[idx] : string.Empty;
    }

    public static VerificationCsv Load(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8).TrimStart('﻿');
        var firstLineEnd = text.IndexOfAny(new[] { '\r', '\n' });
        var headerLine = firstLineEnd < 0 ? text : text[..firstLineEnd];
        var delimiter = headerLine.Contains(',') ? ',' : headerLine.Contains(';') ? ';' : ',';

        var records = Parse(text, delimiter);
        if (records.Count == 0) throw new InvalidDataException("CSV is empty; expected header Kolom_1,pdf_1,omschrijving_1,...");

        var header = records[0].Select(h => h.Trim()).ToArray();
        if (header.Length == 0 || header.Length % 3 != 0)
            throw new InvalidDataException("CSV header must be Kolom_1,pdf_1,omschrijving_1,Kolom_2,... (groups of three columns).");
        var lanes = header.Length / 3;
        for (var k = 1; k <= lanes; k++)
        {
            var i = (k - 1) * 3;
            if (!header[i].Equals($"Kolom_{k}", StringComparison.OrdinalIgnoreCase) ||
                !header[i + 1].Equals($"pdf_{k}", StringComparison.OrdinalIgnoreCase) ||
                !header[i + 2].Equals($"omschrijving_{k}", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Non-standard CSV header at lane {k}: expected Kolom_{k},pdf_{k},omschrijving_{k}.");
        }

        // Row r = page r: only trailing blank lines (editor/CRLF leftovers) are dropped; a blank row in the
        // middle stays a row so every later row keeps its page.
        var rows = records.Skip(1).ToList();
        while (rows.Count > 0 && rows[^1].All(f => string.IsNullOrWhiteSpace(f))) rows.RemoveAt(rows.Count - 1);
        return new VerificationCsv(lanes, rows);
    }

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
