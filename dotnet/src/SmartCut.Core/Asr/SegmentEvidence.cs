namespace SmartCut.Core.Asr;

/// <summary>One recognised word with its time (seconds in the source), as faster-whisper's Word.</summary>
public sealed record AsrWord(double Start, double End, string? Word, double? Probability = null, double? Confidence = null);

/// <summary>One recogniser segment, as faster-whisper's Segment: the text, its words and the decoder's scores.</summary>
public sealed record AsrSegment(
    double Start,
    double End,
    string? Text,
    IReadOnlyList<AsrWord> Words,
    double? AvgLogprob = null,
    double? NoSpeechProb = null);

/// <summary>
/// index.py's versioned recognition evidence: every subtitle sentence keeps the recogniser's
/// own word times and scores, flags impossible timing, and long segments are split at word
/// boundaries (never inside a character).
/// </summary>
public static class SegmentEvidence
{
    public const string WordTimingSource = "faster-whisper-word-timestamps";
    public const string SegmentTimingSource = "faster-whisper-segment";

    private static readonly string[] TemplatePrefixes =
    [
        "请不吝", "感谢观看", "字幕由", "中文字幕", "订阅转发", "支持明镜", "语言为普通话", "amara.org",
    ];

    /// <summary>_float_or_none: float(value) when it is finite, else null.</summary>
    public static double? FloatOrNone(object? value) => PyObj.Float(value) is double d && double.IsFinite(d) ? d : null;

