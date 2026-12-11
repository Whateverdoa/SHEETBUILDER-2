using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>Rows from the df_naar_csv generator. The CSV parser retains the original records and 1-based row and lane numbering.</summary>
public sealed class DfNaarCsvData
{
    private static readonly Regex Column = new(
        @"^(?<name>pdf|omschrijving|artnr|sluitbarcode|etiketnummer)_(?<lane>[1-9][0-9]*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static readonly string[] RequiredColumns = ["pdf", "omschrijving", "artnr", "sluitbarcode"];

    private readonly Dictionary<int, Dictionary<string, int>> _lanes = new();
    private readonly IReadOnlyList<string[]> _rows;

    public DfNaarCsvData(string[] header, IReadOnlyList<string[]> rows)
    {
        _rows = rows;
        var duplicate = false;
        for (var index = 0; index < header.Length; index++)
        {
            var column = Column.Match(header[index].Trim());
            if (!column.Success || !int.TryParse(column.Groups["lane"].Value, out var lane)) continue;
            if (!_lanes.TryGetValue(lane, out var columns))
                _lanes[lane] = columns = new(StringComparer.OrdinalIgnoreCase);
            duplicate |= !columns.TryAdd(column.Groups["name"].Value, index);
        }

        HasLayout = !duplicate && _lanes.Count > 0 && _lanes.Keys.Max() == _lanes.Count
            && _lanes.Values.All(columns => RequiredColumns.All(columns.ContainsKey));
    }

    public int LaneCount => _lanes.Count;
    public int RowCount => _rows.Count;
    internal bool HasLayout { get; }
    internal bool HasNumbers(int lane) => _lanes[lane].ContainsKey("etiketnummer");

    internal string Cell(int row, int lane, string name)
    {
        var fields = _rows[row - 1];
        return _lanes[lane].TryGetValue(name, out var index) && index < fields.Length
            ? fields[index].Trim() : string.Empty;
    }
}

/// <summary>Checks numbered artwork and the two generated closing labels of a sale roll.</summary>
public static class DfNaarCsvVerifier
{
    public const string LegacyReason = "df-naar-csv-legacy";
    public const string IncompleteReason = "df-naar-csv-incomplete";

    private const float NumberPositionTolerance = 8f;
    private static readonly string[] ClosingFormats = ["QR_CODE", "EAN_8", "EAN_13"];
    private const RegexOptions TextRegex = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private static readonly Regex ClosingFile = new(@"^sluitetiket_rol_(?<value>[0-9]+)\.pdf$", TextRegex);
    private static readonly Regex CsvClosingDescription = new(
        @"\|\s*Rol\s+(?<roll>[0-9]+)\s*\|\s*(?<value>[0-9]+)\s+etiketten\s*$", TextRegex);
    private static readonly Regex LegacyPrintedMarker = new(
        @"\bRol\s+(?<roll>[0-9]+)\s*\|\s*(?<value>[0-9]+)\s+etiketten\b", TextRegex);
    private static readonly Regex RollNumber = new(@"\bRol\s+(?<value>[0-9]+)\b", TextRegex);
    private static readonly Regex StandardCount = new(@"\bNetto\s+besteld\s*:\s*(?<value>[0-9]+)\b", TextRegex);
    private static readonly Regex EngelvaartCount = new(@"\b(?<value>[0-9]+)\s+netto\s+besteld\b(?!\s*:)", TextRegex);
    private static readonly Regex FirstNumber = new(@"\bBeginnummer\s*:\s*(?<value>[0-9]+)\b", TextRegex);
    private static readonly Regex LastNumber = new(@"\bEindnummer\s*:\s*(?<value>[0-9]+)\b", TextRegex);
    private static readonly Regex Number = new(@"(?<![\p{L}\p{N}.,/])[0-9]+(?![\p{L}\p{N}.,/])", RegexOptions.CultureInvariant);
    private static readonly Regex OrderVersion = new(@"_(?:herverwerkt_|selectie_)?[0-9]{8}_[0-9]{6}$", TextRegex);

