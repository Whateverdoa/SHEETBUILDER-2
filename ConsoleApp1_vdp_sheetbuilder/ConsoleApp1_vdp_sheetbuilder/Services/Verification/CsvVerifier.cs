namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

/// <summary>
/// Compares the barcodes and printed numbers of a VDP PDF with its CSV (row r = page r, lane k = Kolom_k)
/// and decides the outcome per the spec's Outcome rules. "Not read" is never treated as "wrong".
/// </summary>
public static class CsvVerifier
{
    private const string NotBelong = "CSV does not belong to this PDF";

    public static VerificationReport Verify(VerificationCsv csv, IPageInspector pages, VerificationMode mode,
        VerificationOptions options, Action<int, int>? onRowChecked = null)
    {
        var covering = options.CoveringBackgrounds;
        var pdfPages = pages.PageCount;

        VerificationReport Report(VerificationOutcome outcome, string headline, int rowsChecked,
            IReadOnlyList<LaneFinding>? lanes, IReadOnlyList<RowProblem>? examples) =>
            new(outcome, headline, mode, csv.RowCount, pdfPages, rowsChecked,
                lanes ?? Array.Empty<LaneFinding>(), examples ?? Array.Empty<RowProblem>());

        if (mode == VerificationMode.Off)
            return Report(VerificationOutcome.NotChecked, "Not checked: verification is off", 0, null, null);

        if (csv.RowCount != pdfPages)
            return Report(VerificationOutcome.Blocked, $"{NotBelong}: {csv.RowCount} rows, {pdfPages} pages", 0, null, null);

        var rows = RowSelector.Select(csv, mode, options.QuickRows, covering);
        if (rows.Count == 0)
            return Report(VerificationOutcome.NotChecked, "Not checked: every row is covered, nothing to compare", 0, null, null);

        var job = new Job(csv, covering, rows);

        // Pass 1: read every selected row. The first one also confirms the CSV belongs to this PDF.
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var reading = pages.Read(row);
            if (i == 0 && !job.AnyValueOnPage(row, reading))
            {
                reading = pages.Read(row, new[] { (0f, reading.PageWidth) });
                if (!job.AnyValueOnPage(row, reading))
                {
                    onRowChecked?.Invoke(1, rows.Count);
                    return Report(VerificationOutcome.Blocked,
                        $"{NotBelong}: no value of row {row} found on page {row}", 1, null, null);
                }
            }
            job.Readings[i] = reading;
            onRowChecked?.Invoke(i + 1, rows.Count);
        }

        job.FindStaticBarcodes();
        job.FindLaneCentres();

        // Pass 2: re-read rows where an expected lane has no barcode, with only those lanes as retry bands.
        for (var i = 0; i < rows.Count; i++)
        {
            var missing = job.MissingLanes(i);
            if (missing.Count == 0) continue;
            var width = job.Readings[i].PageWidth;
            job.Readings[i] = pages.Read(rows[i], missing.Select(k => job.Band(k, width)).ToList());
        }

