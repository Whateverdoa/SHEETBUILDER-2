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
/// A sampled value counts for a candidate only when it is in the value set of the lane its horizontal position
/// maps to, using the candidate's own lane count.
/// </summary>
public static class CsvContentMatcher
{
    private const int MinSampled = 3;
    private static readonly Regex LaneColumn = new(@"_(?<k>\d+)$", RegexOptions.CultureInvariant);

    private sealed record Value(int Page, string Text, float CentreX, float PageWidth);
    private sealed record Candidate(string Path, int LaneCount, int Rows, HashSet<string>[] Lanes);

    public static ContentMatchResult Match(IPageInspector pdf,
        IReadOnlyList<(string RelativePath, string AbsolutePath)> candidates, VerificationOptions options,
        CancellationToken ct)
    {
        var none = (IReadOnlyList<ContentSample>)Array.Empty<ContentSample>();
        List<Value> values;
        try { values = Sample(pdf, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new ContentMatchResult(ContentVerdict.Unavailable, null, none); }
        if (values.Count < MinSampled) return new ContentMatchResult(ContentVerdict.Unavailable, null, none);

        var loaded = new List<Candidate>();
        foreach (var (relative, absolute) in candidates.Take(Math.Max(1, options.ContentCheckMaxCandidates)))
        {
            ct.ThrowIfCancellationRequested();
            try { loaded.Add(Load(relative, absolute)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        if (loaded.Count == 0) return new ContentMatchResult(ContentVerdict.Unavailable, null, none);

        var threshold = options.ContentMatchThreshold;
        var sampledPages = values.Select(v => v.Page).Distinct().Order().ToList();
        var samples = new List<ContentSample>();
        var pagesOf = new List<HashSet<int>>();
        foreach (var c in loaded)
        {
            var matched = 0;
            var perPage = values.GroupBy(v => v.Page).ToDictionary(g => g.Key, g => (Total: g.Count(), Hit: 0));
            foreach (var v in values)
            {
                if (!c.Lanes[LaneOf(v, c.LaneCount) - 1].Contains(v.Text)) continue;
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
        return new ContentMatchResult(ContentVerdict.Mismatch, null, samples);
    }

    private static int LaneOf(Value v, int laneCount)
    {
        var width = v.PageWidth / laneCount;
        var lane = width > 0 ? (int)Math.Floor(v.CentreX / width) : 0;
        return Math.Clamp(lane, 0, laneCount - 1) + 1;
    }

    private static List<Value> Sample(IPageInspector pdf, CancellationToken ct)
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
        return barcodes.Count >= MinSampled ? barcodes : text;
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
        var rows = 0;
        foreach (var record in records.Skip(1))
        {
            if (record.All(string.IsNullOrWhiteSpace)) continue;
            rows++;
            for (var i = 0; i < record.Length && i < header.Length; i++)
                if (laneOf[i] > 0 && !string.IsNullOrWhiteSpace(record[i])) lanes[laneOf[i] - 1].Add(record[i].Trim());
        }
        return new Candidate(relative, laneCount, rows, lanes);
    }
}
