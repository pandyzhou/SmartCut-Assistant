using System.Security.Cryptography;
using System.Text;

namespace SmartCut.Core.Editing;

/// <summary>What sentence_safe_spans did: sentences completed and fragments dropped, kept seconds before and after.</summary>
public sealed record SentenceStats(int Expanded, int Dropped, double Before, double After);

/// <summary>A cut word_safe_spans moved: the span before and after.</summary>
public sealed record SpanChange(double OldStart, double OldEnd, double NewStart, double NewEnd);

/// <summary>
/// The deterministic cut guards of autopilot._WorkflowRun that run before review and
/// rendering: words and sentences are kept whole, cuts land on whole frames, and the
/// timeline gets a revision hash.
/// </summary>
public static class SpanGuards
{
    /// <summary>SHA-256 of the spans at 1 µs, the identity of the exact timeline the director reviewed.</summary>
    public static string TimelineRevision(IEnumerable<Interval> spans)
    {
        var rows = spans
            .Where(s => s.End > s.Start)
            .Select(s => (object?)new object?[] { Py.Round(s.Start, 6), Py.Round(s.End, 6) })
            .ToList();
        byte[] encoded = Encoding.ASCII.GetBytes(PyJson.Dumps(rows));
        return Convert.ToHexStringLower(SHA256.HashData(encoded));
    }

    /// <summary>The spans and expansions together, sorted, merged when less than 0.03 s apart.</summary>
    public static List<Interval> ApplyExpansions(IEnumerable<Interval> spans, IEnumerable<Interval> intervals)
    {
        var merged = new List<Interval>();
        foreach (var (start, end) in spans.Concat(intervals).OrderBy(r => r.Start).ThenBy(r => r.End))
        {
            if (end <= start)
            {
                continue;
            }
            if (merged.Count > 0 && start <= merged[^1].End + 0.03)
            {
                merged[^1] = merged[^1] with { End = Py.Max(merged[^1].End, end) };
            }
            else
            {
                merged.Add(new Interval(start, end));
            }
        }
        return merged;
    }

    /// <summary>Each span widened to whole frames (start down, end up), never past the duration when one is given.</summary>
    public static List<Interval> FrameSafeSpans(IEnumerable<Interval> spans, double fps, double duration)
    {
        fps = Py.Max(1.0, fps == 0 ? 30.0 : fps);
        duration = Py.Max(0.0, duration);
        var rows = new List<Interval>();
        foreach (var (rawStart, rawEnd) in spans)
        {
            double start = Py.Max(0.0, Math.Floor((rawStart * fps) + 1e-9) / fps);
            double end = Math.Ceiling((rawEnd * fps) - 1e-9) / fps;
            if (duration != 0)
            {
                end = Py.Min(duration, end);
            }
            if (end > start)
            {
                rows.Add(new Interval(Py.Round(start, 9), Py.Round(end, 9)));
            }
        }
        return ApplyExpansions([], rows);
    }