    private sealed record Roll(int Lane, int Number, int Open, int Close, int? Count, IReadOnlyList<(int Row, string Number)> Numbers);
    private sealed record Check(Roll Roll, string? Number = null);
    private sealed record NumberSeen(string Value, float X);
    private sealed record ClosingInfo(string? Format, string? Count);
    private readonly record struct LegacyMarker(int Roll, int Count)
    {
        public override string ToString() => $"Rol {Roll} | {Count} etiketten";
    }

    private sealed record LegacyObservation(
        int Row, int Lane, LegacyMarker Expected, LegacyMarker? Actual, bool UniqueExpectedRoll, bool PageMatch);

    private sealed class LaneTally(int lane)
    {
        public int Lane { get; } = lane;
        public int TextOk { get; set; }
        public int TextWrong { get; set; }
        public int TextMissing { get; set; }
        public int BarcodeOk { get; set; }
        public int BarcodeWrong { get; set; }
        public int BarcodeMissing { get; set; }
        public HashSet<string> Formats { get; } = new(StringComparer.Ordinal);

        public LaneFinding Finding()
        {
            var by = (TextOk + TextWrong > 0, BarcodeOk + BarcodeWrong > 0) switch
            {
                (true, true) => LaneVerifiedBy.Both,
                (true, false) => LaneVerifiedBy.Text,
                (false, true) => LaneVerifiedBy.Barcode,
                _ => LaneVerifiedBy.NotChecked
            };
            return new LaneFinding(Lane, BarcodeOk, BarcodeWrong, BarcodeMissing, TextWrong, TextMissing, null,
                $"lane {Lane}: {TextOk} text fields and {BarcodeOk} closing barcodes match, " +
                $"{TextWrong + BarcodeWrong} differences, {TextMissing + BarcodeMissing} without evidence")
            {
                VerifiedBy = by,
                NotCheckedReason = by == LaneVerifiedBy.NotChecked ? "No reliable label evidence" : null,
                Symbologies = Formats.OrderBy(format => format, StringComparer.Ordinal).ToArray()
            };
        }
    }

    public static VerificationReport Verify(
        DfNaarCsvData csv, IPageInspector pages, string? orderNumber, VerificationOptions options, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (csv.RowCount != pages.PageCount)
            return Empty(VerificationOutcome.Blocked,
                $"CSV does not belong to this PDF: {csv.RowCount} rows, {pages.PageCount} pages");
        if (!csv.HasLayout)
            return Empty(VerificationOutcome.NotChecked, "Not checked: df_naar_csv lane columns are incomplete or ambiguous", IncompleteReason);

        var notes = new List<string>();
        var rolls = BuildRolls(csv, notes, ct);
        if (rolls.Count == 0)
        {
            if (notes.Count == 0) return VerifyLegacy(csv, pages, ct);
            return Empty(VerificationOutcome.NotChecked, "Not checked: df_naar_csv no complete generated closing-label pairs",
                IncompleteReason, notes);
        }

        foreach (var roll in rolls.Where(roll => roll.Numbers.Count == 0))
            notes.Add($"Lane {roll.Lane}, roll {roll.Number}: no ordered label numbers in the CSV; only closing labels were checked.");

        var selected = Select(rolls, Math.Max(0, options.RollBoundaryRows));
        if (options.RollBoundaryRows <= 0 && rolls.Any(roll => roll.Numbers.Count > 0))
            notes.Add("Numbered-label sampling is disabled; only closing labels were checked.");
        var readings = new Dictionary<int, PageReading>();
        foreach (var (row, checks) in selected)
        {
            ct.ThrowIfCancellationRequested();
            var closings = checks.Where(c => c.Number is null).ToArray();
            if (closings.Length == 0)
            {
                readings.Add(row, pages.Read(row, formats: Array.Empty<string>()));
                continue;
            }

            var reading = pages.Read(row, formats: ClosingFormats);
            var retry = new List<(float Left, float Right)>();
            foreach (var check in closings)
            {
                var band = Band(check.Roll.Lane, csv.LaneCount, reading.PageWidth);
                var info = ClosingTemplate(PrintedText(reading, band), csv, row, check.Roll.Lane);
                if (info.Format is not null && band.Right > band.Left && !BarcodeValues(reading, band, info.Format).Any())
                    retry.Add(band);
            }
            if (retry.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                reading = pages.Read(row, retry, ClosingFormats);
            }
            readings.Add(row, reading);
        }

        var positions = NumberPositions(selected, readings, csv.LaneCount);
        var lanes = rolls.Select(roll => roll.Lane).Distinct().Order().ToDictionary(lane => lane, lane => new LaneTally(lane));
        var findings = new List<RowProblem>();
        foreach (var (row, checks) in selected)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var check in checks)
            {
                var lane = check.Roll.Lane;
                var reading = readings[row];
                var band = Band(lane, csv.LaneCount, reading.PageWidth);
                if (check.Number is null)
                    CheckClosing(csv, check.Roll, row, reading, band, orderNumber, lanes[lane], findings);
                else
                    CheckNumber(csv, row, check, reading, band, positions.GetValueOrDefault(lane), lanes[lane], findings);
            }
        }

