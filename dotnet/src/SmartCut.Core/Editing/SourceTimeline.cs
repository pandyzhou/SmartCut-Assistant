using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SmartCut.Core.Editing;

/// <summary>
/// One event of the source timeline: a U (speech) interval with its transcript, or a G
/// interval in which no speech was detected (which is not the same as silence).
/// </summary>
public sealed class SourceEvent
{
    public required string EventId { get; init; }

    /// <summary>"speech" or "gap".</summary>
    public required string Kind { get; init; }

    public int Chapter { get; init; }
    public double Start { get; init; }
    public double End { get; init; }
    public double Duration { get; init; }

    /// <summary>The position of the sentence in the transcript as it was given; null for a gap.</summary>
    public int? SourceIndex { get; init; }

    public string Text { get; init; } = "";

    /// <summary>The listening label of the event; the writer replaces it with its own evidence line.</summary>
    public string Audio { get; set; } = "";

    public double PrevGap { get; init; }
    public double PrevOverlap { get; init; }
    public double NextGap { get; init; }
    public double NextOverlap { get; init; }
    public double SafeAfter { get; init; }

    public bool IsSpeech => Kind == "speech";

    /// <summary>The event as the dict source_timeline.build_events returns.</summary>
    public Dictionary<string, object?> ToPython() => new()
    {
        ["schema"] = SourceTimeline.Schema,
        ["coordinate_space"] = "source",
        ["event_id"] = EventId,
        ["kind"] = Kind,
        ["chapter"] = (long)Chapter,
        ["start"] = Start,
        ["end"] = End,
        ["a"] = Start,
        ["b"] = End,
        ["duration"] = Duration,
        ["source_index"] = SourceIndex is int index ? (long)index : null,
        ["source_pos"] = SourceIndex is int pos ? (long)pos : null,
        ["text"] = Text,
        ["audio"] = Audio,
        ["prev_gap"] = PrevGap,
        ["prev_overlap"] = PrevOverlap,
        ["next_gap"] = NextGap,
        ["next_overlap"] = NextOverlap,
        ["safe_after"] = SafeAfter,
    };
}

/// <summary>
/// source_timeline: the one source-coordinate chronology the model-facing roles reason about.
/// Speech rows and the ranges no speech covers become U and G events with stable IDs, given
/// only after sorting by time, so a model never depends on the order of the transcript array.
/// </summary>
public static class SourceTimeline
{
    public const string Schema = "smartcut.source-events.v1";
    private const double Epsilon = 1e-6;

    /// <summary>_number: float(value), the default where that fails or is not finite.</summary>
    private static double Number(object? value, double fallback = 0.0) =>
        PyObj.Float(value) is double number && double.IsFinite(number) ? number : fallback;

    private sealed record Row(int SourceIndex, double Start, double End, string Text);

    private static List<Row> NormaliseSegments(object? segments)
    {
        var rows = new List<Row>();
        int sourceIndex = -1;
        foreach (object? raw in PyObj.Items(segments))
        {
            sourceIndex++;
            object? start, end, text;
            if (raw is Dictionary<string, object?> map)
            {
                start = map.TryGetValue("start", out object? s) ? s : map.TryGetValue("a", out object? a) ? a : 0.0;
                end = map.TryGetValue("end", out object? e) ? e : map.TryGetValue("b", out object? b) ? b : start;
                text = map.TryGetValue("text", out object? t) ? t : map.TryGetValue("word", out object? w) ? w : "";
            }
            else if (raw is IReadOnlyList<object?> items && items.Count >= 2)
            {
                start = items[0];
                end = items[1];
                text = items.Count > 2 ? items[2] : "";
            }
            else
            {
                continue;
            }
            double from = Number(start), to = Number(end);
            if (to < from)
            {
                (from, to) = (to, from);
            }
            rows.Add(new Row(sourceIndex, Py.Max(0.0, from), Py.Max(0.0, to), PyObj.Truthy(text) ? PyObj.Str(text) : ""));
        }
        return rows.OrderBy(r => r.Start).ThenBy(r => r.End).ThenBy(r => r.SourceIndex).ToList();
    }

