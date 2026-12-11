using System.Text.RegularExpressions;

namespace ConsoleApp1_vdp_sheetbuilder.Services.Verification;

public enum ContentVerdict { Confirmed, Mismatch, Ambiguous, Combined, Unavailable }

public sealed record ContentSample(string CsvPath, int Sampled, int Matched, IReadOnlyList<int> PagesMatched, int CsvRows)
{
    /// <summary>The PDF pages the values were sampled from (1, 2 and the last page, deduplicated).</summary>
    public IReadOnlyList<int> PagesSampled { get; init; } = [];
}

public sealed record ContentMatchResult(ContentVerdict Verdict, string? CsvPath, IReadOnlyList<ContentSample> Samples);

/// <summary>
/// R4: samples pages 1, 2 and the last page of a PDF and decides which candidate CSV the content belongs to.
/// When a page's sampled values stand in as many x-columns as the candidate has lanes, a value counts for the
/// candidate only when it is in the value set of the lane its horizontal position maps to. Otherwise (a grid
/// layout such as an A5 sticker sheet, or a page with fewer or more columns) a value counts when it is in any
/// lane of the candidate.
/// Values compare as the full check compares them (<see cref="CsvVerifier.SameValue"/>, GS1 included). A value
/// that repeats in the sample and is in no candidate (fixed artwork, as <c>FindStaticBarcodes</c> finds it) is
/// left out. Barcodes are the evidence; when fewer than three remain, numeric text runs are used instead, and a
/// text-only sample never yields Mismatch (Unavailable instead): a D1 block needs barcode evidence.
/// </summary>
public static class CsvContentMatcher
{
    private const int MinSampled = 3;
    /// <summary>
    /// Two CentreX values belong to the same x-column when they are at most this fraction of a lane width
    /// (PageWidth / laneCount) apart. A quarter lane absorbs the small drift of one lane's barcodes and
    /// centred text, while columns of neighbouring lanes, a full lane width apart, stay separate.
    /// </summary>
    private const float ColumnTolerance = 0.25f;
    private static readonly Regex LaneColumn = new(@"_(?<k>\d+)$", RegexOptions.CultureInvariant);

    private sealed record Value(int Page, string Text, float CentreX, float PageWidth);
    private sealed record Candidate(string Path, int LaneCount, int Rows, HashSet<string>[] Lanes, List<string>[] Gs1Lanes)
    {
        /// <summary>The value is in lane <paramref name="lane"/> (1-based) as the full check compares values.</summary>
        public bool InLane(int lane, string value) =>
            Lanes[lane - 1].Contains(value) || Gs1Lanes[lane - 1].Any(e => CsvVerifier.SameValue(value, e));

        public bool InAnyLane(string value) => Enumerable.Range(1, LaneCount).Any(k => InLane(k, value));
    }