    /// <summary>
    /// Keeps sentences whole: a sentence at least <paramref name="minKeep"/> kept is completed,
    /// one kept less loses its leftover fragment. Only the ends move; which sentences stay is
    /// the editor's decision.
    /// </summary>
    public static (List<Interval> Spans, SentenceStats Stats) SentenceSafeSpans(
        IEnumerable<Interval> spans,
        IEnumerable<Interval> segments,
        double minKeep = 0.3,
        double duration = 0.0,
        double tolerance = 0.02)
    {
        var rows = spans.Where(s => s.End > s.Start).ToList();
        var sentences = segments.Where(s => s.End - s.Start > 0.05).ToList();
        if (rows.Count == 0 || sentences.Count == 0)
        {
            return (rows, new SentenceStats(0, 0, 0.0, 0.0));
        }

        double Coverage(double start, double end)
        {
            // Overlapping spans must be merged before summing, or the overlap counts twice.
            var parts = new List<Interval>();
            foreach (var (left, right) in rows)
            {
                double lo = Py.Max(start, left);
                double hi = Py.Min(end, right);
                if (hi > lo)
                {
                    parts.Add(new Interval(lo, hi));
                }
            }
            var merged = new List<Interval>();
            foreach (var (lo, hi) in AutoCut.Sorted(parts))
            {
                if (merged.Count > 0 && lo <= merged[^1].End + 0.001)
                {
                    merged[^1] = merged[^1] with { End = Py.Max(merged[^1].End, hi) };
                }
                else
                {
                    merged.Add(new Interval(lo, hi));
                }
            }
            return Sum(merged);
        }

        var expansions = new List<Interval>();
        var drops = new List<Interval>();
        int expanded = 0;
        int dropped = 0;
        foreach (var (start, end) in sentences)
        {
            double kept = Coverage(start, end);
            if (kept <= tolerance || kept >= (end - start) - tolerance)
            {
                continue;
            }
            if (kept / (end - start) >= minKeep)
            {
                expansions.Add(new Interval(start, end));
                expanded++;
            }
            else
            {
                foreach (var (left, right) in rows)
                {
                    double overlap = Py.Min(end, right) - Py.Max(start, left);
                    if (overlap > tolerance)
                    {
                        drops.Add(new Interval(Py.Max(start, left), Py.Min(end, right)));
                    }
                }
                dropped++;
            }
        }

        double before = Sum(rows);
        List<Interval> repaired = ApplyExpansions([], expansions.Concat(rows));
        foreach (var (dropStart, dropEnd) in AutoCut.Sorted(drops))
        {
            var next = new List<Interval>();
            foreach (var (left, right) in repaired)
            {
                if (dropEnd <= left + 1e-6 || dropStart >= right - 1e-6)
                {
                    next.Add(new Interval(left, right));
                    continue;
                }
                if (dropStart > left + 0.05)
                {
                    next.Add(new Interval(left, Py.Min(right, dropStart)));
                }
                if (dropEnd < right - 0.05)
                {
                    next.Add(new Interval(Py.Max(left, dropEnd), right));
                }
            }
            repaired = next;
        }
        double limit = Py.Max(0.0, duration);
        if (limit != 0)
        {
            repaired = repaired
                .Where(r => Py.Min(r.End, limit) > r.Start)
                .Select(r => new Interval(r.Start, Py.Min(r.End, limit)))
                .ToList();
        }
        return (repaired, new SentenceStats(expanded, dropped, before, Sum(repaired)));
    }

    /// <summary>
    /// Pulls cuts that land inside a word onto the inside edge of that word (by
    /// <paramref name="edgeMargin"/>), so no word is cut in half; repeats while cuts still
    /// move, up to <paramref name="maxRounds"/> times. A span that would vanish keeps its original cut.
    /// </summary>
    public static (List<Interval> Spans, List<SpanChange> Changes) WordSafeSpans(
        IEnumerable<Interval> spans,
        IEnumerable<Interval> words,
        double edgeMargin = 0.002,
        double duration = 0.0,
        double tolerance = 0.025,
        int maxRounds = 4)
    {
        var rows = spans.Where(s => s.End > s.Start).Select(s => new[] { s.Start, s.End }).ToList();
        var stamps = AutoCut.Sorted(words.Where(w => w.End > w.Start)).ToList();
        if (rows.Count == 0 || stamps.Count == 0)
        {
            return (rows.Select(r => new Interval(r[0], r[1])).ToList(), new List<SpanChange>());
        }

        double[] leading = stamps.Select(s => s.Start).ToArray();
        double limit = Py.Max(0.0, duration);
        double margin = Py.Max(0.0, edgeMargin);
        double tol = Py.Max(margin, tolerance);
        var originals = rows.Select(r => (Start: r[0], End: r[1])).ToList();

        for (int round = 0; round < Math.Max(1, maxRounds); round++)
        {
            int moved = 0;
            for (int index = 0; index < rows.Count; index++)
            {
                double[] row = rows[index];

                // A start inside a word (cutting off more than the tolerance) goes to that word's start.
                double? best = null;
                for (int k = BisectLeft(leading, row[0]) - 1; k >= 0; k--)
                {
                    var (wordStart, wordEnd) = stamps[k];
                    if (row[0] - wordStart > 5.0)
                    {
                        break;
                    }
                    if (row[0] - wordStart > tol && wordEnd - row[0] > margin)
                    {
                        best = best is double b ? Py.Min(b, wordStart) : wordStart;
                    }
                }
                if (best is double bestStart)
                {
                    row[0] = Py.Max(0.0, bestStart + margin);
                    moved++;
                }

                // An end inside a word goes to that word's end; of overlapping words, the latest.
                double? last = null;
                for (int k = BisectLeft(leading, row[1]) - 1; k >= 0; k--)
                {
                    var (wordStart, wordEnd) = stamps[k];
                    if (row[1] - wordStart > 5.0)
                    {
                        break;
                    }
                    if (row[1] - wordStart > margin && wordEnd - row[1] > tol)
                    {
                        last = last is double l ? Py.Max(l, wordEnd) : wordEnd;
                    }
                }
                if (last is double lastEnd)
                {
                    double candidate = lastEnd - margin;
                    if (limit != 0)
                    {
                        candidate = Py.Min(limit, candidate);
                    }
                    if (candidate > row[0])
                    {
                        row[1] = candidate;
                        moved++;
                    }
                    else
                    {
                        // The whole span lies inside a word: give up on this adjustment.
                        row[0] = originals[index].Start;
                        row[1] = originals[index].End;
                    }
                }
            }
            if (moved == 0)
            {
                break;
            }
        }

        List<Interval> merged = ApplyExpansions([], rows.Select(r => new Interval(r[0], r[1])));
        var changes = new List<SpanChange>();
        for (int i = 0; i < rows.Count; i++)
        {
            var (oldStart, oldEnd) = originals[i];
            if (Math.Abs(rows[i][0] - oldStart) > 1e-6 || Math.Abs(rows[i][1] - oldEnd) > 1e-6)
            {
                changes.Add(new SpanChange(oldStart, oldEnd, rows[i][0], rows[i][1]));
            }
        }
        return (merged, changes);
    }