    private static List<(double Start, double End)> NormaliseChapters(object? chapters, double timelineStart, double timelineEnd)
    {
        var rows = new List<(double Start, double End)>();
        foreach (object? raw in PyObj.Items(chapters))
        {
            if (raw is not IReadOnlyList<object?> items || items.Count < 2)
            {
                continue;
            }
            double start = Number(items[0]), end = Number(items[1]);
            if (end < start)
            {
                (start, end) = (end, start);
            }
            start = Py.Max(timelineStart, Py.Min(timelineEnd, start));
            end = Py.Max(start, Py.Min(timelineEnd, end));
            if (end - start > Epsilon)
            {
                rows.Add((start, end));
            }
        }
        rows = rows.OrderBy(r => r.Start).ThenBy(r => r.End).ToList();
        if (rows.Count == 0 && timelineEnd > timelineStart)
        {
            rows.Add((timelineStart, timelineEnd));
        }
        return rows;
    }

    private static int ChapterAt(double seconds, List<(double Start, double End)> chapters)
    {
        if (chapters.Count == 0)
        {
            return 1;
        }
        for (int index = 1; index <= chapters.Count; index++)
        {
            (double start, double end) = chapters[index - 1];
            if ((start <= seconds && seconds < end) || (index == chapters.Count && Math.Abs(seconds - end) <= Epsilon))
            {
                return index;
            }
        }
        return seconds < chapters[0].Start ? 1 : chapters.Count;
    }

    /// <summary>
    /// build_events: the events in time order. <paramref name="segments"/> are transcript rows
    /// ([start, end, text] or dicts), <paramref name="audioTags"/> is indexed like the transcript.
    /// Rows that have no two time values are skipped but still count for the source index.
    /// </summary>
    public static List<SourceEvent> BuildEvents(object? segments, object? duration = null, object? chapters = null,
        object? audioTags = null, object? minGap = null)
    {
        List<Row> speech = NormaliseSegments(segments);
        double durationValue = Number(duration, -1.0);
        double inferredEnd = speech.Count > 0 ? speech.Max(r => r.End) : 0.0;
        const double timelineStart = 0.0;
        double timelineEnd = Py.Max(inferredEnd, durationValue >= 0 ? durationValue : 0.0);
        List<(double Start, double End)> chapterRows = NormaliseChapters(chapters, timelineStart, timelineEnd);
        IReadOnlyList<object?> tags = PyObj.Items(audioTags);

        // Overlap clusters: only a row that reaches the end of its cluster owns a safe gap after it.
        var clusters = new List<(double Start, double End, List<int> Members)>();
        for (int position = 0; position < speech.Count; position++)
        {
            Row row = speech[position];
            if (clusters.Count > 0 && row.Start <= clusters[^1].End + Epsilon)
            {
                var last = clusters[^1];
                last.Members.Add(position);
                clusters[^1] = (last.Start, Py.Max(last.End, row.End), last.Members);
            }
            else
            {
                clusters.Add((row.Start, row.End, [position]));
            }
        }
        var safeAfter = new Dictionary<int, double>();
        for (int c = 0; c < clusters.Count; c++)
        {
            double nextStart = c + 1 < clusters.Count ? clusters[c + 1].Start : timelineEnd;
            foreach (int member in clusters[c].Members)
            {
                Row row = speech[member];
                safeAfter[member] = row.End >= clusters[c].End - Epsilon ? Py.Max(0.0, nextStart - row.End) : 0.0;
            }
        }