        return job.Classify(Report);
    }

    private static string Clean(string value) => value.Trim();

    private static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    private sealed class Job
    {
        private readonly VerificationCsv _csv;
        private readonly IReadOnlyCollection<string> _covering;
        private readonly IReadOnlyList<int> _rows;
        private readonly int _lanes;
        private HashSet<string> _static = new(StringComparer.Ordinal);
        private double[] _centres = Array.Empty<double>();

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

        private IEnumerable<int> UncoveredLanes(int row) =>
            Enumerable.Range(1, _lanes).Where(k => !_csv.IsCovered(row, k, _covering));

        // First column ("Kolom_j") of this row whose value equals the given value.
        private string? ColumnOf(int row, string value)
        {
            for (var j = 1; j <= _lanes; j++)
            {
                var v = Expected(row, j);
                if (v.Length > 0 && v == value) return $"Kolom_{j}";
            }
            return null;
        }

        public bool AnyValueOnPage(int row, PageReading reading)
        {
            var values = UncoveredLanes(row).Select(k => Expected(row, k)).Where(v => v.Length > 0).ToList();
            return values.Any(v =>
                reading.Barcodes.Any(b => Clean(b.Value) == v) ||
                reading.Text.Any(t => t.Text.Contains(v, StringComparison.Ordinal)));
        }

        /// <summary>
        /// A barcode value present on every checked row that equals no Kolom value of its row is static artwork.
        /// Needs at least two rows, so a single odd barcode is never excused as static.
        /// </summary>
        public void FindStaticBarcodes()
        {
            if (Readings.Length < 2) return;
            List<string>? common = null;
            foreach (var r in Readings)
            {
                var values = r.Barcodes.Select(b => Clean(b.Value)).Distinct();
                common = common is null ? values.ToList() : common.Intersect(values).ToList();
            }
            _static = new HashSet<string>(
                common!.Where(v => _rows.All(row => ColumnOf(row, v) is null)), StringComparer.Ordinal);
        }

        public IReadOnlyList<string> StaticBarcodes => _static.OrderBy(v => v, StringComparer.Ordinal).ToList();

        private IEnumerable<DecodedBarcode> Variable(PageReading r) =>
            r.Barcodes.Where(b => !_static.Contains(Clean(b.Value)));

        /// <summary>
        /// Lane centres from barcode positions across the checked rows: the per-lane median of barcodes equal to
        /// their row's Kolom_k, used only when those medians run left to right (so a column swap cannot swap the
        /// lanes); otherwise the n-th barcode on rows whose barcode count equals the uncovered lane count.
        /// Lanes never located are interpolated from the others.
        /// </summary>
        public void FindLaneCentres()
        {
            var byValue = Medians(ValueSamples());
            var byOrder = Medians(OrderSamples());
            var v = IsIncreasing(byValue) ? byValue : null;
            var o = IsIncreasing(byOrder) ? byOrder : null;
            var known = v is not null && (o is null || Count(v) >= Count(o)) ? v : o ?? new double?[_lanes];
            _centres = Fill(known);
        }

        private List<double>[] ValueSamples()
        {
            var samples = NewSamples();
            for (var i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                foreach (var k in UncoveredLanes(row))
                {
                    var expected = Expected(row, k);
                    var hits = Variable(Readings[i]).Where(b => Clean(b.Value) == expected).ToList();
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
                var codes = Variable(Readings[i]).OrderBy(b => b.CentreX).ToList();
                if (codes.Count != lanes.Count) continue;
                for (var n = 0; n < lanes.Count; n++) samples[lanes[n] - 1].Add(codes[n].CentreX);
            }
            return samples;
        }

        private List<double>[] NewSamples() => Enumerable.Range(0, _lanes).Select(_ => new List<double>()).ToArray();

        private static double?[] Medians(List<double>[] samples) => samples.Select(s =>
        {
            if (s.Count == 0) return (double?)null;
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
            var xs = Readings.SelectMany(Variable).Select(b => (double)b.CentreX).ToList();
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

        public List<int> MissingLanes(int i) =>
            UncoveredLanes(_rows[i]).Where(k => !Variable(Readings[i]).Any(b => LaneAt(b.CentreX) == k)).ToList();

        public VerificationReport Classify(
            Func<VerificationOutcome, string, int, IReadOnlyList<LaneFinding>?, IReadOnlyList<RowProblem>?, VerificationReport> report)
        {
            var tally = Enumerable.Range(1, _lanes).Select(k => new Tally(k)).ToArray();
            var problems = new List<RowProblem>();

            for (var i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                var reading = Readings[i];
                foreach (var k in UncoveredLanes(row))
                {
                    var t = tally[k - 1];
                    var expected = Expected(row, k);
                    t.Expected++;

                    // A. Barcode: OK if any barcode in the band equals Kolom_k; otherwise the nearest one is wrong.
                    var inBand = Variable(reading).Where(b => LaneAt(b.CentreX) == k)
                        .OrderBy(b => Math.Abs(b.CentreX - _centres[k - 1])).ToList();
                    if (inBand.Any(b => Clean(b.Value) == expected)) t.Ok++;
                    else if (inBand.Count > 0)
                    {
                        var actual = Clean(inBand[0].Value);
                        t.Wrong++;
                        var column = ColumnOf(row, actual);
                        if (column is not null) t.WrongColumns[column] = t.WrongColumns.GetValueOrDefault(column) + 1;
                        problems.Add(new RowProblem(row, k, expected, actual, "wrong"));
                    }
                    else
                    {
                        t.NotRead++;
                        problems.Add(new RowProblem(row, k, expected, null, "not-read"));
                    }

                    // C. Printed number: the band must contain Kolom_k; another column's value without it is wrong.
                    var words = reading.Text.Where(w => LaneAt(w.CentreX) == k).Select(w => w.Text).ToList();
                    if (words.Any(w => w.Contains(expected, StringComparison.Ordinal))) continue;
                    var other = Enumerable.Range(1, _lanes).Where(j => j != k)
                        .Select(j => (Column: $"Kolom_{j}", Value: Expected(row, j)))
                        .FirstOrDefault(c => c.Value.Length > 0 && words.Any(w => w.Contains(c.Value, StringComparison.Ordinal)));
                    if (other.Value is not null)
                    {
                        t.TextWrong++;
                        t.TextColumns[other.Column] = t.TextColumns.GetValueOrDefault(other.Column) + 1;
                        problems.Add(new RowProblem(row, k, expected, other.Value, "text-wrong"));
                    }
                    else
                    {
                        t.TextNotRead++;
                        problems.Add(new RowProblem(row, k, expected, null, "text-not-read"));
                    }
                }
            }

            var lanes = tally.Select(t => t.ToFinding()).ToList();
            var blocking = tally.Where(t => t.IsBlocking).Select(t => t.Summary).ToList();
            var examples = problems.OrderBy(p => p.Row).ThenBy(p => p.Lane)
                .Take(VerificationReport.MaxExamples).ToList();

            VerificationOutcome outcome;
            string headline;
            if (blocking.Count > 0)
            {
                outcome = VerificationOutcome.Blocked;
                headline = "Blocked: " + string.Join("; ", blocking);
            }
            else
            {
                var warnings = new List<string>();
                var notRead = tally.Sum(t => t.NotRead);
                var textNotRead = tally.Sum(t => t.TextNotRead);
                if (notRead > 0) warnings.Add(Plural(notRead, "barcode", "barcodes") + " not read");
                if (textNotRead > 0) warnings.Add(Plural(textNotRead, "printed number", "printed numbers") + " not found");
                outcome = warnings.Count > 0 ? VerificationOutcome.PassedWithWarnings : VerificationOutcome.Passed;
                headline = warnings.Count > 0
                    ? $"Passed with warnings: {_rows.Count} rows checked, {string.Join(", ", warnings)}"
                    : $"Passed: {_rows.Count} rows checked, all barcodes and printed numbers match the CSV";
                if (_static.Count > 0) headline += $" (ignored static barcode {string.Join(", ", StaticBarcodes)})";
            }

            return report(outcome, headline, _rows.Count, lanes, examples) with { StaticBarcodes = StaticBarcodes };
        }
    }

    private sealed class Tally
    {
        public Tally(int lane) => Lane = lane;
        public int Lane { get; }
        public int Expected, Ok, Wrong, NotRead, TextWrong, TextNotRead;
        public Dictionary<string, int> WrongColumns { get; } = new();
        public Dictionary<string, int> TextColumns { get; } = new();

        private static (string Column, int Count)? Top(Dictionary<string, int> d) =>
            d.Count == 0 ? null : d.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Select(p => (p.Key, p.Value)).First();

        private bool NeverRead => Expected > 0 && NotRead == Expected;
        public bool IsBlocking => Wrong > 0 || TextWrong > 0 || NeverRead;

        public string Summary
        {
            get
            {
                var prefix = $"lane {Lane}: ";
                if (Expected == 0) return prefix + "covered on every checked row";
                if (NeverRead) return prefix + "no barcode found";
                if (Wrong > 0)
                {
                    return Top(WrongColumns) is { } c
                        ? prefix + $"{c.Count}/{Expected} barcodes contain {c.Column}, expected Kolom_{Lane}"
                        : prefix + $"{Wrong}/{Expected} barcodes do not match Kolom_{Lane}";
                }
                if (TextWrong > 0 && Top(TextColumns) is { } tc)
                    return prefix + $"{tc.Count}/{Expected} printed numbers show {tc.Column}, expected Kolom_{Lane}";
                var parts = new List<string> { $"{Ok}/{Expected} OK" };
                if (NotRead > 0) parts.Add(Plural(NotRead, "barcode", "barcodes") + " not read");
                if (TextNotRead > 0) parts.Add(Plural(TextNotRead, "printed number", "printed numbers") + " not found");
                return prefix + string.Join(", ", parts);
            }
        }

        public LaneFinding ToFinding() =>
            new(Lane, Ok, Wrong, NotRead, TextWrong, TextNotRead, Top(WrongColumns)?.Column, Summary);
    }
}
