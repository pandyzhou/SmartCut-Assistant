using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Asr;
using SmartCut.Core.Editing;

namespace SmartCut.Pipeline;

/// <summary>A transcript word as _WorkflowRun.words lays it out for the boundary work.</summary>
public sealed record IndexWord(string Id, double Start, double End, string Text, double? Confidence, string? Track)
{
    public Interval Span => new(Start, End);

    public BoundaryWord ToBoundaryWord() => new(Start, End, Text, Confidence, Track, Required: true);
}

/// <summary>
/// A material index (smartcut.material-index, written by index.py or the C# analyzer) with
/// the readers the editing stages use, each reading the fields the way the Python helper does.
/// </summary>
public sealed class IndexData(Dictionary<string, object?> data)
{
    public Dictionary<string, object?> Data { get; } = data;

    /// <summary>autocut.load_index's file: index.json in the folder.</summary>
    public static IndexData Load(string indexDir)
    {
        string path = Path.Combine(indexDir, "index.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
        return new IndexData(PyObj.FromJson(doc.RootElement) as Dictionary<string, object?>
            ?? throw new InvalidDataException("索引不是 JSON 对象：" + path));
    }

    public object? this[string key] => Data.GetValueOrDefault(key);

    public string Source => PyObj.Str(Data.GetValueOrDefault("source") ?? "");

    /// <summary>float(data["duration"]).</summary>
    public double Duration => PyObj.Float(Data.GetValueOrDefault("duration")) ?? 0.0;

    /// <summary>float(data.get("duration_exact") or data.get("duration") or 0.0): the clamp every boundary stage uses.</summary>
    public double Limit => FirstTruthyNumber("duration_exact", "duration") ?? 0.0;

    /// <summary>float(data.get("fps") or 30.0).</summary>
    public double Fps => FirstTruthyNumber("fps") ?? 30.0;

    public int Width => (int)(PyObj.Float(Data.GetValueOrDefault("width")) ?? 0);

    public int Height => (int)(PyObj.Float(Data.GetValueOrDefault("height")) ?? 0);

    public IReadOnlyList<object?> AudioStreams => PyObj.Items(Data.GetValueOrDefault("audio_streams"));

    public Dictionary<string, object?>? TrackKinds => Data.GetValueOrDefault("track_kinds") as Dictionary<string, object?>;

    /// <summary>The (start, end, text) rows of data["segments"] that have three items and numeric times.</summary>
    public List<(double Start, double End, string Text)> Segments()
    {
        var rows = new List<(double, double, string)>();
        foreach (object? row in PyObj.Items(Data.GetValueOrDefault("segments")))
        {
            if (row is List<object?> items && items.Count >= 3 && PyObj.Float(items[0]) is double a && PyObj.Float(items[1]) is double b)
            {
                rows.Add((a, b, PyObj.Str(items[2] ?? "")));
            }
        }
        return rows;
    }

    /// <summary>The segments as the span guards read them: float(seg[0]), float(seg[1]) of every row with two numbers.</summary>
    public List<Interval> SegmentIntervals()
    {
        var rows = new List<Interval>();
        foreach (object? row in PyObj.Items(Data.GetValueOrDefault("segments")))
        {
            if (row is List<object?> items && items.Count >= 2 && PyObj.Float(items[0]) is double a && PyObj.Float(items[1]) is double b)
            {
                rows.Add(new Interval(a, b));
            }
        }
        return rows;
    }

    public bool HasSegments => PyObj.Truthy(Data.GetValueOrDefault("segments"));

    /// <summary>confirmed_no_dialogue: ASR really ran and heard nothing transcribable.</summary>
    public bool ConfirmedNoDialogue =>
        Data.GetValueOrDefault("asr_requested") is true
        && Data.GetValueOrDefault("has_speech") is false
        && !HasSegments;

    /// <summary>index.get_segment_evidence: the stored evidence aligned to the sentences, or conservative rows built from them.</summary>
    public List<Dictionary<string, object?>> SegmentEvidence()
    {
        var segments = PyObj.Items(Data.GetValueOrDefault("segments"));
        IReadOnlyList<long> source = SmartCut.Core.Asr.SegmentEvidence.AudioTrackIds(Data.GetValueOrDefault("audio_stream_used"));
        var tuples = new List<(double, double, string)>();
        if (Data.GetValueOrDefault("segment_evidence") is List<object?> { Count: > 0 } raw)
        {
            var rows = new List<Dictionary<string, object?>>();
            for (int order = 0; order < raw.Count; order++)
            {
                if (raw[order] is not Dictionary<string, object?> row)
                {
                    continue;
                }
                rows.Add(row);
                if (PyObj.Float(row.GetValueOrDefault("start")) is double a && PyObj.Float(row.GetValueOrDefault("end")) is double b
                    && row.ContainsKey("start") && row.ContainsKey("end"))
                {
                    object? text = row.GetValueOrDefault("text");
                    tuples.Add((a, b, PyObj.Truthy(text) ? PyObj.Str(text) : ""));
                }
                else if (order < segments.Count && segments[order] is List<object?> { Count: >= 3 } seg
                         && PyObj.Float(seg[0]) is double sa && PyObj.Float(seg[1]) is double sb)
                {
                    tuples.Add((sa, sb, PyObj.Str(seg[2] ?? "")));
                }
            }
            return SmartCut.Core.Asr.SegmentEvidence.Align(tuples, raw.OfType<Dictionary<string, object?>>(), source);
        }
        foreach (var (a, b, text) in Segments())
        {
            tuples.Add((a, b, text));
        }
        return SmartCut.Core.Asr.SegmentEvidence.Align(tuples, [], source);
    }

    /// <summary>_WorkflowRun.words: every timed word of the evidence, with its id and source track, sorted by (start, end, id).</summary>
    public List<IndexWord> Words()
    {
        var words = new List<IndexWord>();
        foreach (Dictionary<string, object?> segment in SegmentEvidence())
        {
            object? segmentId = segment.GetValueOrDefault("segment_id");
            string id = PyObj.Truthy(segmentId) ? PyObj.Str(segmentId) : "segment";
            IReadOnlyList<object?> tracks = PyObj.Truthy(segment.GetValueOrDefault("source_audio_tracks"))
                ? PyObj.Items(segment["source_audio_tracks"])
                : [];
            int order = 0;
            foreach (object? item in PyObj.Items(segment.GetValueOrDefault("words")))
            {
                order++;
                if (item is not Dictionary<string, object?> word
                    || !word.ContainsKey("start") || !word.ContainsKey("end")
                    || PyObj.Float(word["start"]) is not double start || PyObj.Float(word["end"]) is not double end
                    || end <= start)
                {
                    continue;
                }
                object? text = word.TryGetValue("text", out object? t) ? t : word.GetValueOrDefault("word", "");
                double? confidence = word.TryGetValue("confidence", out object? c) ? PyObj.Float(c)
                    : word.TryGetValue("probability", out object? p) ? PyObj.Float(p)
                    : word.TryGetValue("prob", out object? q) ? PyObj.Float(q)
                    : null;
                object? track = word.GetValueOrDefault("track");
                string? trackName = PyObj.Truthy(track) ? PyObj.Str(track)
                    : tracks.Count == 1 && PyObj.Truthy(tracks[0]) ? PyObj.Str(tracks[0])
                    : null;
                words.Add(new IndexWord($"{id}.w{order:0000}", start, end, PyObj.Str(text ?? ""), confidence, trackName));
            }
        }
        return words
            .OrderBy(w => w.Start)
            .ThenBy(w => w.End)
            .ThenBy(w => w.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// selected_tracks: the tracks asked for, or every audio stream (else audio_stream_used),
    /// kept when they exist, once each; [0] when the material has audio but nothing usable.
    /// </summary>
    public List<int> SelectedTracks(IReadOnlyList<int>? requested, Func<IReadOnlyList<int>>? autoTracks = null)
    {
        IReadOnlyList<object?> raw;
        if (requested is not null)
        {
            raw = requested.Select(t => (object?)(long)t).ToList();
        }
        else
        {
            raw = AudioStreams.Select((stream, index) =>
                stream is Dictionary<string, object?> row && row.TryGetValue("ordinal", out object? ordinal) ? ordinal : (object?)(long)index).ToList();
            if (raw.Count == 0)
            {
                object? used = Data.GetValueOrDefault("audio_stream_used");
                raw = used switch
                {
                    long or int => [used],
                    List<object?> list => list,
                    _ => [],
                };
            }
        }
        if (raw.Count == 0)
        {
            raw = (autoTracks?.Invoke() ?? [0]).Select(t => (object?)(long)t).ToList();
        }
        int count = AudioStreams.Count;
        var result = new List<int>();
        foreach (object? value in raw)
        {
            long? track = value switch
            {
                bool b => b ? 1 : 0,
                long l => l,
                int i => i,
                double d when double.IsFinite(d) => (long)Math.Truncate(d),
                string s when Py.TryParseInt(s, out long parsed) => parsed,
                _ => null,
            };
            if (track is not long t || t < 0 || (count > 0 && t >= count) || result.Contains((int)t))
            {
                continue;
            }
            result.Add((int)t);
        }
        if (result.Count > 0)
        {
            return result;
        }
        return AudioStreams.Count > 0 ? [0] : [];
    }

    /// <summary>speech_tracks: the selected tracks the transcript came from, in evidence order; else the first selected one.</summary>
    public List<int> SpeechTracks(IReadOnlyList<int> selected)
    {
        var found = new List<int>();
        foreach (Dictionary<string, object?> segment in SegmentEvidence())
        {
            foreach (object? value in PyObj.Items(segment.GetValueOrDefault("source_audio_tracks")))
            {
                long? track = value switch
                {
                    bool b => b ? 1 : 0,
                    long l => l,
                    int i => i,
                    double d when double.IsFinite(d) => (long)Math.Truncate(d),
                    string s when Py.TryParseInt(s, out long parsed) => parsed,
                    _ => null,
                };
                if (track is long t && selected.Contains((int)t) && !found.Contains((int)t))
                {
                    found.Add((int)t);
                }
            }
        }
        return found.Count > 0 ? found : selected.Take(1).ToList();
    }

    /// <summary>analysis.runs: the speech runs the transition judge's _voice_near reads (rows with two numbers).</summary>
    public List<Interval> SpeechRuns()
    {
        var analysis = Data.GetValueOrDefault("analysis") as Dictionary<string, object?>;
        var runs = new List<Interval>();
        foreach (object? run in PyObj.Items(analysis?.GetValueOrDefault("runs")))
        {
            if (run is List<object?> { Count: 2 } items && PyObj.Float(items[0]) is double a && PyObj.Float(items[1]) is double b)
            {
                runs.Add(new Interval(a, b));
            }
        }
        return runs;
    }

    /// <summary>Every word of data["segment_evidence"] with numeric times, as the render seam prechecks collect them.</summary>
    public List<Interval> EvidenceWordTimes()
    {
        var words = new List<Interval>();
        foreach (object? segment in PyObj.Items(Data.GetValueOrDefault("segment_evidence")))
        {
            if (segment is not Dictionary<string, object?> row)
            {
                continue;
            }
            foreach (object? item in PyObj.Items(row.GetValueOrDefault("words")))
            {
                if (item is Dictionary<string, object?> word
                    && word.TryGetValue("start", out object? s) && PyObj.Float(s) is double start
                    && word.TryGetValue("end", out object? e) && PyObj.Float(e) is double end)
                {
                    words.Add(new Interval(start, end));
                }
            }
        }
        return words;
    }

    /// <summary>visual_boundaries: picture changes near the cuts and the activity run edges.</summary>
    public List<VisualBoundary> VisualBoundaries(IEnumerable<Interval> spans)
    {
        var analysis = Data.GetValueOrDefault("analysis") as Dictionary<string, object?>;
        IReadOnlyList<object?> times = PyObj.Items(analysis?.GetValueOrDefault("times"));
        IReadOnlyList<object?> diffs = PyObj.Items(analysis?.GetValueOrDefault("diffs"));
        var runs = new List<IReadOnlyList<double>>();
        foreach (object? run in PyObj.Items(analysis?.GetValueOrDefault("runs")))
        {
            if (run is List<object?> { Count: >= 2 } items && PyObj.Float(items[0]) is double a && PyObj.Float(items[1]) is double b)
            {
                runs.Add([a, b]);
            }
        }
        return SpanGuards.VisualBoundaries(
            times.Select(PyObj.Float).ToList(), diffs.Select(PyObj.Float).ToList(), runs, spans);
    }

    private double? FirstTruthyNumber(params string[] keys)
    {
        foreach (string key in keys)
        {
            object? value = Data.GetValueOrDefault(key);
            if (PyObj.Truthy(value))
            {
                return PyObj.Float(value);
            }
        }
        return null;
    }
}