        var events = new List<SourceEvent>();
        double previousFrontier = timelineStart;
        for (int position = 0; position < speech.Count; position++)
        {
            Row row = speech[position];
            double nextStart = position + 1 < speech.Count ? speech[position + 1].Start : timelineEnd;
            double before = row.Start - previousFrontier;
            double after = nextStart - row.End;
            object? tag = row.SourceIndex < tags.Count ? tags[row.SourceIndex] : null;
            events.Add(new SourceEvent
            {
                EventId = "U" + (position + 1).ToString("0000", CultureInfo.InvariantCulture),
                Kind = "speech",
                Chapter = ChapterAt(row.Start, chapterRows),
                Start = row.Start,
                End = row.End,
                Duration = Py.Max(0.0, row.End - row.Start),
                SourceIndex = row.SourceIndex,
                Text = row.Text,
                Audio = PyObj.Truthy(tag) ? PyObj.Str(tag) : "",
                PrevGap = Py.Max(0.0, before),
                PrevOverlap = Py.Max(0.0, -before),
                NextGap = Py.Max(0.0, after),
                NextOverlap = Py.Max(0.0, -after),
                SafeAfter = safeAfter.TryGetValue(position, out double safe) ? safe : Py.Max(0.0, after),
            });
            previousFrontier = Py.Max(previousFrontier, row.End);
        }

        // A range without transcript is part of the chronology, but it is not called silence:
        // game sound, music or an effect may still be there.
        var merged = new List<(double Start, double End)>();
        foreach (Row row in speech)
        {
            if (!(row.End > row.Start))
            {
                continue;
            }
            if (merged.Count > 0 && row.Start <= merged[^1].End + Epsilon)
            {
                merged[^1] = (merged[^1].Start, Py.Max(merged[^1].End, row.End));
            }
            else
            {
                merged.Add((row.Start, row.End));
            }
        }
        var uncovered = new List<(double Start, double End)>();
        double cursor = timelineStart;
        double threshold = Py.Max(0.0, Number(minGap ?? 0.35));
        foreach ((double start, double end) in merged)
        {
            if (start - cursor >= threshold)
            {
                uncovered.Add((cursor, start));
            }
            cursor = Py.Max(cursor, end);
        }
        if (timelineEnd - cursor >= threshold)
        {
            uncovered.Add((cursor, timelineEnd));
        }
        for (int position = 1; position <= uncovered.Count; position++)
        {
            (double start, double end) = uncovered[position - 1];
            events.Add(new SourceEvent
            {
                EventId = "G" + position.ToString("0000", CultureInfo.InvariantCulture),
                Kind = "gap",
                Chapter = ChapterAt(start, chapterRows),
                Start = start,
                End = end,
                Duration = Py.Max(0.0, end - start),
                SourceIndex = null,
                Text = "",
                Audio = "未检测到台词；不等于静音",
                SafeAfter = Py.Max(0.0, end - start),
            });
        }
        return events
            .OrderBy(e => e.Start)
            .ThenBy(e => e.IsSpeech ? 1 : 0)
            .ThenBy(e => e.End)
            .ThenBy(e => e.EventId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>_normalise_text: NFKC, then whitespace runs as single spaces.</summary>
    private static string NormaliseText(string value) =>
        string.Join(" ", PyText.SplitWhitespace(value.Normalize(NormalizationForm.FormKC)));

    /// <summary>
    /// revision: the identity of the exact timeline a model saw. Times at 1 µs, and the text and
    /// listening label of every event, so a correction at the same timestamps still changes it.
    /// </summary>
    public static string Revision(IEnumerable<SourceEvent> events)
    {
        var payload = events.Select(e => (object?)new Dictionary<string, object?>
        {
            ["id"] = e.EventId,
            ["kind"] = e.Kind,
            ["start"] = Py.Round(e.Start, 6),
            ["end"] = Py.Round(e.End, 6),
            ["source_index"] = e.SourceIndex is int index ? (long)index : null,
            ["text"] = NormaliseText(e.Text),
            ["audio"] = NormaliseText(e.Audio),
        }).ToList();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PyJson.DumpsCanonical(payload))));
    }
}