    /// <summary>_audio_track_ids: the integer track ordinals in a list, or the single ordinal.</summary>
    public static List<long> AudioTrackIds(object? source) => source switch
    {
        long l => [l],
        int i => [i],
        bool b => [b ? 1L : 0L], // bool is an int in Python
        IEnumerable<long> many => [.. many],
        IEnumerable<int> many => [.. many.Select(v => (long)v)],
        IEnumerable<object?> items => [.. items.Where(v => v is long or int or bool).Select(v => v is bool b ? (b ? 1L : 0L) : Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture))],
        _ => [],
    };

    /// <summary>_visible_text_length: spoken characters only (letters and digits).</summary>
    public static int VisibleLength(object? text) => PyText.VisibleLength(text is null ? "" : PyObj.Str(text));

    /// <summary>_word_evidence: {text, start, end, probability}, or null when the times are missing or reversed.</summary>
    public static Dictionary<string, object?>? WordEvidence(AsrWord word)
    {
        double? start = FloatOrNone(word.Start);
        double? end = FloatOrNone(word.End);
        if (start is null || end is null || end < start)
        {
            return null;
        }
        double? probability = FloatOrNone(word.Probability) ?? FloatOrNone(word.Confidence);
        return new Dictionary<string, object?>
        {
            ["text"] = word.Word ?? "",
            ["start"] = start.Value,
            ["end"] = end.Value,
            ["probability"] = probability,
        };
    }

    /// <summary>
    /// _timing_alignment_flags: warnings for word timing that cannot be right — a short text
    /// stretched over many seconds, a stock phrase collapsed into a few hundred milliseconds,
    /// one word lasting seconds, or neighbouring words far apart. Flagged rows are re-heard.
    /// </summary>
    public static List<string> TimingAlignmentFlags(string? text, double start, double end, IReadOnlyList<Dictionary<string, object?>> wordRows)
    {
        var details = new List<string>();
        double duration = Py.Max(0.0, end - start);
        int visible = VisibleLength(text);
        if (visible != 0 && duration > Py.Max(6.0, visible * 2.5))
        {
            details.Add("short_text_long_duration");
        }
        List<Dictionary<string, object?>> ordered = wordRows
            .Where(row => FloatOrNone(row.GetValueOrDefault("start")) is not null && FloatOrNone(row.GetValueOrDefault("end")) is not null)
            .OrderBy(row => FloatOrNone(row["start"])!.Value)
            .ToList();
        int zeroWords = ordered.Count(row => Number(row["end"]) - Number(row["start"]) < 0.015);
        List<double> probabilities = ordered
            .Select(row => FloatOrNone(row.GetValueOrDefault("probability")))
            .Where(p => p is not null)
            .Select(p => p!.Value)
            .ToList();
        string compact = PyText.CollapseSpace(text ?? "", "").ToLowerInvariant();
        if (probabilities.Count > 0 && probabilities.Min() < 0.01 && TemplatePrefixes.Any(token => compact.Contains(token, StringComparison.Ordinal)))
        {
            details.Add("template_hallucination_suspected");
        }
        bool collapsedShort = visible >= 4 && duration > 0.0 && duration < 0.40
                              && visible / Py.Max(duration, 1e-6) > 14.0
                              && zeroWords >= Math.Max(2, ordered.Count / 2)
                              && probabilities.Count > 0 && probabilities.Min() < 0.05;
        if (collapsedShort)
        {
            details.Add("impossible_speech_rate");
            details.Add("collapsed_word_timestamps");
        }
        foreach (Dictionary<string, object?> row in ordered)
        {
            double wordDuration = Number(row["end"]) - Number(row["start"]);
            int wordVisible = VisibleLength(row.GetValueOrDefault("text"));
            if (wordVisible != 0 && wordDuration > Py.Max(2.5, wordVisible * 1.5))
            {
                details.Add("word_duration_outlier");
                break;
            }
        }
        for (int i = 0; i + 1 < ordered.Count; i++)
        {
            if (Number(ordered[i + 1]["start"]) - Number(ordered[i]["end"]) > 8.0)
            {
                details.Add("word_gap_outlier");
                break;
            }
        }
        List<string> unique = details.Distinct().ToList();
        return unique.Count > 0 ? ["timestamp_alignment_suspected", .. unique] : [];
    }

    /// <summary>_parent_timing_diagnostics: notes on a sparse recogniser segment (diagnostic only, never blocking).</summary>
    public static List<string> ParentTimingDiagnostics(AsrSegment seg)
    {
        List<Dictionary<string, object?>> parentWords = seg.Words
            .Select(WordEvidence)
            .Where(row => row is not null)
            .Select(row => row!)
            .OrderBy(row => Number(row["start"]))
            .ToList();
        double? parentStart = FloatOrNone(seg.Start);
        double? parentEnd = FloatOrNone(seg.End);
        double parentDuration = parentStart is not null && parentEnd is not null ? parentEnd.Value - parentStart.Value : 0.0;
        var details = new List<string>();
        for (int i = 0; i + 1 < parentWords.Count; i++)
        {
            if (Number(parentWords[i + 1]["start"]) - Number(parentWords[i]["end"]) > 8.0)
            {
                details.Add("parent_word_gap_outlier");
                break;
            }
        }
        if (parentDuration > 20.0)
        {
            if (parentWords.Count == 0)
            {
                details.Add("parent_words_missing");
            }
            else
            {
                double envelope = Py.Max(0.0, Number(parentWords[^1]["end"]) - Number(parentWords[0]["start"]));
                if (envelope / parentDuration < 0.35)
                {
                    details.Add("parent_word_coverage_outlier");
                }
            }
        }
        return details;
    }

    /// <summary>_append_segment_evidence: the evidence row for one subtitle sentence cut from <paramref name="seg"/>.</summary>
    public static Dictionary<string, object?> EvidenceRow(AsrSegment seg, string? text, double start, double end, IEnumerable<AsrWord> words,
        IReadOnlyList<long> tracks, string splitReason)
    {
        List<object?> wordRows = words.Select(WordEvidence).Where(row => row is not null).Cast<object?>().ToList();
        List<double> probabilities = wordRows.Cast<Dictionary<string, object?>>()
            .Where(w => w["probability"] is not null)
            .Select(w => (double)w["probability"]!)
            .ToList();
        double? confidence = probabilities.Count > 0 ? Py.Sum(probabilities) / probabilities.Count : null;
        var flags = new List<string>();
        if (LooksLikeLoop(text))
        {
            flags.Add("repetition_suspected");
        }
        flags.AddRange(TimingAlignmentFlags(text, start, end, wordRows.Cast<Dictionary<string, object?>>().ToList()));
        return new Dictionary<string, object?>
        {
            ["start"] = start,
            ["end"] = end,
            ["text"] = text ?? "",
            ["text_original"] = text ?? "",
            ["words"] = wordRows,
            ["confidence"] = confidence,
            ["source_audio_track"] = tracks.Count == 1 ? tracks[0] : null,
            ["source_audio_tracks"] = tracks.Cast<object?>().ToList(),
            ["original_asr_segment_start"] = FloatOrNone(seg.Start),
            ["original_asr_segment_end"] = FloatOrNone(seg.End),
            ["avg_logprob"] = FloatOrNone(seg.AvgLogprob),
            ["no_speech_prob"] = FloatOrNone(seg.NoSpeechProb),
            ["split_reason"] = splitReason,
            ["timing_source"] = wordRows.Count > 0 ? WordTimingSource : SegmentTimingSource,
            ["asr_flags"] = flags.Distinct().Cast<object?>().ToList(),
            ["asr_diagnostics"] = ParentTimingDiagnostics(seg).Cast<object?>().ToList(),
        };
    }

    /// <summary>
    /// _split_long_segment: Whisper sometimes glues a short remark and a long silence into one
    /// 100-second segment; with word times it is cut between words at pauses of at least
    /// <paramref name="preferGap"/> or once a piece reaches <paramref name="maxLen"/> seconds.
    /// The original sentence wins whenever the word list does not spell it exactly.
    /// </summary>
    public static List<(double Start, double End, string Text)> SplitLongSegment(AsrSegment seg, string text, double maxLen = 12.0,
        double preferGap = 0.45, List<Dictionary<string, object?>>? evidenceOut = null, IReadOnlyList<long>? tracks = null)
    {
        tracks ??= [];
        double a = seg.Start;
        double b = seg.End;
        IReadOnlyList<AsrWord> words = seg.Words;
        bool hasSplitGap = false;
        for (int i = 0; i + 1 < words.Count; i++)
        {
            if (words[i + 1].Start - words[i].End >= preferGap)
            {
                hasSplitGap = true;
                break;
            }
        }
        if (b - a <= maxLen && !hasSplitGap)
        {
            evidenceOut?.Add(EvidenceRow(seg, text, a, b, words, tracks, "unsplit"));
            return [(a, b, text)];
        }
        if (words.Count < 2)
        {
            evidenceOut?.Add(EvidenceRow(seg, text, a, b, words, tracks, "no-word-boundary"));
            return [(a, b, text)];
        }
        string aligned = string.Concat(words.Select(w => w.Word ?? "None"));
        if (PyText.CollapseSpace(aligned, "") != PyText.CollapseSpace(text, ""))
        {
            evidenceOut?.Add(EvidenceRow(seg, text, a, b, words, tracks, "unaligned-text-preserved"));
            return [(a, b, text)];
        }
        var pieces = new List<(double Start, double End, string Text)>();
        double currentStart = a;
        var currentWords = new List<AsrWord>();
        for (int i = 0; i < words.Count; i++)
        {
            AsrWord w = words[i];
            currentWords.Add(w);
            AsrWord? next = i + 1 < words.Count ? words[i + 1] : null;
            double span = w.End - currentStart;
            double gap = next is not null ? next.Start - w.End : 999.0;
            if (next is null || span >= maxLen || gap >= preferGap)
            {
                string piece = Py.Strip(string.Concat(currentWords.Select(x => x.Word ?? "None")));
                if (piece.Length > 0)
                {
                    pieces.Add((currentStart, w.End, piece));
                    string reason = next is null ? "segment-end" : span >= maxLen ? "duration" : "word-gap";
                    evidenceOut?.Add(EvidenceRow(seg, piece, currentStart, w.End, currentWords, tracks, reason));
                }
                currentWords = [];
                currentStart = next is not null ? next.Start : w.End;
            }
        }
        if (pieces.Count > 0)
        {
            return pieces;
        }
        evidenceOut?.Add(EvidenceRow(seg, text, a, b, words, tracks, "split-fallback"));
        return [(a, b, text)];
    }

    /// <summary>
    /// looks_like_loop: Whisper's repetition hallucination over long silence or game sound
    /// ("硅硅硅硅硅硅"): too few distinct characters, or a short pattern repeated four times.
    /// </summary>
    public static bool LooksLikeLoop(string? text)
    {
        int[] t = PyText.CodePoints(Py.Strip(text ?? ""));
        if (t.Length < 6)
        {
            return false;
        }
        if (t.Distinct().Count() / (double)t.Length < 0.30)
        {
            return true;
        }
        foreach (int n in new[] { 1, 2, 3, 4 })
        {
            if (n * 5 > t.Length)
            {
                continue;
            }
            for (int i = 0; i <= Math.Min(t.Length - (n * 4), 12); i++)
            {
                int[] pattern = t[i..(i + n)];
                if (Py.Strip(PyText.FromCodePoints(pattern)).Length == 0)
                {
                    continue;
                }
                int[] repeated = [.. pattern, .. pattern, .. pattern, .. pattern];
                if (PyText.Find(t, repeated, 0) >= 0)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>_fallback_segment_evidence: a conservative row for a sentence with no recogniser evidence.</summary>
    public static Dictionary<string, object?> FallbackRow(double start, double end, string? text, IReadOnlyList<long> tracks) => new()
    {
        ["start"] = start,
        ["end"] = end,
        ["text"] = text ?? "",
        ["text_original"] = text ?? "",
        ["words"] = new List<object?>(),
        ["confidence"] = null,
        ["source_audio_track"] = tracks.Count == 1 ? tracks[0] : null,
        ["source_audio_tracks"] = tracks.Cast<object?>().ToList(),
        ["original_asr_segment_start"] = start,
        ["original_asr_segment_end"] = end,
        ["avg_logprob"] = null,
        ["no_speech_prob"] = null,
        ["split_reason"] = "compatibility-fallback",
        ["timing_source"] = "legacy-segment",
    };

    /// <summary>
    /// align_segment_evidence: pairs the corrected sentences with the original evidence (by
    /// position when the times still agree, else by the largest overlap) and numbers them s000001….
    /// Term correction changes text only, so the recogniser's word times survive it.
    /// </summary>
    public static List<Dictionary<string, object?>> Align(IReadOnlyList<(double Start, double End, string Text)> textSegs,
        IEnumerable<Dictionary<string, object?>> evidence, IReadOnlyList<long>? sourceTracks = null)
    {
        sourceTracks ??= [];
        List<Dictionary<string, object?>> available = evidence.Select(row => new Dictionary<string, object?>(row)).ToList();
        var unused = new SortedSet<int>(Enumerable.Range(0, available.Count));
        var result = new List<Dictionary<string, object?>>();
        for (int k = 0; k < textSegs.Count; k++)
        {
            (double start, double end, string text) = textSegs[k];
            int? best = null;
            if (unused.Contains(k))
            {
                double? ra = FloatOrNone(available[k].GetValueOrDefault("start"));
                double? rb = FloatOrNone(available[k].GetValueOrDefault("end"));
                if (ra is not null && rb is not null && Math.Abs(start - ra.Value) <= 0.02 && Math.Abs(end - rb.Value) <= 0.02)
                {
                    best = k;
                }
            }
            if (best is null)
            {
                // Python means to pick the largest overlap here, but its loop tests
                // "if best is not None: break" before each candidate, so the first
                // unused row with valid times always wins. Kept identical on purpose.
                foreach (int idx in unused)
                {
                    if (FloatOrNone(available[idx].GetValueOrDefault("start")) is not null
                        && FloatOrNone(available[idx].GetValueOrDefault("end")) is not null)
                    {
                        best = idx;
                        break;
                    }
                }
            }
            Dictionary<string, object?> row;
            if (best is null)
            {
                row = FallbackRow(start, end, text, sourceTracks);
            }
            else
            {
                unused.Remove(best.Value);
                row = available[best.Value];
            }
            row["segment_id"] = $"s{k + 1:000000}";
            row["start"] = start;
            row["end"] = end;
            row["text"] = text;
            row.TryAdd("text_original", row["text"]);
            row.TryAdd("words", new List<object?>());
            object? tracks = PyObj.Truthy(row.GetValueOrDefault("source_audio_tracks")) ? row["source_audio_tracks"] : sourceTracks;
            List<long> ids = AudioTrackIds(tracks);
            row["source_audio_tracks"] = ids.Cast<object?>().ToList();
            row["source_audio_track"] = ids.Count == 1 ? ids[0] : null;
            result.Add(row);
        }
        return result;
    }

    /// <summary>
    /// sort_segment_evidence_pairs: sorts already-paired sentences and evidence rows together
    /// by (start, end, track, original order), so simultaneous speech on two tracks stays
    /// paired. A count mismatch leaves both lists as they are and reports the problem.
    /// </summary>
    public static (List<(double Start, double End, string Text)> Segments, List<Dictionary<string, object?>> Rows,
        List<Dictionary<string, object?>> Issues) SortPairs(IReadOnlyList<(double Start, double End, string Text)> segments,
            IReadOnlyList<Dictionary<string, object?>> rows)
    {
        if (segments.Count != rows.Count)
        {
            return (segments.ToList(), rows.ToList(),
            [
                new Dictionary<string, object?>
                {
                    ["reason"] = "segment_evidence_count_mismatch",
                    ["segment_count"] = (long)segments.Count,
                    ["evidence_count"] = (long)rows.Count,
                },
            ]);
        }
        var pairs = new List<((double Start, double End, string Text) Segment, Dictionary<string, object?> Row, List<long> Key, int Order)>();
        for (int i = 0; i < segments.Count; i++)
        {
            var item = new Dictionary<string, object?>(rows[i]);
            object? tracks = PyObj.Truthy(item.GetValueOrDefault("source_audio_tracks"))
                ? item["source_audio_tracks"]
                : item.GetValueOrDefault("source_audio_track");
            List<long> ids = AudioTrackIds(tracks);
            pairs.Add((segments[i], item, ids.Count > 0 ? ids : [1_000_000_000L], i));
        }
        pairs.Sort((x, y) =>
        {
            int c = x.Segment.Start.CompareTo(y.Segment.Start);
            if (c == 0)
            {
                c = x.Segment.End.CompareTo(y.Segment.End);
            }
            if (c == 0)
            {
                for (int k = 0; k < Math.Min(x.Key.Count, y.Key.Count) && c == 0; k++)
                {
                    c = x.Key[k].CompareTo(y.Key[k]);
                }
                if (c == 0)
                {
                    c = x.Key.Count.CompareTo(y.Key.Count);
                }
            }
            return c != 0 ? c : x.Order.CompareTo(y.Order);
        });
        return (pairs.Select(p => p.Segment).ToList(), pairs.Select(p => p.Row).ToList(), []);
    }

    private static double Number(object? value) => PyObj.Float(value) ?? double.NaN;
}
