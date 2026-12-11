using System.Runtime.ExceptionServices;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>
/// Compares the barcodes and printed numbers of a VDP PDF with its CSV (row r = page r, lane k = Kolom_k)
/// and decides the outcome per the spec's Outcome rules. "Not read" is never treated as "wrong".
/// </summary>
public static class CsvVerifier
{
    private const string NotBelong = "CSV does not belong to this PDF";

    /// <summary>
    /// Reads the selected rows with up to <paramref name="maxDegreeOfParallelism"/> workers, each with its own
    /// inspector from <paramref name="openInspector"/> (inspectors are not thread-safe; every one opened is
    /// disposed here). The report does not depend on the degree. onRowChecked is called serially with a
    /// rising done count.
    /// </summary>
    public static VerificationReport Verify(VerificationCsv csv, Func<IPageInspector> openInspector,
        VerificationMode mode, VerificationOptions options, Action<int, int>? onRowChecked = null,
        int maxDegreeOfParallelism = 1, IReadOnlyCollection<FixedBarcodeApproval>? approvals = null)
    {
        using var main = openInspector();
        return Run(csv, main, openInspector, mode, options, onRowChecked, Math.Max(1, maxDegreeOfParallelism),
            approvals ?? Array.Empty<FixedBarcodeApproval>());
    }

    /// <summary>Single-inspector, sequential verification. The caller keeps ownership of <paramref name="pages"/>.</summary>
    public static VerificationReport Verify(VerificationCsv csv, IPageInspector pages, VerificationMode mode,
        VerificationOptions options, Action<int, int>? onRowChecked = null,
        IReadOnlyCollection<FixedBarcodeApproval>? approvals = null) =>
        Run(csv, pages, null, mode, options, onRowChecked, 1, approvals ?? Array.Empty<FixedBarcodeApproval>());

    private static VerificationReport Run(VerificationCsv csv, IPageInspector main, Func<IPageInspector>? open,
        VerificationMode mode, VerificationOptions options, Action<int, int>? onRowChecked, int degree,
        IReadOnlyCollection<FixedBarcodeApproval> approvals)
    {
        var covering = options.CoveringBackgrounds;
        var pdfPages = main.PageCount;
        var selection = RowSelector.Select(csv, mode, options);
        var rollTexts = RollTextResult.None;

        VerificationReport Report(VerificationOutcome outcome, string headline, int rowsChecked,
            IReadOnlyList<LaneFinding>? lanes, IReadOnlyList<RowProblem>? examples) =>
            new VerificationReport(outcome, headline, mode, csv.RowCount, pdfPages, rowsChecked,
                lanes ?? Array.Empty<LaneFinding>(), examples ?? Array.Empty<RowProblem>())
            {
                Selection = selection.Kind,
                FallbackRows = selection.Kind == RowSelectionKind.FirstAndLast && mode != VerificationMode.Off
                    ? Math.Max(0, options.FallbackRows)
                    : null,
                RollProblems = rollTexts.Problems,
                RollWarnings = rollTexts.Warnings
            };

        if (mode == VerificationMode.Off)
            return Report(VerificationOutcome.NotChecked, "Not checked: verification is off", 0, null, null);

        if (csv.RowCount != pdfPages)
            return Report(VerificationOutcome.Blocked, $"{NotBelong}: {csv.RowCount} rows, {pdfPages} pages", 0, null, null);

        // Roll texts are pure CSV logic: checked whenever the rows were selected by roll structure.
        if (selection.Kind == RowSelectionKind.RollBoundaries)
            rollTexts = RollTextCheck.Check(csv, RollStructure.Analyse(csv, covering));

        var rows = selection.Rows;
        if (rows.Count == 0)
            return Report(VerificationOutcome.NotChecked,
                "No visible barcodes to check: every checked row is covered", 0, null, null);

        var job = new Job(csv, covering, rows);
        var done = 0;
        var gate = new object();
        void RowDone()
        {
            lock (gate) onRowChecked?.Invoke(++done, rows.Count);
        }

        // The first row confirms the CSV belongs to this PDF before anything else is read.
        var first = main.Discover(rows[0]);
        if (!job.AnyValueOnPage(rows[0], first))
        {
            first = main.Read(rows[0], new[] { (0f, first.PageWidth) });
            if (!job.AnyValueOnPage(rows[0], first))
            {
                RowDone();
                return Report(VerificationOutcome.Blocked,
                    $"{NotBelong}: no value of row {rows[0]} found on page {rows[0]}", 1, null, null);
            }
        }
        job.Store(0, first);
        RowDone();

        // Determine the barcode first: up to DiscoveryRowsPerLane rows per lane are read with one reader per type
        // (a lenient reader cannot claim another type's barcode there). Only the types that recur on them are
        // decoded on the other rows; none means the job carries no barcodes and those rows are read as text.
        var discovery = job.DiscoveryRows(DiscoveryRowsPerLane);
        var toDiscover = discovery.Where(i => i != 0).ToList(); // the first row was read this way already
        ForEach(toDiscover.Count, main, open, degree, (pages, n) =>
        {
            var i = toDiscover[n];
            job.Store(i, pages.Discover(rows[i]));
            RowDone();
        });
        var readTypes = job.RecurringTypes(discovery);
        if (readTypes.Count == 0)
        {
            // Nothing recurs at the first-pass resolution: small codes may only decode at the retry resolution.
            // Look again on the discovery rows, one band per lane, before taking the job for text only.
            ForEach(discovery.Count, main, open, degree, (pages, n) =>
            {
                var i = discovery[n];
                var width = job.Readings[i].PageWidth;
                var bands = Enumerable.Range(0, csv.LaneCount)
                    .Select(k => (Left: k * width / csv.LaneCount, Right: (k + 1) * width / csv.LaneCount)).ToList();
                job.Store(i, pages.Read(rows[i], bands));
            });
            readTypes = job.RecurringTypes(discovery);
        }

        // Pass 1: the remaining selected rows, with only the types found.
        var rest = Enumerable.Range(1, rows.Count - 1).Except(discovery).ToList();
        ForEach(rest.Count, main, open, degree, (pages, n) =>
        {
            var i = rest[n];
            job.Store(i, pages.Read(rows[i], null, readTypes));
            RowDone();
        });

        job.FindStaticBarcodes();
        job.FindJobFormats();
        job.FindLaneCentres();
        job.FindLaneTypes();
        job.FindSystematicOtherSymbology();

        // Pass 2: re-read rows where an expected lane has no barcode, with only those lanes as retry bands and
        // only the job's symbologies (another symbology's reader can claim a real barcode, see IsMisread).
        var retries = Enumerable.Range(0, rows.Count)
            .Select(i => (Index: i, Missing: job.MissingLanes(i)))
            .Where(r => r.Missing.Count > 0)
            .Select(r => (r.Index, Bands: r.Missing.Select(k => job.Band(k, job.Readings[r.Index].PageWidth)).ToList()))
            .ToList();
        ForEach(retries.Count, main, open, degree, (pages, n) =>
        {
            var (i, bands) = retries[n];
            job.Store(i, pages.Read(rows[i], bands, job.Formats));
        });

        return job.Classify(Report, rollTexts, approvals);
    }

