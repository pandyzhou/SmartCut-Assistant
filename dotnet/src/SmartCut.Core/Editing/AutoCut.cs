namespace SmartCut.Core.Editing;

/// <summary>Span arithmetic from autocut.py, on source-time seconds.</summary>
public static class AutoCut
{
    /// <summary>
    /// autocut._merge: spans sorted, empty ones dropped, spans at most <paramref name="gap"/>
    /// seconds apart joined.
    /// </summary>
    public static List<Interval> Merge(IEnumerable<Interval> spans, double gap = 0.05)
    {
        var merged = new List<Interval>();
        foreach (var (a, b) in Sorted(spans))
        {
            if (b - a <= 0)
            {
                continue;
            }
            if (merged.Count > 0 && a - merged[^1].End <= gap)
            {
                merged[^1] = merged[^1] with { End = Py.Max(merged[^1].End, b) };
            }
            else
            {
                merged.Add(new Interval(a, b));
            }
        }
        return merged;
    }

    /// <summary>
    /// autocut.subtract: the kept segments with <paramref name="remove"/> cut out. Pieces shorter
    /// than 0.3 s are dropped and times rounded to 0.01 s; with nothing to remove the segments
    /// come back untouched.
    /// </summary>
    public static List<Interval> Subtract(IEnumerable<Interval> segments, IReadOnlyCollection<Interval> remove)
    {
        if (remove.Count == 0)
        {
            return segments.ToList();
        }
        var output = new List<Interval>();
        foreach (var (a, b) in segments)
        {
            var current = new List<Interval> { new(a, b) };
            foreach (var (x, y) in remove)
            {
                var next = new List<Interval>();
                foreach (var (c, d) in current)
                {
                    if (y <= c || x >= d)
                    {
                        next.Add(new Interval(c, d));
                        continue;
                    }
                    if (c < x)
                    {
                        next.Add(new Interval(c, x));
                    }
                    if (y < d)
                    {
                        next.Add(new Interval(y, d));
                    }
                }
                current = next;
            }
            output.AddRange(current
                .Where(s => s.End - s.Start >= 0.3)
                .Select(s => new Interval(Py.Round(s.Start, 2), Py.Round(s.End, 2))));
        }
        return output;
    }

    /// <summary>autocut.intersect: overlaps of at least 0.3 s, sorted, joined when at most 0.5 s apart.</summary>
    public static List<Interval> Intersect(IEnumerable<Interval> segments, IReadOnlyCollection<Interval> keep)
    {
        var overlaps = new List<Interval>();
        foreach (var (a, b) in segments)
        {
            foreach (var (ka, kb) in keep)
            {
                double lo = Py.Max(a, ka);
                double hi = Py.Min(b, kb);
                if (hi - lo >= 0.3)
                {
                    overlaps.Add(new Interval(lo, hi));
                }
            }
        }
        var merged = new List<Interval>();
        foreach (var (a, b) in Sorted(overlaps))
        {
            if (merged.Count > 0 && a - merged[^1].End <= 0.5)
            {
                merged[^1] = merged[^1] with { End = Py.Max(merged[^1].End, b) };
            }
            else
            {
                merged.Add(new Interval(a, b));
            }
        }
        return merged;
    }

    /// <summary>autocut.keep_segments: what is left of 0..duration once the cuts are removed, ignoring slivers under 0.05 s.</summary>
    public static List<Interval> KeepSegments(IEnumerable<Interval> cuts, double duration)
    {
        var segments = new List<Interval>();
        double cursor = 0.0;
        foreach (var cut in Sorted(cuts))
        {
            double a = Py.Max(0.0, cut.Start);
            double b = Py.Min(duration, cut.End);
            if (a - cursor >= 0.05)
            {
                segments.Add(new Interval(cursor, a));
            }
            cursor = Py.Max(cursor, b);
        }
        if (duration - cursor >= 0.05)
        {
            segments.Add(new Interval(cursor, duration));
        }
        return segments;
    }

    /// <summary>Python's sorted() on (start, end) pairs: by start, then end.</summary>
    internal static IEnumerable<Interval> Sorted(IEnumerable<Interval> spans) =>
        spans.OrderBy(s => s.Start).ThenBy(s => s.End);
}
