using SmartCut.Core.Editing;

namespace SmartCut.Core.Subtitles;

/// <summary>
/// audiofeat_bounds.refine_caption_segments: move each caption's start and end to the local
/// waveform onset/offset around its first and last word (at most 0.25 s), never across a word
/// timestamp and never adding overlap; anything doubtful keeps the ASR time.
/// </summary>
public static class CaptionBounds
{
    private const double Search = 0.25, MaxShift = 0.25, WordGuard = 0.005, Preroll = 0.04, Postroll = 0.06;

    private static List<long> TrackIds(object? value)
    {
        var result = new List<long>();
        IEnumerable<object?> items = value is List<object?> list ? list : [value];
        foreach (object? item in items)
        {
            if (item is bool || PyObj.Float(item) is not double d || item is string s && !long.TryParse(s.Trim(), out _))
            {
                continue;
            }
            long track = (long)Math.Truncate(d);
            if (track >= 0 && !result.Contains(track))
            {
                result.Add(track);
            }
        }
        return value is List<object?> ? result : result.Take(1).ToList();
    }

    private static List<(double Start, double End)> WordBounds(object? row)
    {
        var words = new List<(double, double)>();
        if (row is not Dictionary<string, object?> map)
        {
            return words;
        }
        foreach (Dictionary<string, object?> word in PyObj.Items(map.GetValueOrDefault("words")).OfType<Dictionary<string, object?>>())
        {
            if (PyObj.Float(word.GetValueOrDefault("start")) is double start && double.IsFinite(start)
                && PyObj.Float(word.GetValueOrDefault("end")) is double end && double.IsFinite(end) && end >= start)
            {
                words.Add((start, end));
            }
        }
        return words.OrderBy(w => w.Item1).ThenBy(w => w.Item2).ToList();
    }

    private static List<ActivityInterval> LocalActivity(float[] audio, double start, double end, int sr)
    {
        int first = Math.Max(0, (int)Math.Floor(start * sr));
        int last = Math.Min(audio.Length, (int)Math.Ceiling(end * sr));
        if (last <= first)
        {
            return [];
        }
        try
        {
            double offset = first / (double)sr;
            return BoundaryRefiner.DetectActivityIntervals(audio.AsSpan(first, last - first), sr, track: "selected", kind: "speech")
                .Select(r => r with { Start = r.Start + offset, End = r.End + offset }).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static ActivityInterval? ForAnchor(List<ActivityInterval> rows, double anchorStart, double anchorEnd, bool start, double windowEdge)
    {
        var candidates = rows.Where(r => r.End >= anchorStart - 0.08 && r.Start <= anchorEnd + 0.08).ToList();
        if (candidates.Count == 0)
        {
            return null;
        }
        ActivityInterval chosen = candidates.OrderBy(r => Math.Abs((start ? r.Start : r.End) - (start ? anchorStart : anchorEnd)))
            .ThenBy(r => -r.Confidence).First();
        return Math.Abs((start ? chosen.Start : chosen.End) - windowEdge) <= 0.025 ? null : chosen;
    }

    public static List<(double Start, double End)> Refine(float[]? audio, IReadOnlyList<Caption> segments, IReadOnlyList<object?>? evidence,
        object? sourceAudioTrack, int sr = 16000)
    {
        var raw = new List<double[]>();
        foreach (Caption segment in segments)
        {
            if (!double.IsFinite(segment.Start) || !double.IsFinite(segment.End) || segment.End <= segment.Start)
            {
                return [];
            }
            raw.Add([segment.Start, segment.End]);
        }
        if (raw.Count == 0 || audio is null || audio.Length == 0 || raw.Count != (evidence?.Count ?? 0))
        {
            return raw.Select(r => (r[0], r[1])).ToList();
        }
        var selected = TrackIds(sourceAudioTrack).ToHashSet();
        double duration = audio.Length / (double)sr;
        var refined = raw.Select(r => (double[])r.Clone()).ToList();
        for (int index = 0; index < raw.Count; index++)
        {
            if (evidence![index] is not Dictionary<string, object?> row)
            {
                continue;
            }
            object? tracksValue = PyObj.Truthy(row.GetValueOrDefault("source_audio_tracks")) ? row["source_audio_tracks"] : row.GetValueOrDefault("source_audio_track");
            var rowTracks = TrackIds(tracksValue).ToHashSet();
            if (selected.Count > 0 && rowTracks.Count > 0 && !selected.Overlaps(rowTracks))
            {
                continue;
            }
            List<(double Start, double End)> words = WordBounds(row);
            if (words.Count == 0)
            {
                continue;
            }
            double start = raw[index][0], end = raw[index][1];
            var firstWord = words[0];
            var lastWord = words[^1];
            double startLo = Py.Max(0.0, start - Search), startHi = Py.Min(duration, start + Search);
            ActivityInterval? onset = ForAnchor(LocalActivity(audio, startLo, startHi, sr), firstWord.Start, firstWord.End, true, startLo);
            double newStart = start;
            if (onset is not null)
            {
                double candidate = Py.Max(0.0, onset.Start - Preroll);
                candidate = Py.Min(candidate, firstWord.Start - WordGuard);
                if (Math.Abs(candidate - start) <= MaxShift + 1e-9)
                {
                    newStart = candidate;
                }
            }
            double endLo = Py.Max(0.0, end - Search), endHi = Py.Min(duration, end + Search);
            ActivityInterval? offset = ForAnchor(LocalActivity(audio, endLo, endHi, sr), lastWord.Start, lastWord.End, false, endHi);
            double newEnd = end;
            if (offset is not null)
            {
                double candidate = Py.Min(duration, offset.End + Postroll);
                candidate = Py.Max(candidate, lastWord.End + WordGuard);
                if (Math.Abs(candidate - end) <= MaxShift + 1e-9)
                {
                    newEnd = candidate;
                }
            }
            if (newEnd <= newStart || newStart > firstWord.Start - WordGuard + 1e-9 || newEnd < lastWord.End + WordGuard - 1e-9)
            {
                continue;
            }
            refined[index] = [newStart, newEnd];
        }
        for (int index = 0; index + 1 < refined.Count; index++)
        {
            double originalOverlap = Py.Max(0.0, raw[index][1] - raw[index + 1][0]);
            double refinedOverlap = Py.Max(0.0, refined[index][1] - refined[index + 1][0]);
            if (refinedOverlap > originalOverlap + 1e-9)
            {
                refined[index][1] = raw[index][1];
                refined[index + 1][0] = raw[index + 1][0];
            }
        }
        var output = new List<(double, double)>();
        for (int index = 0; index < raw.Count; index++)
        {
            double[] baseRow = raw[index], current = refined[index];
            List<(double Start, double End)> words = WordBounds(evidence![index]);
            if (words.Count == 0 || current[1] <= current[0] || Math.Abs(current[0] - baseRow[0]) > MaxShift + 1e-9
                || Math.Abs(current[1] - baseRow[1]) > MaxShift + 1e-9 || current[0] > words[0].Start - WordGuard + 1e-9
                || current[1] < words[^1].End + WordGuard - 1e-9)
            {
                current = baseRow;
            }
            output.Add((Py.Round(current[0], 6), Py.Round(current[1], 6)));
        }
        return output;
    }
}