        var hasMismatch = lanes.Values.Any(lane => lane.TextWrong + lane.BarcodeWrong > 0);
        var incomplete = notes.Count > 0 || lanes.Values.Any(lane => lane.TextMissing + lane.BarcodeMissing > 0);
        var outcome = hasMismatch ? VerificationOutcome.Blocked
            : incomplete ? VerificationOutcome.NotChecked : VerificationOutcome.Passed;
        var headline = outcome switch
        {
            VerificationOutcome.Blocked => $"df_naar_csv: {lanes.Values.Sum(lane => lane.TextWrong + lane.BarcodeWrong)} proven label differences",
            VerificationOutcome.NotChecked => "Not checked: df_naar_csv coverage incomplete; see lane findings and notes",
            _ => $"Passed: df_naar_csv, {rolls.Count} rolls and {selected.Count} source PDF rows checked"
        };
        return new VerificationReport(outcome, headline, VerificationMode.Rolls, csv.RowCount, pages.PageCount, selected.Count,
            lanes.Values.Select(lane => lane.Finding()).ToArray(),
            findings.OrderBy(problem => problem.Actual is null).Take(VerificationReport.MaxExamples).ToArray())
        {
            Selection = RowSelectionKind.RollBoundaries,
            NotCheckedReason = outcome == VerificationOutcome.NotChecked ? IncompleteReason : null,
            Notes = notes.Distinct().Take(VerificationReport.MaxExamples).ToArray()
        };