    /// <summary>
    /// Picture boundaries near the cuts (visual_boundaries): the strongest motion change within
    /// 0.65 s of each cut, plus the starts and ends of activity runs; one per (time to 1 ms, kind).
    /// </summary>
    public static List<VisualBoundary> VisualBoundaries(
        IReadOnlyList<double?> times,
        IReadOnlyList<double?> diffs,
        IEnumerable<IReadOnlyList<double>> runs,
        IEnumerable<Interval> spans)
    {
        var pairs = new List<(double Time, double Value)>();
        for (int i = 0; i < Math.Min(times.Count, diffs.Count); i++)
        {
            if (times[i] is double time && diffs[i] is double diff)
            {
                pairs.Add((time, Py.Max(0.0, diff)));
            }
        }
        double maxDiff = 1.0;
        if (pairs.Count > 0)
        {
            maxDiff = pairs[0].Value;
            foreach (var pair in pairs.Skip(1))
            {
                maxDiff = Py.Max(maxDiff, pair.Value);
            }
            if (maxDiff == 0)
            {
                maxDiff = 1.0;
            }
        }

        var rows = new List<VisualBoundary>();
        foreach (var (start, end) in spans)
        {
            foreach (double probe in new[] { start, end })
            {
                var nearby = pairs.Where(p => Math.Abs(p.Time - probe) <= 0.65).ToList();
                if (nearby.Count == 0)
                {
                    continue;
                }
                var (time, value) = nearby[0];
                foreach (var candidate in nearby.Skip(1))
                {
                    // max by (value, -distance): replaced only by a strictly larger key.
                    bool larger = candidate.Value != value
                        ? candidate.Value > value
                        : -Math.Abs(candidate.Time - probe) > -Math.Abs(time - probe);
                    if (larger)
                    {
                        (time, value) = candidate;
                    }
                }
                rows.Add(new VisualBoundary(time, Py.Min(1.0, 0.45 + (0.55 * value / maxDiff)), "motion_change"));
            }
        }
        foreach (IReadOnlyList<double> run in runs)
        {
            if (run.Count >= 2)
            {
                rows.Add(new VisualBoundary(run[0], 0.72, "activity_run_start"));
                rows.Add(new VisualBoundary(run[1], 0.72, "activity_run_end"));
            }
        }

        var unique = new Dictionary<(double, string), VisualBoundary>();
        foreach (VisualBoundary row in rows)
        {
            var key = (Py.Round(row.Time, 3), row.Kind);
            if (!unique.TryGetValue(key, out VisualBoundary? existing) || row.Confidence > existing.Confidence)
            {
                unique[key] = row;
            }
        }
        return unique
            .OrderBy(entry => entry.Key.Item1)
            .ThenBy(entry => entry.Key.Item2, StringComparer.Ordinal)
            .Select(entry => entry.Value)
            .ToList();
    }

    /// <summary>bisect.bisect_left: the first position whose value is not below x.</summary>
    private static int BisectLeft(double[] sorted, double x)
    {
        int lo = 0;
        int hi = sorted.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (sorted[mid] < x)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    /// <summary>Python's sum() of span lengths, left to right.</summary>
    private static double Sum(IEnumerable<Interval> spans)
    {
        double total = 0;
        foreach (var (start, end) in spans)
        {
            total += end - start;
        }
        return total;
    }
}