    public static ContentMatchResult Match(IPageInspector pdf,
        IReadOnlyList<(string RelativePath, string AbsolutePath)> candidates, VerificationOptions options,
        CancellationToken ct)
    {
        var none = (IReadOnlyList<ContentSample>)Array.Empty<ContentSample>();
        List<Value> barcodes, text;
        try { (barcodes, text) = Sample(pdf, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new ContentMatchResult(ContentVerdict.Unavailable, null, none); }
        if (barcodes.Count < MinSampled && text.Count < MinSampled) return new ContentMatchResult(ContentVerdict.Unavailable, null, none);

        var loaded = new List<Candidate>();
        foreach (var (relative, absolute) in candidates.Take(Math.Max(1, options.ContentCheckMaxCandidates)))
        {
            ct.ThrowIfCancellationRequested();
            try { loaded.Add(Load(relative, absolute)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        if (loaded.Count == 0) return new ContentMatchResult(ContentVerdict.Unavailable, null, none);

        var values = WithoutFixed(barcodes, loaded);
        var textOnly = values.Count < MinSampled;
        if (textOnly) values = WithoutFixed(text, loaded);
        if (values.Count < MinSampled) return new ContentMatchResult(ContentVerdict.Unavailable, null, none);

        var threshold = options.ContentMatchThreshold;
        var sampledPages = values.Select(v => v.Page).Distinct().Order().ToList();
        var samples = new List<ContentSample>();
        var pagesOf = new List<HashSet<int>>();
        foreach (var c in loaded)
        {
            var matched = 0;
            var perPage = values.GroupBy(v => v.Page).ToDictionary(g => g.Key, g => (Total: g.Count(), Hit: 0));
            var laneRuleOn = values.GroupBy(v => v.Page)
                .ToDictionary(g => g.Key, g => ColumnCount(g, c.LaneCount) == c.LaneCount);
            foreach (var v in values)
            {
                var hit = laneRuleOn[v.Page] ? c.InLane(LaneOf(v, c.LaneCount), v.Text) : c.InAnyLane(v.Text);
                if (!hit) continue;
                matched++;
                var p = perPage[v.Page];
                perPage[v.Page] = (p.Total, p.Hit + 1);
            }
            var pages = perPage.Where(p => (double)p.Value.Hit / p.Value.Total >= threshold).Select(p => p.Key).Order().ToList();
            pagesOf.Add(pages.ToHashSet());
            samples.Add(new ContentSample(c.Path, values.Count, matched, pages, c.Rows) { PagesSampled = sampledPages });
        }

        var passing = samples.Where(s => (double)s.Matched / s.Sampled >= threshold).ToList();
        if (passing.Count == 1) return new ContentMatchResult(ContentVerdict.Confirmed, passing[0].CsvPath, samples);
        if (passing.Count > 1) return new ContentMatchResult(ContentVerdict.Ambiguous, null, samples);

        var everyPageMatches = sampledPages.All(p => pagesOf.Any(set => set.Contains(p)));
        // At least two different candidates must each hold some sampled page.
        var distinct = pagesOf.Count(set => set.Count > 0);
        if (everyPageMatches && distinct >= 2)
            return new ContentMatchResult(ContentVerdict.Combined, null, samples);
        // Text runs alone are too weak to call the pick wrong: no D1 without barcode evidence.
        return new ContentMatchResult(textOnly ? ContentVerdict.Unavailable : ContentVerdict.Mismatch, null, samples);
    }

    /// <summary>
    /// Leaves out fixed values: a value that occurs more than once in the sample (on several pages or labels) and
    /// is in no lane of any candidate, like the fixed barcodes the full check sets aside.
    /// </summary>
    private static List<Value> WithoutFixed(List<Value> values, IReadOnlyList<Candidate> candidates)
    {
        var fixedValues = values.GroupBy(v => v.Text, StringComparer.Ordinal)
            .Where(g => g.Count() >= 2 && !candidates.Any(c => c.InAnyLane(g.Key)))
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        return fixedValues.Count == 0 ? values : values.Where(v => !fixedValues.Contains(v.Text)).ToList();
    }

    /// <summary>Counts the x-columns the values of one page stand in (see <see cref="ColumnTolerance"/>).</summary>
    private static int ColumnCount(IEnumerable<Value> page, int laneCount)
    {
        var xs = page.Select(v => v.CentreX).Order().ToList();
        if (xs.Count == 0) return 0;
        var gap = page.First().PageWidth / laneCount * ColumnTolerance;
        var columns = 1;
        for (var i = 1; i < xs.Count; i++)
            if (xs[i] - xs[i - 1] > gap) columns++;
        return columns;
    }

    private static int LaneOf(Value v, int laneCount)
    {
        var width = v.PageWidth / laneCount;
        var lane = width > 0 ? (int)Math.Floor(v.CentreX / width) : 0;
        return Math.Clamp(lane, 0, laneCount - 1) + 1;
    }

    private static (List<Value> Barcodes, List<Value> Text) Sample(IPageInspector pdf, CancellationToken ct)
    {
        var count = pdf.PageCount;
        var pages = new[] { 1, 2, count }.Where(p => p >= 1 && p <= count).Distinct().ToList();
        var barcodes = new List<Value>();
        var text = new List<Value>();
        foreach (var page in pages)
        {
            ct.ThrowIfCancellationRequested();
            var reading = pdf.Read(page);
            barcodes.AddRange(reading.Barcodes.Select(b => new Value(page, b.Value.Trim(), b.CentreX, reading.PageWidth)));
            text.AddRange(reading.Text
                .Select(t => t.Text.Trim())
                .Select((t, i) => (t, i))
                .Where(x => x.t.Length >= 4 && x.t.Any(char.IsDigit))
                .Select(x => new Value(page, x.t, reading.Text[x.i].CentreX, reading.PageWidth)));
        }
        return (barcodes, text);
    }

    private static Candidate Load(string relative, string absolute)
    {
        var records = VerificationCsv.ReadRecords(absolute);
        if (records.Count == 0) throw new InvalidDataException("CSV is empty");
        var header = records[0].Select(h => h.Trim()).ToArray();
        var laneOf = new int[header.Length];
        var laneCount = 0;
        for (var i = 0; i < header.Length; i++)
        {
            var m = LaneColumn.Match(header[i]);
            if (m.Success && int.TryParse(m.Groups["k"].Value, out var k) && k >= 1) { laneOf[i] = k; laneCount = Math.Max(laneCount, k); }
        }
        if (laneCount == 0) throw new InvalidDataException("no lane columns");
        var lanes = Enumerable.Range(0, laneCount).Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToArray();
        var gs1Lanes = Enumerable.Range(0, laneCount).Select(_ => new List<string>()).ToArray();
        var rows = 0;
        foreach (var record in records.Skip(1))
        {
            if (record.All(string.IsNullOrWhiteSpace)) continue;
            rows++;
            for (var i = 0; i < record.Length && i < header.Length; i++)
                if (laneOf[i] > 0 && !string.IsNullOrWhiteSpace(record[i]))
                {
                    var value = record[i].Trim();
                    if (lanes[laneOf[i] - 1].Add(value) && value.StartsWith('(')) gs1Lanes[laneOf[i] - 1].Add(value);
                }
        }
        return new Candidate(relative, laneCount, rows, lanes, gs1Lanes);
    }
}