    /// <summary>
    /// Runs body(inspector, n) for n in 0..count-1. Worker 0 uses <paramref name="main"/>; every other worker
    /// opens (and disposes) its own inspector. Without an opener everything runs on main, in order.
    /// </summary>
    private static void ForEach(int count, IPageInspector main, Func<IPageInspector>? open, int degree,
        Action<IPageInspector, int> body)
    {
        var workers = open is null ? 1 : Math.Min(degree, count);
        if (workers <= 1)
        {
            for (var n = 0; n < count; n++) body(main, n);
            return;
        }

        var next = -1;
        void Work(IPageInspector pages)
        {
            int n;
            while ((n = Interlocked.Increment(ref next)) < count) body(pages, n);
        }

        var tasks = Enumerable.Range(0, workers).Select(w => Task.Run(() =>
        {
            if (w == 0) { Work(main); return; }
            using var own = open!();
            Work(own);
        })).ToArray();
        try
        {
            Task.WaitAll(tasks);
        }
        catch (AggregateException e)
        {
            ExceptionDispatchInfo.Capture(e.Flatten().InnerExceptions[0]).Throw();
            throw;
        }
    }

    private static string Clean(string value) => value.Trim();

    /// <summary>Rows per lane read with every reader to determine the lane's barcode type.</summary>
    public const int DiscoveryRowsPerLane = 10;

    /// <summary>Decoded rows a type needs in a lane before it counts as that lane's barcode (or every row when fewer).</summary>
    public const int RowsToDetermineType = 3;

    // A decoded payload equals the CSV value as written, or with GS1 AI brackets and FNC1 separators removed.
    internal static bool SameValue(string decoded, string expected)
    {
        var d = Clean(decoded);
        if (d == expected) return true;
        if (expected.Length == 0 || expected[0] != '(') return false;
        var gs1 = Gs1Ai.IsMatch(expected) ? expected.Replace("(", "").Replace(")", "") : null;
        return gs1 is not null && d.Replace("\u001d", "").Replace("]C1", "") == gs1;
    }