        VerificationReport Empty(VerificationOutcome outcome, string headline, string? reason = null, List<string>? details = null) =>
            new(outcome, headline, VerificationMode.Rolls, csv.RowCount, pages.PageCount, 0, Array.Empty<LaneFinding>(), Array.Empty<RowProblem>())
            {
                NotCheckedReason = reason,
                Notes = details?.Take(VerificationReport.MaxExamples).ToArray() ?? Array.Empty<string>()
            };
    }

    private static VerificationReport VerifyLegacy(DfNaarCsvData csv, IPageInspector pages, CancellationToken ct)
    {
        var observations = new List<LegacyObservation>();
        var rowsChecked = 0;
        for (var row = 1; row <= csv.RowCount; row++)
        {
            ct.ThrowIfCancellationRequested();
            var targets = new List<(int Lane, LegacyMarker Marker)>();
            for (var lane = 1; lane <= csv.LaneCount; lane++)
            {
                if (!FileName(csv.Cell(row, lane, "pdf")).Equals("leeg.pdf", StringComparison.OrdinalIgnoreCase)) continue;
                var match = CsvClosingDescription.Match(csv.Cell(row, lane, "omschrijving"));
                if (TryMarker(match, out var marker)) targets.Add((lane, marker));
            }
            if (targets.Count == 0) continue;

            var reading = pages.Read(row, formats: Array.Empty<string>());
            rowsChecked++;
            var onPage = PrintedMarkers(string.Join(" ", reading.Text.Select(word => word.Text))).ToHashSet();
            var known = targets.GroupBy(target => target.Marker.Roll).ToDictionary(group => group.Key, group => group.Count());
            foreach (var target in targets)
            {
                var band = Band(target.Lane, csv.LaneCount, reading.PageWidth);
                var actual = PrintedMarkers(PrintedText(reading, band)).Distinct().Take(2).ToList();
                observations.Add(new LegacyObservation(row, target.Lane, target.Marker,
                    actual.Count == 1 ? actual[0] : null, known[target.Marker.Roll] == 1,
                    known[target.Marker.Roll] == 1 && onPage.Contains(target.Marker)));
            }
        }

        var findings = new List<RowProblem>();
        var lanes = new List<LaneFinding>();
        var matched = 0;
        var pageOnly = 0;
        var wrong = 0;
        foreach (var entries in observations.GroupBy(entry => entry.Lane).OrderBy(group => group.Key))
        {
            var tally = new LaneTally(entries.Key);
            // Copies on repeated calibration rows are not independent layout evidence.
            var trustedRolls = entries.Where(entry => entry.Actual == entry.Expected && entry.UniqueExpectedRoll)
                .Select(entry => entry.Expected.Roll).ToHashSet();
            foreach (var observation in entries)
            {
                if (observation.Actual == observation.Expected)
                {
                    tally.TextOk++;
                    continue;
                }
                if (!observation.PageMatch && observation.UniqueExpectedRoll
                    && observation.Actual is { } actual && actual.Roll == observation.Expected.Roll
                    && trustedRolls.Count(roll => roll != observation.Expected.Roll) >= 2)
                {
                    tally.TextWrong++;
                    findings.Add(new RowProblem(observation.Row, tally.Lane, observation.Expected.ToString(),
                        actual.ToString(), "text-wrong"));
                    continue;
                }
                if (observation.PageMatch) pageOnly++;
                tally.TextMissing++;
                findings.Add(new RowProblem(observation.Row, tally.Lane, observation.Expected.ToString(),
                    null, "text-not-read"));
            }
            matched += tally.TextOk;
            wrong += tally.TextWrong;
            lanes.Add(tally.Finding());
        }

        var headline = wrong > 0 ? $"df_naar_csv legacy: {wrong} proven closing-marker differences"
            : $"Not checked: df_naar_csv legacy; {matched}/{observations.Count} closing markers matched in their lane";
        var details = new List<string>
        {
            "Legacy coverage is limited to the explicit Rol/count markers on leeg.pdf rows. Ordered labels, barcode payloads and physical roll boundaries were not verified.",
            "Marker figures count CSV positions, including repeated calibration copies; they do not count unique rolls."
        };
        if (pageOnly > 0)
            details.Add($"{pageOnly} expected markers were found at page level only; lane placement remains unverified.");
        return new VerificationReport(wrong > 0 ? VerificationOutcome.Blocked : VerificationOutcome.NotChecked,
            headline, VerificationMode.Rolls, csv.RowCount, pages.PageCount, rowsChecked, lanes,
            findings.OrderBy(problem => problem.Actual is null).Take(VerificationReport.MaxExamples).ToArray())
        {
            NotCheckedReason = wrong > 0 ? null : LegacyReason,
            Notes = details
        };
    }

    private static bool TryMarker(Match match, out LegacyMarker marker)
    {
        marker = default;
        if (!match.Success || !int.TryParse(match.Groups["roll"].Value, out var roll) || roll < 1
            || !int.TryParse(match.Groups["value"].Value, out var count) || count < 1) return false;
        marker = new LegacyMarker(roll, count);
        return true;
    }

    private static IEnumerable<LegacyMarker> PrintedMarkers(string text)
    {
        foreach (Match match in LegacyPrintedMarker.Matches(text))
            if (TryMarker(match, out var marker))
                yield return marker;
    }

    private static List<Roll> BuildRolls(DfNaarCsvData csv, List<string> notes, CancellationToken ct)
    {
        var rolls = new List<Roll>();
        var withoutMarkers = new List<int>();
        var foundAnyMarkers = false;
        var (first, last) = ProductionRows(csv, ct);
        for (var lane = 1; lane <= csv.LaneCount; lane++)
        {
            var markers = new List<(int Row, int Roll)>();
            var labelRows = new List<int>();
            for (var row = first; row <= last; row++)
            {
                ct.ThrowIfCancellationRequested();
                var file = FileName(csv.Cell(row, lane, "pdf"));
                var marker = ClosingFile.Match(file);
                if (marker.Success && int.TryParse(marker.Groups["value"].Value, out var number) && number > 0)
                    markers.Add((row, number));
                else if (IsArtwork(file, csv.Cell(row, lane, "omschrijving")) || csv.Cell(row, lane, "etiketnummer").Length > 0)
                    labelRows.Add(row);
            }
            if (markers.Count == 0)
            {
                if (labelRows.Count > 0) withoutMarkers.Add(lane);
                continue;
            }
            foundAnyMarkers = true;
            var laneRolls = new List<Roll>();
            for (var i = 0; i < markers.Count;)
            {
                var (open, number) = markers[i++];
                if (i == markers.Count || markers[i].Roll != number)
                {
                    notes.Add($"Lane {lane}, row {open}: roll {number} has no matching closing label.");
                    continue;
                }
                var close = markers[i++].Row;
                if (BuildRoll(csv, lane, number, open, close) is { } roll)
                    laneRolls.Add(roll);
                else
                    notes.Add($"Lane {lane}, roll {number}: the CSV does not describe a supported ordered roll.");
            }
            if (FirstOutside(labelRows, laneRolls) is { } outside)
                notes.Add($"Lane {lane}, row {outside}: artwork or a label number outside all supported roll pairs.");
            rolls.AddRange(laneRolls);
        }
        if (foundAnyMarkers)
            foreach (var lane in withoutMarkers)
                notes.Add($"Lane {lane}: artwork without generated closing-label pairs.");
        return rolls;
    }

    private static int? FirstOutside(IEnumerable<int> rows, IReadOnlyList<Roll> rolls)
    {
        var index = 0;
        foreach (var row in rows)
        {
            while (index < rolls.Count && row >= rolls[index].Close) index++;
            if (index == rolls.Count || row <= rolls[index].Open) return row;
        }
        return null;
    }

    // The pinned producer's inloop_uitloop_stans puts the same 3 live + 7 stans sheets on both sides.
    // With no explicit pitch in the CSV, only remove a unique calibration block proved by both sides,
    // the copied closing rows, the original stans source cells and the absence of all label numbers there.
    private static (int First, int Last) ProductionRows(DfNaarCsvData csv, CancellationToken ct)
    {
        var lanes = Enumerable.Range(1, csv.LaneCount).ToArray();
        if (!lanes.Any(lane => ClosingFile.IsMatch(FileName(csv.Cell(1, lane, "pdf")))))
            return (1, csv.RowCount);

        (int First, int Last)? recognized = null;
        for (var y = 1; 2 * (10L * y + 1) + 2 < csv.RowCount; y++)
        {
            ct.ThrowIfCancellationRequested();
            var padding = 10 * y + 1;
            var first = padding + 1;
            var last = csv.RowCount - padding;
            if (!SameUnnumberedCopy(csv, lanes, 1, first)
                || !SameUnnumberedCopy(csv, lanes, csv.RowCount, last - 1)
                || !MatchesStansCopy(csv, lanes, padding, last + 7 * y, first + 7 * y - 1, first, last))
                continue;

            var mirrored = Enumerable.Range(0, 3 * y).All(offset =>
                SameUnnumberedCopy(csv, lanes, 2 + offset, csv.RowCount - 3 * y + offset)
                && WithoutNumbers(csv, lanes, csv.RowCount - 3 * y + offset));
            if (!mirrored) continue;

            var stans = Enumerable.Range(0, 7 * y).All(offset =>
                MatchesStansCopy(csv, lanes, 2 + 3 * y + offset, last + 1 + offset, first + offset, first, last));
            if (!stans) continue;
            if (recognized is not null) return (1, csv.RowCount);
            recognized = (first, last);
        }
        return recognized ?? (1, csv.RowCount);
    }

    private static bool SameUnnumberedCopy(DfNaarCsvData csv, int[] lanes, int copy, int source) =>
        WithoutNumbers(csv, lanes, copy) && lanes.All(lane =>
            DfNaarCsvData.RequiredColumns.All(name => csv.Cell(copy, lane, name) == csv.Cell(source, lane, name)));

    private static bool WithoutNumbers(DfNaarCsvData csv, int[] lanes, int row) =>
        lanes.All(lane => csv.Cell(row, lane, "etiketnummer").Length == 0);

    private static bool MatchesStansCopy(
        DfNaarCsvData csv, int[] lanes, int before, int after, int unwrapped, int first, int last)
    {
        var source = first + (unwrapped - first) % (last - first + 1);
        return SameUnnumberedCopy(csv, lanes, before, after) && WithoutNumbers(csv, lanes, after)
            && lanes.All(lane => FileName(csv.Cell(before, lane, "pdf")).Equals("stans.pdf", StringComparison.OrdinalIgnoreCase)
                && DfNaarCsvData.RequiredColumns.Skip(1).All(name => csv.Cell(before, lane, name) == csv.Cell(source, lane, name)));
    }

    private static Roll? BuildRoll(DfNaarCsvData csv, int lane, int number, int open, int close)
    {
        var numbers = new List<(int Row, string Number)>();
        var artworkCount = 0;
        var afterNumbers = false;
        var wrapper = false;
        for (var row = open + 1; row < close; row++)
        {
            var file = FileName(csv.Cell(row, lane, "pdf"));
            var description = csv.Cell(row, lane, "omschrijving");
            var artwork = IsArtwork(file, description);
            if (artwork && wrapper) return null;
            if (!artwork)
            {
                if (!file.Equals("stans.pdf", StringComparison.OrdinalIgnoreCase)
                    || description.Equals("AFVALSTROOK", StringComparison.OrdinalIgnoreCase)) return null;
                wrapper = true;
            }
            if (artwork) artworkCount++;
            var label = csv.Cell(row, lane, "etiketnummer");
            if (label.Length == 0)
            {
                if (numbers.Count > 0) afterNumbers = true;
                continue;
            }
            if (!artwork || afterNumbers || !Digits(label) || !BigInteger.TryParse(label, out var value)) return null;
            if (numbers.Count > 0 && (!BigInteger.TryParse(numbers[^1].Number, out var last) || value != last + 1))
                return null;
            numbers.Add((row, label));
        }
        if (artworkCount == 0 || csv.Cell(open, lane, "etiketnummer").Length > 0
            || csv.Cell(close, lane, "etiketnummer").Length > 0) return null;
        if (numbers.Count > 0 && numbers[0].Row != open + 1) return null;
        var firstCount = DescribedCount(csv.Cell(open, lane, "omschrijving"), number);
        var lastCount = DescribedCount(csv.Cell(close, lane, "omschrijving"), number);
        if (firstCount.HasValue && lastCount.HasValue && firstCount != lastCount) return null;
        var count = firstCount ?? lastCount;
        if (count.HasValue && (count.Value > artworkCount || numbers.Count > 0 && count.Value != numbers.Count)) return null;
        return new Roll(lane, number, open, close, numbers.Count > 0 ? numbers.Count : count, numbers);
    }

    private static int? DescribedCount(string description, int roll)
    {
        var match = CsvClosingDescription.Match(description);
        return match.Success && int.TryParse(match.Groups["roll"].Value, out var id) && id == roll
            && int.TryParse(match.Groups["value"].Value, out var amount) && amount > 0 ? amount : null;
    }

    private static bool IsArtwork(string file, string description) =>
        file.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
        && !file.Equals("stans.pdf", StringComparison.OrdinalIgnoreCase)
        && !file.Equals("leeg.pdf", StringComparison.OrdinalIgnoreCase)
        && !file.StartsWith("afvalstrook_", StringComparison.OrdinalIgnoreCase)
        && !description.Equals("AFVALSTROOK", StringComparison.OrdinalIgnoreCase);

    private static string FileName(string path) => path[(Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\')) + 1)..];

    private static SortedDictionary<int, List<Check>> Select(IEnumerable<Roll> rolls, int count)
    {
        var selected = new SortedDictionary<int, List<Check>>();
        void Add(int row, Check check)
        {
            if (!selected.TryGetValue(row, out var checks)) selected.Add(row, checks = new());
            checks.Add(check);
        }
        foreach (var roll in rolls)
        {
            Add(roll.Open, new Check(roll));
            Add(roll.Close, new Check(roll));
            foreach (var (row, number) in roll.Numbers.Take(count).Concat(roll.Numbers.TakeLast(count)).Distinct())
                Add(row, new Check(roll, number));
        }
        return selected;
    }

    private static (float Left, float Right) Band(int lane, int lanes, float width) =>
        ((lane - 1) * width / lanes, lane * width / lanes);

    private static bool InBand(float x, (float Left, float Right) band) => x >= band.Left && x < band.Right;

    private static string PrintedText(PageReading reading, (float Left, float Right) band) =>
        string.Join(" ", reading.Text.Where(word => InBand(word.CentreX, band)).Select(word => word.Text));

    private static IEnumerable<NumberSeen> Numbers(PageReading reading, (float Left, float Right) band) =>
        reading.Text.Where(word => InBand(word.CentreX, band))
            .SelectMany(word => Number.Matches(word.Text).Select(match => new NumberSeen(match.Value, word.CentreX)));

    private static Dictionary<int, float?> NumberPositions(
        SortedDictionary<int, List<Check>> selected, Dictionary<int, PageReading> readings, int lanes)
    {
        var seen = new Dictionary<int, List<NumberSeen>>();
        foreach (var (row, checks) in selected)
        foreach (var check in checks.Where(check => check.Number is not null))
        {
            var reading = readings[row];
            var lane = check.Roll.Lane;
            var candidates = Numbers(reading, Band(lane, lanes, reading.PageWidth)).ToList();
            var expected = candidates.Where(n => n.Value == check.Number).ToList();
            if (expected.Count != 1) continue;
            if (candidates.Any(candidate => candidate.Value != check.Number && candidate.Value.Length == check.Number!.Length
                && MathF.Abs(candidate.X - expected[0].X) <= NumberPositionTolerance)) continue;
            if (!seen.TryGetValue(lane, out var evidence)) seen.Add(lane, evidence = new());
            evidence.Add(expected[0]);
        }
        return seen.ToDictionary(pair => pair.Key, pair =>
            pair.Value.Select(value => value.Value).Distinct(StringComparer.Ordinal).Take(2).Count() >= 2
            && pair.Value.Max(value => value.X) - pair.Value.Min(value => value.X) <= NumberPositionTolerance
                ? (float?)pair.Value.Average(value => value.X) : null);
    }

    private static void CheckNumber(
        DfNaarCsvData csv, int row, Check check, PageReading reading, (float Left, float Right) band,
        float? position, LaneTally tally, List<RowProblem> findings)
    {
        var expected = check.Number!;
        var candidates = Numbers(reading, band).ToList();
        var sameLength = candidates.Where(number => number.Value.Length == expected.Length).ToList();
        if (position is { } x)
        {
            var field = sameLength.Where(number => MathF.Abs(number.X - x) <= NumberPositionTolerance)
                .Select(number => number.Value).Distinct(StringComparer.Ordinal).Take(2).ToList();
            CheckText(row, tally, "label number", expected, field.Count == 1 ? field[0] : null, findings);
            return;
        }
        var plausible = sameLength.Select(number => number.Value).Distinct(StringComparer.Ordinal).Take(2).ToList();
        if (plausible.Count == 1 && plausible[0] == expected)
        {
            CheckText(row, tally, "label number", expected, expected, findings);
            return;
        }

        var others = Enumerable.Range(1, csv.LaneCount)
            .Where(other => other != tally.Lane && csv.HasNumbers(other))
            .Select(other => csv.Cell(row, other, "etiketnummer"))
            .Where(value => value.Length > 0 && value != expected)
            .ToHashSet(StringComparer.Ordinal);
        var onlyCandidate = plausible.Count == 0
            ? candidates.Select(number => number.Value).Distinct(StringComparer.Ordinal).Take(2).ToList()
            : plausible;
        CheckText(row, tally, "label number", expected,
            onlyCandidate.Count == 1 && others.Contains(onlyCandidate[0]) ? onlyCandidate[0] : null, findings);
    }

    private static ClosingInfo ClosingTemplate(string text, DfNaarCsvData csv, int row, int lane)
    {
        var standard = UniqueField(StandardCount, text);
        var engelvaart = UniqueField(EngelvaartCount, text);
        if (standard is not null && engelvaart is null) return new ClosingInfo("QR_CODE", standard);
        if (engelvaart is null || standard is not null) return new ClosingInfo(null, null);
        var value = csv.Cell(row, lane, "sluitbarcode");
        // All-zero values are also used as fill characters and do not identify a trustworthy expected EAN.
        return new ClosingInfo(ValidEan(value) && value.Any(ch => ch != '0') ? (value.Length == 8 ? "EAN_8" : "EAN_13") : null, engelvaart);
    }

    private static void CheckClosing(
        DfNaarCsvData csv, Roll roll, int row, PageReading reading, (float Left, float Right) band, string? orderNumber,
        LaneTally tally, List<RowProblem> findings)
    {
        var text = PrintedText(reading, band);
        var info = ClosingTemplate(text, csv, row, roll.Lane);
        CheckText(row, tally, "closing roll", Invariant(roll.Number), AsCount(UniqueField(RollNumber, text)), findings);
        CheckText(row, tally, "closing net count", roll.Count is { } count ? Invariant(count) : null, AsCount(info.Count), findings);
        if (roll.Numbers.Count > 0)
        {
            CheckText(row, tally, "closing first label number", roll.Numbers[0].Number, UniqueField(FirstNumber, text), findings);
            CheckText(row, tally, "closing last label number", roll.Numbers[^1].Number, UniqueField(LastNumber, text), findings);
        }

        var format = info.Format;
        var expected = format == "QR_CODE" ? orderNumber?.Trim() : format is not null ? csv.Cell(row, roll.Lane, "sluitbarcode") : null;
        var candidates = format is null ? [] : BarcodeValues(reading, band, format).ToList();
        if (string.IsNullOrEmpty(expected) || candidates.Count != 1)
        {
            tally.BarcodeMissing++;
            findings.Add(new RowProblem(row, tally.Lane, $"closing barcode ({format ?? "unconfirmed template or EAN"})", null, "not-read"));
            return;
        }
        tally.Formats.Add(format!);
        var actual = candidates[0];
        var equal = format == "QR_CODE"
            ? string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
                || string.Equals(OrderVersion.Replace(actual, string.Empty), expected, StringComparison.OrdinalIgnoreCase)
            : string.Equals(actual, expected, StringComparison.Ordinal);
        if (equal)
            tally.BarcodeOk++;
        else
        {
            tally.BarcodeWrong++;
            findings.Add(new RowProblem(row, tally.Lane, expected, actual, "wrong"));
        }
    }

    private static IEnumerable<string> BarcodeValues(PageReading reading, (float Left, float Right) band, string format) =>
        reading.Barcodes.Where(barcode => barcode.Format == format && InBand(barcode.CentreX, band))
            .Select(barcode => barcode.Value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.Ordinal);

    private static void CheckText(
        int row, LaneTally tally, string field, string? expected, string? actual, List<RowProblem> findings)
    {
        if (expected is null || actual is null)
        {
            tally.TextMissing++;
            findings.Add(new RowProblem(row, tally.Lane, expected is null ? field : $"{field}: {expected}", null, "text-not-read"));
        }
        else if (expected == actual)
            tally.TextOk++;
        else
        {
            tally.TextWrong++;
            findings.Add(new RowProblem(row, tally.Lane, $"{field}: {expected}", actual, "text-wrong"));
        }
    }

    private static string? UniqueField(Regex marker, string text)
    {
        var values = marker.Matches(text).Select(match => match.Groups["value"].Value)
            .Distinct(StringComparer.Ordinal).Take(2).ToList();
        return values.Count == 1 ? values[0] : null;
    }

    private static bool Digits(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);
    private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static string? AsCount(string? value) => int.TryParse(value, out var number) ? Invariant(number) : null;

    private static bool ValidEan(string value)
    {
        if (value.Length is not (8 or 13) || !Digits(value)) return false;
        var sum = 0;
        for (var index = value.Length - 1; index >= 0; index--)
            sum += (value[index] - '0') * ((value.Length - 1 - index) % 2 == 0 ? 1 : 3);
        return sum % 10 == 0;
    }
}