    private static readonly System.Text.RegularExpressions.Regex Gs1Ai =
        new(@"^(\(\d{2,4}\)[^()]+)+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // "P065 - 18.03.27" -> ["P065", "18.03.27"]: the parts a value may be printed in (separate words). Parts shorter
    // than three characters are not used (they match too much).
    private static IReadOnlyList<string> Parts(string value)
    {
        var parts = value.Split(new[] { " - ", "|", " ", "\t" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 1 && parts.All(x => x.Length >= 3) ? parts : Array.Empty<string>();
    }

    // Character classes of a value (digit 9, letter A, others kept): a wrong digit keeps the shape.
    private static string Shape(string value) =>
        new(value.Select(c => char.IsDigit(c) ? '9' : char.IsLetter(c) ? 'A' : c).ToArray());

    // The value printed whole or in all its parts among the words.
    private static bool Printed(IReadOnlyCollection<string> words, string value)
    {
        if (value.Length == 0) return false;
        if (words.Any(w => w.Contains(value, StringComparison.Ordinal))) return true;
        var parts = Parts(value);
        return parts.Count > 1 && parts.All(pt => words.Any(w => w.Contains(pt, StringComparison.Ordinal)));
    }

    private static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    private sealed class Job
    {
        private readonly VerificationCsv _csv;
        private readonly IReadOnlyCollection<string> _covering;
        private readonly IReadOnlyList<int> _rows;
        private readonly int _lanes;
        private HashSet<string> _static = new(StringComparer.Ordinal);
        private Dictionary<string, Occurrences> _staticSeen = new(StringComparer.Ordinal);
        private HashSet<string> _formats = new(StringComparer.Ordinal);
        private HashSet<int> _realOtherLanes = new();
        private double[] _centres = Array.Empty<double>();
        private HashSet<string>[] _laneTypes = Array.Empty<HashSet<string>>();
        private bool[] _laneHasBarcodes = Array.Empty<bool>();
        private bool _grid;

        /// <summary>Note added to a grid job's report: what was and was not checked.</summary>
        public const string GridNote = "labels in a grid (lanes share a column): values are checked per page, lane positions are not";

        /// <summary>
        /// Labels in a grid (a sticker sheet: lanes share a column, Kerstman A23129). Positions cannot tell such lanes
        /// apart without knowing the sheet layout, so values are checked per page (every lane's value must be on its
        /// page, any other value is wrong) and lane positions are not.
        /// </summary>
        public bool IsGrid => _grid;

        // Lanes whose value-matched barcodes sit in the same column (within this many points) form a grid.
        private const double GridColumnTolerance = 12;

        public Job(VerificationCsv csv, IReadOnlyCollection<string> covering, IReadOnlyList<int> rows)
        {
            _csv = csv;
            _covering = covering;
            _rows = rows;
            _lanes = csv.LaneCount;
            Readings = new PageReading[rows.Count];
        }

        /// <summary>Readings of the selected rows, same index as the row list.</summary>
        public PageReading[] Readings { get; }

        private string Expected(int row, int lane) => Clean(_csv.Value(row, lane));
        private string ExpectedBarcode(int row, int lane) => Clean(_csv.BarcodeValue(row, lane));

        private IEnumerable<int> UncoveredLanes(int row) =>
            Enumerable.Range(1, _lanes).Where(k => !_csv.IsCovered(row, k, _covering));

        // First column of this row (lane order; the background file excluded) whose value equals the given value:
        // names the column a wrong barcode or number was wired to.
        private string? ColumnOf(int row, string value)
        {
            for (var j = 1; j <= _lanes; j++)
            {
                if (Expected(row, j) is { Length: > 0 } v && SameValue(value, v)) return _csv.ValueColumn(j);
                if (ExpectedBarcode(row, j) is { Length: > 0 } b && SameValue(value, b)) return _csv.BarcodeColumn(j);
            }
            foreach (var cell in _csv.Cells(row))
                if (!cell.Value.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && SameValue(value, Clean(cell.Value)))
                    return cell.Column;
            return null;
        }

        // The barcode payload or value of one of the row's lanes (what a job's barcode type is determined on).
        private bool IsLaneBarcodeValue(int row, string value) =>
            Enumerable.Range(1, _lanes).Any(k => SameValue(value, ExpectedBarcode(row, k)) || SameValue(value, Expected(row, k)));

        /// <summary>
        /// The first checked row confirms the CSV belongs to the PDF: a lane's barcode payload or value decoded,
        /// or a lane's value printed whole or in all its parts. A single shared fragment (a date, an artwork name)
        /// is not enough, because a value only counts with every part.
        /// </summary>
        public bool AnyValueOnPage(int row, PageReading reading)
        {
            var words = reading.Text.Select(t => t.Text).ToList();
            return UncoveredLanes(row).Any(k =>
                reading.Barcodes.Any(b => SameValue(b.Value, ExpectedBarcode(row, k)) || SameValue(b.Value, Expected(row, k)))
                || Printed(words, Expected(row, k)));
        }

        /// <summary>
        /// Stores a reading for the later passes, keeping all barcodes but only the words that contain one of
        /// this row's Kolom values (the only words the text check can use). Thread-safe per index.
        /// </summary>
        public void Store(int i, PageReading reading)
        {
            var row = _rows[i];
            var values = Enumerable.Range(1, _lanes).Select(k => Expected(row, k)).Where(v => v.Length > 0).ToList();
            var pieces = values.Concat(values.SelectMany(Parts)).Distinct(StringComparer.Ordinal).ToList();
            var shapes = pieces.Select(Shape).ToHashSet(StringComparer.Ordinal);
            // Words with a value or part, or with the shape of one (a wrong digit there is evidence, see Classify).
            var cells = _csv.Cells(row).Select(c => c.Value.Trim())
                .Where(v => v.Length > 0 && !v.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.Ordinal);
            var words = reading.Text.Where(w => pieces.Any(v => w.Text.Contains(v, StringComparison.Ordinal))
                                                || shapes.Contains(Shape(w.Text.Trim())) || cells.Contains(w.Text.Trim())).ToList();
            Readings[i] = reading with { Text = words };
        }

        /// <summary>
        /// A barcode value that appears on at least two and at least half of the checked rows and never equals a
        /// Kolom value of its row is a fixed barcode: left out of the per-lane check (neither wrong nor a misread)
        /// and reported on its own, blocking until confirmed (see FixedFindings). The two-row minimum means a
        /// single odd barcode is never taken for a fixed one, also on a job with only two checked rows (it stays
        /// in the lane check as wrong). Runs on the first-pass readings (full page, all symbologies).
        /// </summary>
        public void FindStaticBarcodes()
        {
            if (Readings.Length < 2) return; // no value can be on two rows
            var seen = new Dictionary<string, Occurrences>(StringComparer.Ordinal);
            var variable = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < Readings.Length; i++)
            {
                foreach (var group in Readings[i].Barcodes.GroupBy(b => Clean(b.Value), StringComparer.Ordinal))
                {
                    var v = group.Key;
                    if (!seen.TryGetValue(v, out var o)) seen[v] = o = new Occurrences();
                    o.Rows++;
                    foreach (var b in group)
                    {
                        o.Formats[b.Format] = o.Formats.GetValueOrDefault(b.Format) + 1;
                        o.Xs.Add(b.CentreX);
                    }
                    if (ColumnOf(_rows[i], v) is not null) variable.Add(v);
                }
            }
            _staticSeen = seen.Where(p => p.Value.Rows >= 2 && p.Value.Rows * 2 >= Readings.Length && !variable.Contains(p.Key))
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            _static = new HashSet<string>(_staticSeen.Keys, StringComparer.Ordinal);
        }

        /// <summary>
        /// One finding per fixed barcode, by value: its majority symbology, the lanes it was found in (needs the
        /// lane centres) and the checked rows it was on. Confirmed when an approval has the same symbology and
        /// value (ordinal); the earliest such approval is named.
        /// </summary>
        private List<FixedBarcodeFinding> FixedFindings(IReadOnlyCollection<FixedBarcodeApproval> approvals) =>
            _staticSeen.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
            {
                var (value, o) = (p.Key, p.Value);
                var symbology = o.Formats.OrderByDescending(f => f.Value).ThenBy(f => f.Key, StringComparer.Ordinal).First().Key;
                var lanes = o.Xs.Select(LaneAt).Distinct().OrderBy(k => k).ToList();
                var approval = approvals
                    .Where(a => string.Equals(a.Symbology, symbology, StringComparison.Ordinal)
                                && string.Equals(a.Value, value, StringComparison.Ordinal))
                    .OrderBy(a => a.ConfirmedAt).FirstOrDefault();
                if (approval is not null)
                {
                    var note = FixedBarcodeNote.Confirmed(symbology, value, approval.ConfirmedBy, approval.ConfirmedAt);
                    return new FixedBarcodeFinding(symbology, value, lanes, o.Rows, approval.ConfirmedBy, approval.ConfirmedAt, note);
                }
                var how = o.Rows >= Readings.Length ? "every label" : $"{o.Rows} of {Readings.Length} checked labels";
                return new FixedBarcodeFinding(symbology, value, lanes, o.Rows, null, null,
                    $"extra barcode found in {LaneList(lanes)}: {symbology} '{value}', same on {how} — is this fixed artwork?");
            }).ToList();

        // "lane 2", "lanes 1–3" (contiguous, en dash), "lanes 1, 3", "lanes 1–3, 5".
        private static string LaneList(IReadOnlyList<int> lanes)
        {
            if (lanes.Count == 1) return $"lane {lanes[0]}";
            var parts = new List<string>();
            for (var a = 0; a < lanes.Count;)
            {
                var b = a;
                while (b + 1 < lanes.Count && lanes[b + 1] == lanes[b] + 1) b++;
                parts.Add(b > a ? $"{lanes[a]}–{lanes[b]}" : $"{lanes[a]}");
                a = b + 1;
            }
            return "lanes " + string.Join(", ", parts);
        }

        public IReadOnlyList<string> StaticBarcodes => _static.OrderBy(v => v, StringComparer.Ordinal).ToList();

        /// <summary>
        /// The symbologies this job's barcodes use: the formats of decoded barcodes that equal a Kolom value of
        /// their row. Empty when none does (then nothing is excluded as a misread).
        /// </summary>
        public IReadOnlyCollection<string>? Formats => _formats.Count > 0 && _realOtherLanes.Count == 0
            ? _formats.OrderBy(f => f, StringComparer.Ordinal).ToList()
            : null; // a lane with a real barcode in another symbology must keep being decoded in it

        public void FindJobFormats()
        {
            var need = Math.Min(RowsToDetermineType, Readings.Length);
            _formats = new HashSet<string>(
                Enumerable.Range(0, Readings.Length)
                    .SelectMany(i => Readings[i].Barcodes.Where(b => IsLaneBarcodeValue(_rows[i], b.Value)).Select(b => b.Format).Distinct())
                    .GroupBy(f => f, StringComparer.Ordinal)
                    .Where(g => g.Count() >= need)
                    .Select(g => g.Key),
                StringComparer.Ordinal);
        }

        /// <summary>Indices of the first <paramref name="perLane"/> checked rows of every lane that has a label there.</summary>
        public List<int> DiscoveryRows(int perLane) => Enumerable.Range(1, _lanes)
            .SelectMany(k => Enumerable.Range(0, _rows.Count).Where(i => UncoveredLanes(_rows[i]).Contains(k)).Take(perLane))
            .Distinct().OrderBy(i => i).ToList();

        /// <summary>
        /// Types decoded on at least <see cref="RowsToDetermineType"/> discovery rows (every row when there are fewer):
        /// the only types decoded on the remaining rows. Sporadic decodes (misreads) do not recur and drop out.
        /// </summary>
        public IReadOnlyCollection<string> RecurringTypes(IReadOnlyList<int> discovery)
        {
            var need = Math.Min(RowsToDetermineType, discovery.Count);
            return discovery.SelectMany(i => Readings[i].Barcodes.Select(b => b.Format).Distinct())
                .GroupBy(f => f, StringComparer.Ordinal)
                .Where(g => need > 0 && g.Count() >= need)
                .Select(g => g.Key).OrderBy(f => f, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Per lane: the types whose payload equals the lane's CSV barcode value in the lane's band on enough rows
        /// (the lane's determined types), and whether the lane carries barcodes at all - determined types, or
        /// checked barcodes in its band on enough rows and on at least half the rows that expect one (a barcode
        /// wired to the wrong column never matches the CSV, but still recurs and is still checked).
        /// </summary>
        public void FindLaneTypes()
        {
            _laneTypes = new HashSet<string>[_lanes];
            _laneHasBarcodes = new bool[_lanes];
            for (var k = 1; k <= _lanes; k++)
            {
                var lane = k;
                var expecting = Enumerable.Range(0, _rows.Count).Where(i => UncoveredLanes(_rows[i]).Contains(lane)).ToList();
                var need = Math.Min(RowsToDetermineType, expecting.Count);
                _laneTypes[k - 1] = new HashSet<string>(expecting
                    .SelectMany(i => LaneBarcodes(i, lane).Where(b => SameValue(b.Value, ExpectedBarcode(_rows[i], lane)))
                        .Select(b => b.Format).Distinct())
                    .GroupBy(f => f, StringComparer.Ordinal)
                    .Where(g => need > 0 && g.Count() >= need).Select(g => g.Key), StringComparer.Ordinal);
                var withBarcode = expecting.Count(i => LaneBarcodes(i, lane).Any());
                _laneHasBarcodes[k - 1] = _laneTypes[k - 1].Count > 0
                    || (need > 0 && withBarcode >= need && withBarcode * 2 >= expecting.Count);
            }
        }

        private bool JobHasBarcodes => _laneHasBarcodes.Any(x => x);

        // The checked barcodes of reading i that belong to lane k: by position, or the whole page for a grid.
        private IEnumerable<DecodedBarcode> LaneBarcodes(int i, int k) =>
            _grid ? Variable(i) : Variable(i).Where(b => LaneAt(b.CentreX) == k);

        /// <summary>
        /// A sporadic decode in a symbology the job does not use, whose value is no Kolom value of its row, is a
        /// misread: ZXing's EAN-8 reader (8 digits, one check digit) finds such codes in printed text and in QR
        /// modules (Weber A17291, Etiflex S-103096; 200 dpi only), and on some pages it claims a real Code 128 at
        /// every resolution, hiding it (A17291 page 6033); such a lane is re-read with only the job's symbologies.
        /// Sporadic means: in a lane where such decodes occur on fewer than half of the checked rows that expect
        /// a barcode (measured: A17291 at most 2 of 20 Quick rows and 2.6% in Full; Etiflex 0.12%). Where they
        /// occur on half or more, they are a real barcode (for example the second code of a dual-code label wired
        /// to a wrong value) and count as wrong, like any other barcode in the lane.
        /// </summary>
        private bool IsMisread(int i, DecodedBarcode b) =>
            IsOtherSymbologyNonCsv(i, b) && (_realOtherLanes.Count == 0 || !_realOtherLanes.Contains(LaneAt(b.CentreX)));

        private bool IsOtherSymbologyNonCsv(int i, DecodedBarcode b) =>
            _formats.Count > 0 && !_formats.Contains(b.Format) && ColumnOf(_rows[i], Clean(b.Value)) is null;

        /// <summary>
        /// Lanes where non-CSV decodes in another symbology occur on at least half of the checked rows that expect
        /// a barcode in that lane: those decodes are a real barcode, not misreads (see IsMisread). Needs the lane
        /// centres.
        /// </summary>
        public void FindSystematicOtherSymbology()
        {
            _realOtherLanes = new HashSet<int>();
            for (var k = 1; k <= _lanes; k++)
            {
                var lane = k;
                var expecting = Enumerable.Range(0, _rows.Count).Where(i => UncoveredLanes(_rows[i]).Contains(lane)).ToList();
                var with = expecting.Count(i => Readings[i].Barcodes.Any(b =>
                    !_static.Contains(Clean(b.Value)) && IsOtherSymbologyNonCsv(i, b) && LaneAt(b.CentreX) == lane));
                if (with > 0 && with * 2 >= expecting.Count) _realOtherLanes.Add(lane);
            }
        }

        // Barcodes of reading i that are checked: not static artwork and not misreads.
        private IEnumerable<DecodedBarcode> Variable(int i) =>
            Readings[i].Barcodes.Where(b => !_static.Contains(Clean(b.Value)) && !IsMisread(i, b));

        private int Misreads(int i) =>
            Readings[i].Barcodes.Count(b => !_static.Contains(Clean(b.Value)) && IsMisread(i, b));

        /// <summary>
        /// Lane centres from barcode positions across the checked rows: the per-lane median of barcodes equal to
        /// their row's Kolom_k, used only when those medians run left to right (so a column swap cannot swap the
        /// lanes); otherwise the n-th barcode on rows whose barcode count equals the uncovered lane count.
        /// Lanes never located are interpolated from the others.
        /// </summary>
        public void FindLaneCentres()
        {
            var minSamples = Math.Min(RowsToDetermineType, Readings.Length);
            var byValue = Medians(ValueSamples(), minSamples);
            var byOrder = Medians(OrderSamples(), minSamples);
            // A grid shows as two lanes in one column: by matched value, or (values all wrong) by left-to-right order.
            static bool SharedColumn(double?[] centres)
            {
                var xs = centres.Where(c => c.HasValue).Select(c => c!.Value).OrderBy(x => x).ToList();
                return xs.Zip(xs.Skip(1)).Any(pair => pair.Second - pair.First < GridColumnTolerance);
            }
            _grid = SharedColumn(byValue) || SharedColumn(byOrder);
            var v = IsIncreasing(byValue) ? byValue : null;
            var o = IsIncreasing(byOrder) ? byOrder : null;
            var known = v is not null && (o is null || Count(v) >= Count(o)) ? v : o ?? new double?[_lanes];
            if (Count(known) < _lanes && TextCentres() is { } text)
            {
                // Lanes without enough barcodes take their centre from the printed values (text-only lanes).
                var merged = known.Select((c, i) => c ?? (double?)text[i]).ToArray();
                if (IsIncreasing(merged)) known = merged;
                else if (Count(known) == 0) known = text.Select(x => (double?)x).ToArray();
            }
            _centres = Fill(known);
        }

        /// <summary>
        /// Lane centres of a job without barcodes: the positions of the kept words (values, their parts and words of
        /// their shape) split into as many groups as lanes at the widest gaps. Null when there are too few positions.
        /// </summary>
        private double[]? TextCentres()
        {
            var xs = Readings.Where(r => r is not null).SelectMany(r => r.Text).Select(t => (double)t.CentreX)
                .OrderBy(x => x).ToList();
            if (xs.Count == 0) return null;
            if (_lanes == 1) return new[] { xs.Average() };
            var cuts = Enumerable.Range(1, xs.Count - 1).Select(i => (Index: i, Gap: xs[i] - xs[i - 1]))
                .OrderByDescending(g => g.Gap).Take(_lanes - 1).Where(g => g.Gap > 0).Select(g => g.Index).OrderBy(i => i).ToList();
            if (cuts.Count != _lanes - 1) return null;
            var bounds = new[] { 0 }.Concat(cuts).Concat(new[] { xs.Count }).ToList();
            return Enumerable.Range(0, _lanes).Select(n => xs.Skip(bounds[n]).Take(bounds[n + 1] - bounds[n]).Average()).ToArray();
        }

        private List<double>[] ValueSamples()
        {
            var samples = NewSamples();
            for (var i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                foreach (var k in UncoveredLanes(row))
                {
                    var expected = ExpectedBarcode(row, k);
                    var hits = Variable(i).Where(b => SameValue(b.Value, expected)).ToList();
                    if (hits.Count == 1) samples[k - 1].Add(hits[0].CentreX);
                }
            }
            return samples;
        }

        private List<double>[] OrderSamples()
        {
            var samples = NewSamples();
            for (var i = 0; i < _rows.Count; i++)
            {
                var lanes = UncoveredLanes(_rows[i]).ToList();
                var codes = Variable(i).OrderBy(b => b.CentreX).ToList();
                if (codes.Count != lanes.Count) continue;
                for (var n = 0; n < lanes.Count; n++) samples[lanes[n] - 1].Add(codes[n].CentreX);
            }
            return samples;
        }

        private List<double>[] NewSamples() => Enumerable.Range(0, _lanes).Select(_ => new List<double>()).ToArray();

        private static double?[] Medians(List<double>[] samples, int minSamples = 1) => samples.Select(s =>
        {
            if (s.Count == 0 || s.Count < minSamples) return (double?)null;
            var sorted = s.OrderBy(x => x).ToList();
            var mid = sorted.Count / 2;
            return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        }).ToArray();

        private static int Count(double?[] centres) => centres.Count(c => c.HasValue);

        private static bool IsIncreasing(double?[] centres)
        {
            var known = centres.Where(c => c.HasValue).Select(c => c!.Value).ToList();
            return known.Count > 0 && known.Zip(known.Skip(1)).All(p => p.First < p.Second);
        }

        private double[] Fill(double?[] known)
        {
            var idx = Enumerable.Range(0, _lanes).Where(i => known[i].HasValue).ToList();
            var result = new double[_lanes];
            if (idx.Count >= 2)
            {
                for (var i = 0; i < _lanes; i++)
                {
                    if (known[i].HasValue) { result[i] = known[i]!.Value; continue; }
                    var left = idx.Where(j => j < i).DefaultIfEmpty(-1).Max();
                    var right = idx.Where(j => j > i).DefaultIfEmpty(-1).Min();
                    var (a, b) = left >= 0 && right >= 0 ? (left, right)
                        : left >= 0 ? (idx[^2], idx[^1])
                        : (idx[0], idx[1]);
                    result[i] = known[a]!.Value + (i - a) * (known[b]!.Value - known[a]!.Value) / (b - a);
                }
                return result;
            }

            // Fewer than two lanes located: divide the span between the outermost barcode centres equally,
            // or the page width when there is no span.
            var xs = Enumerable.Range(0, Readings.Length).SelectMany(Variable).Select(b => (double)b.CentreX).ToList();
            var width = Readings.Max(r => r.PageWidth);
            for (var i = 0; i < _lanes; i++)
            {
                result[i] = xs.Count > 0 && _lanes > 1 && xs.Max() > xs.Min()
                    ? xs.Min() + i * (xs.Max() - xs.Min()) / (_lanes - 1)
                    : (i + 0.5) * width / _lanes;
            }
            return result;
        }

        /// <summary>Lane k's horizontal band: halfway to the neighbouring lane centres, page edges outside.</summary>
        public (float Left, float Right) Band(int lane, float pageWidth)
        {
            if (_grid) return (0f, pageWidth); // a grid lane is not a column: retry the whole page
            var left = lane == 1 ? 0 : (_centres[lane - 2] + _centres[lane - 1]) / 2;
            var right = lane == _lanes ? Math.Max(pageWidth, _centres[lane - 1]) : (_centres[lane - 1] + _centres[lane]) / 2;
            return ((float)left, (float)right);
        }

        private int LaneAt(float x)
        {
            for (var k = 1; k < _lanes; k++)
                if (x < (_centres[k - 1] + _centres[k]) / 2) return k;
            return _lanes;
        }

        public List<int> MissingLanes(int i) => !JobHasBarcodes
            ? new List<int>()
            : _grid
                ? UncoveredLanes(_rows[i]).Where(k => !Variable(i).Any(b => SameValue(b.Value, ExpectedBarcode(_rows[i], k)))).Take(1).ToList()
                : UncoveredLanes(_rows[i]).Where(k => !Variable(i).Any(b => LaneAt(b.CentreX) == k)).ToList();

        /// <summary>
        /// A grid lane's barcodes on page i: its own value when on the page; otherwise the page's values that belong
        /// to no lane of the row, the n-th of them for the n-th lane whose value is missing (wrong, or none: not read).
        /// </summary>
        private List<DecodedBarcode> GridCandidates(int i, int row, int lane)
        {
            var page = Variable(i).OrderBy(b => b.CentreX).ToList();
            var lanes = UncoveredLanes(row).ToList();
            // Each lane claims one copy of its own value; what is left over (other values, or a second copy of a
            // lane's value: a lane wired to its neighbour) are strays.
            var claimed = new HashSet<int>();
            var found = new Dictionary<int, DecodedBarcode>();
            foreach (var j in lanes)
            {
                var hit = page.Select((b, n) => (b, n)).FirstOrDefault(x => !claimed.Contains(x.n) && SameValue(x.b.Value, ExpectedBarcode(row, j)));
                if (hit.b is null) continue;
                claimed.Add(hit.n);
                found[j] = hit.b;
            }
            if (found.TryGetValue(lane, out var own)) return new List<DecodedBarcode> { own };
            var strays = page.Where((_, n) => !claimed.Contains(n)).ToList();
            var missing = lanes.Where(j => !found.ContainsKey(j)).ToList();
            var n = missing.IndexOf(lane);
            return n >= 0 && n < strays.Count ? new List<DecodedBarcode> { strays[n] } : new List<DecodedBarcode>();
        }

        // Words of a misprinted value sit where the lane's value is printed: within this many points of it.
        private const float TextPositionTolerance = 8f;

        /// <summary>Per lane, the median position of words showing the lane's value (null where never found).</summary>
        private double?[] TextPositions()
        {
            var samples = NewSamples();
            for (var i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                foreach (var k in UncoveredLanes(row))
                {
                    var expected = Expected(row, k);
                    var first = Parts(expected).FirstOrDefault() ?? expected;
                    var hits = Readings[i].Text.Where(w => LaneAt(w.CentreX) == k
                        && (w.Text.Contains(expected, StringComparison.Ordinal) || w.Text.Contains(first, StringComparison.Ordinal))).ToList();
                    if (hits.Count >= 1 && expected.Length > 0) samples[k - 1].Add(hits[0].CentreX);
                }
            }
            return Medians(samples);
        }

        public VerificationReport Classify(
            Func<VerificationOutcome, string, int, IReadOnlyList<LaneFinding>?, IReadOnlyList<RowProblem>?, VerificationReport> report,
            RollTextResult rollTexts, IReadOnlyCollection<FixedBarcodeApproval> approvals)
        {
            var tally = Enumerable.Range(1, _lanes).Select(k => new Tally(k, _csv.BarcodeColumn(k), _csv.ValueColumn(k))
            {
                HasBarcodes = _laneHasBarcodes[k - 1],
                JobHasBarcodes = JobHasBarcodes,
                Types = _laneTypes[k - 1].OrderBy(f => f, StringComparer.Ordinal).ToList()
            }).ToArray();
            var problems = new List<RowProblem>();
            var textX = TextPositions();

            for (var i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                var reading = Readings[i];
                foreach (var k in UncoveredLanes(row))
                {
                    var t = tally[k - 1];
                    var expected = Expected(row, k);
                    var barcode = ExpectedBarcode(row, k);
                    t.Expected++;

                    // A. Barcodes (lanes that carry them): every variable barcode in the band must equal the lane's
                    // barcode column; each other one is wrong. In a job with barcodes, a lane without one is a warning.
                    var inBand = _grid
                        ? GridCandidates(i, row, k)
                        : Variable(i).Where(b => LaneAt(b.CentreX) == k).OrderBy(b => b.CentreX).ToList();
                    if (t.HasBarcodes || JobHasBarcodes)
                    {
                        if (inBand.Count == 0)
                        {
                            t.NotRead++;
                            problems.Add(new RowProblem(row, k, barcode, null, "not-read"));
                        }
                        if (inBand.Any(b => SameValue(b.Value, barcode))) t.Ok++;
                        foreach (var actual in inBand.Select(b => Clean(b.Value)).Where(v => !SameValue(v, barcode)))
                        {
                            t.Wrong++;
                            var column = ColumnOf(row, actual);
                            if (column is not null) t.WrongColumns[column] = t.WrongColumns.GetValueOrDefault(column) + 1;
                            problems.Add(new RowProblem(row, k, barcode, actual, "wrong"));
                        }
                    }

                    // C. Printed value: the band must show the lane's value whole or in all its parts; another lane's
                    // value is wrong, and so is a word of the value's shape where this lane's value is printed.
                    var bandWords = _grid ? reading.Text.ToList() : reading.Text.Where(w => LaneAt(w.CentreX) == k).ToList();
                    var words = bandWords.Select(w => w.Text).ToList();
                    if (Printed(words, expected)) { t.TextOk++; continue; }
                    if (_grid)
                    {
                        // Every lane's value is on a grid page: another lane's value or a same-shape word proves nothing.
                        t.TextNotRead++;
                        problems.Add(new RowProblem(row, k, expected, null, "text-not-read"));
                        continue;
                    }
                    var other = Enumerable.Range(1, _lanes).Where(j => j != k)
                        .Select(j => (Column: _csv.ValueColumn(j), Value: Expected(row, j)))
                        .FirstOrDefault(c => c.Value.Length > 0 && Printed(words, c.Value));
                    var shapes = new[] { expected }.Concat(Parts(expected)).Select(Shape).ToHashSet(StringComparer.Ordinal);
                    var misprint = textX[k - 1] is { } x
                        ? bandWords.FirstOrDefault(w => Math.Abs(w.CentreX - x) <= TextPositionTolerance && shapes.Contains(Shape(w.Text.Trim())))
                        : null;
                    // A word shaped like the value that is another column of this row: the template prints that column.
                    var wiredTo = bandWords.Select(w => (Text: w.Text.Trim(), Column: ColumnOf(row, w.Text.Trim())))
                        .FirstOrDefault(x => x.Column is not null && x.Column != _csv.ValueColumn(k)
                                             && shapes.Contains(Shape(x.Text)));
                    if (other.Value is not null)
                    {
                        t.TextWrong++;
                        t.TextColumns[other.Column] = t.TextColumns.GetValueOrDefault(other.Column) + 1;
                        problems.Add(new RowProblem(row, k, expected, other.Value, "text-wrong"));
                    }
                    else if (wiredTo.Column is not null)
                    {
                        t.TextWrong++;
                        t.TextColumns[wiredTo.Column] = t.TextColumns.GetValueOrDefault(wiredTo.Column) + 1;
                        problems.Add(new RowProblem(row, k, expected, wiredTo.Text, "text-wrong"));
                    }
                    else if (misprint is not null)
                    {
                        t.TextWrong++;
                        problems.Add(new RowProblem(row, k, expected, misprint.Text.Trim(), "text-wrong"));
                    }
                    else
                    {
                        t.TextNotRead++;
                        problems.Add(new RowProblem(row, k, expected, null, "text-not-read"));
                    }
                }
            }

            var lanes = tally.Select(t => t.ToFinding()).ToList();
            var misreads = Enumerable.Range(0, _rows.Count).Sum(Misreads);
            // Roll-text problems lead the blocking reasons (first three, then a count), lane summaries follow.
            var blocking = rollTexts.Problems.Take(3).ToList();
            if (rollTexts.Problems.Count > 3) blocking.Add($"and {rollTexts.Problems.Count - 3} more");
            blocking.AddRange(tally.Where(t => t.IsBlocking).Select(t => t.Summary));
            var applicable = tally.Where(t => t.Expected > 0).ToList();
            var unverified = applicable.Where(t => t.VerifiedBy == LaneVerifiedBy.NotChecked).Select(t => t.Lane).ToList();
            var nothingVerified = applicable.Count > 0 && unverified.Count == applicable.Count;
            // Blocking problems (wrong, text-wrong, not-read in a lane that was never read) before warnings.
            bool Blocks(RowProblem p) => p.Kind is "wrong" or "text-wrong";
            var examples = problems.OrderBy(p => Blocks(p) ? 0 : 1).ThenBy(p => p.Row).ThenBy(p => p.Lane)
                .Take(VerificationReport.MaxExamples).ToList();

            (VerificationOutcome Outcome, string Headline) Decide(IReadOnlyList<string> reasons)
            {
                VerificationOutcome outcome;
                string headline;
                if (reasons.Count > 0)
                {
                    outcome = VerificationOutcome.Blocked;
                    headline = "Blocked: " + string.Join("; ", reasons);
                }
                else if (nothingVerified)
                {
                    outcome = VerificationOutcome.NotChecked;
                    headline = $"Not checked: {_rows.Count} rows read, but no barcode or printed value of any lane matches the CSV " +
                               "(barcode type not supported, or the values are not printed as text)";
                }
                else
                {
                    var warnings = new List<string>();
                    var notRead = tally.Sum(t => t.NotRead);
                    var textNotRead = tally.Sum(t => t.TextNotRead);
                    if (notRead > 0) warnings.Add(Plural(notRead, "barcode", "barcodes") + " not read");
                    if (textNotRead > 0) warnings.Add(Plural(textNotRead, "printed number", "printed numbers") + " not found");
                    if (rollTexts.Warnings.Count > 0)
                        warnings.Add(Plural(rollTexts.Warnings.Count, "roll text warning", "roll text warnings"));
                    if (unverified.Count > 0) warnings.Add(LaneList(unverified) + " not checked");
                    outcome = warnings.Count > 0 ? VerificationOutcome.PassedWithWarnings : VerificationOutcome.Passed;
                    headline = warnings.Count > 0
                        ? $"Passed with warnings: {_rows.Count} rows checked, {string.Join(", ", warnings)}"
                        : JobHasBarcodes
                            ? $"Passed: {_rows.Count} rows checked, all barcodes and printed numbers match the CSV"
                            : $"Passed: {_rows.Count} rows checked, all printed values match the CSV (no barcodes)";
                }
                if (misreads > 0) headline += $" (ignored {Plural(misreads, "misread", "misreads")} in another symbology)";
                return (outcome, headline);
            }

            // Unconfirmed fixed barcodes block after every other reason. What the job would be once they are
            // confirmed is kept only when they are its only blocking reason, so confirming them can release it.
            var fixedBarcodes = FixedFindings(approvals);
            var unconfirmed = fixedBarcodes.Where(f => f.ConfirmedBy is null).Select(f => f.Message).ToList();
            var withoutFixed = Decide(blocking);
            var (outcome, headline) = Decide(blocking.Concat(unconfirmed).ToList());
            var release = unconfirmed.Count > 0 && blocking.Count == 0;

            return report(outcome, headline, _rows.Count, lanes, examples) with
            {
                NotCheckedReason = outcome == VerificationOutcome.NotChecked ? NotCheckedReasons.NothingVerifiable : null,
                StaticBarcodes = StaticBarcodes,
                FixedBarcodes = fixedBarcodes,
                Notes = fixedBarcodes.Where(f => f.ConfirmedBy is not null).Select(f => f.Message)
                    .Concat(_grid ? new[] { GridNote } : Array.Empty<string>()).ToList(),
                OutcomeIfFixedConfirmed = release ? withoutFixed.Outcome : null,
                HeadlineIfFixedConfirmed = release ? withoutFixed.Headline : null,
                HeadlineWithoutFixed = unconfirmed.Count > 0 && !release ? withoutFixed.Headline : null,
                IgnoredMisreads = misreads
            };
        }
    }

    private sealed class Occurrences
    {
        public int Rows;
        public Dictionary<string, int> Formats { get; } = new(StringComparer.Ordinal);
        public List<float> Xs { get; } = new();
    }

    private sealed class Tally
    {
        public Tally(int lane, string barcodeColumn, string valueColumn)
        {
            Lane = lane;
            BarcodeColumn = barcodeColumn;
            ValueColumn = valueColumn;
        }
        public int Lane { get; }
        public string BarcodeColumn { get; }
        public string ValueColumn { get; }
        public bool HasBarcodes { get; init; }
        public bool JobHasBarcodes { get; init; }
        public IReadOnlyList<string> Types { get; init; } = Array.Empty<string>();
        public int Expected, Ok, Wrong, NotRead, TextOk, TextWrong, TextNotRead;
        public Dictionary<string, int> WrongColumns { get; } = new();
        public Dictionary<string, int> TextColumns { get; } = new();

        private static (string Column, int Count)? Top(Dictionary<string, int> d) =>
            d.Count == 0 ? null : d.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Select(p => (p.Key, p.Value)).First();

        public bool NeverRead => Expected > 0 && NotRead == Expected;
        public bool IsBlocking => Wrong > 0 || TextWrong > 0;

        public LaneVerifiedBy VerifiedBy
        {
            get
            {
                var need = Math.Min(RowsToDetermineType, Expected);
                var barcode = HasBarcodes && Ok > 0 && Ok >= need;
                var text = TextOk > 0 && TextOk >= need;
                return barcode && text ? LaneVerifiedBy.Both : barcode ? LaneVerifiedBy.Barcode
                    : text ? LaneVerifiedBy.Text : LaneVerifiedBy.NotChecked;
            }
        }

        public string Summary
        {
            get
            {
                var prefix = $"lane {Lane}: ";
                if (Expected == 0) return prefix + "covered on every checked row";
                if (Wrong > 0)
                {
                    return Top(WrongColumns) is { } c
                        ? prefix + $"{c.Count}/{Expected} barcodes contain {c.Column}, expected {BarcodeColumn}"
                        : prefix + $"{Wrong}/{Expected} barcodes do not match {BarcodeColumn}";
                }
                if (TextWrong > 0)
                {
                    return Top(TextColumns) is { } tc
                        ? prefix + $"{tc.Count}/{Expected} printed numbers show {tc.Column}, expected {ValueColumn}"
                        : prefix + $"{TextWrong}/{Expected} printed numbers differ from {ValueColumn}";
                }
                if (VerifiedBy == LaneVerifiedBy.NotChecked)
                    return prefix + "not checked: no barcode or printed value matches the CSV";
                if (!HasBarcodes)
                {
                    var text = new List<string> { $"{TextOk}/{Expected} printed values OK" };
                    if (TextNotRead > 0) text.Add(Plural(TextNotRead, "printed number", "printed numbers") + " not found");
                    return prefix + (JobHasBarcodes ? "no barcode found, " : "") + string.Join(", ", text);
                }
                var parts = new List<string> { $"{Ok}/{Expected} OK" };
                if (NotRead > 0) parts.Add(Plural(NotRead, "barcode", "barcodes") + " not read");
                if (TextNotRead > 0) parts.Add(Plural(TextNotRead, "printed number", "printed numbers") + " not found");
                return prefix + string.Join(", ", parts);
            }
        }

        public LaneFinding ToFinding() =>
            new(Lane, Ok, Wrong, NotRead, TextWrong, TextNotRead, Top(WrongColumns)?.Column, Summary)
            {
                Symbologies = Types,
                VerifiedBy = Expected == 0 ? LaneVerifiedBy.NotChecked : VerifiedBy,
                NotCheckedReason = Expected > 0 && VerifiedBy == LaneVerifiedBy.NotChecked && !IsBlocking
                    ? NotCheckedReasons.NothingVerifiable : null
            };
    }
}
