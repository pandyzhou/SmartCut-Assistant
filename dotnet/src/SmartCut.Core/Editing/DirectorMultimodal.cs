using System.Security.Cryptography;
using System.Text;
using SmartCut.Core.Analysis;

namespace SmartCut.Core.Editing;

/// <summary>
/// director_multimodal: the evidence the director hears and sees, as the same JSON-shaped
/// dicts Python builds — which windows to relisten (every cut edge, then uncertain words,
/// conflicts, chapter turns, score peaks), what the waveform says at a cut on one track,
/// and the combined verdict of text, audio and visual evidence with its vetoes.
/// </summary>
public static class DirectorMultimodal
{
    public const string Schema = "director_multimodal_v1";

    public static readonly Dictionary<string, int> SeverityRank = new() { ["info"] = 0, ["minor"] = 1, ["major"] = 2, ["critical"] = 3 };

    private static readonly string[] VisualVetoTypes = ["black_or_blank", "missing_action_result", "incomplete_action", "scene_discontinuity"];

    /// <summary>_finite: float(value) when finite, else the default.</summary>
    public static double Finite(object? value, double fallback = 0.0) =>
        PyObj.Float(value) is double d && double.IsFinite(d) ? d : fallback;

    private static object? Get(Dictionary<string, object?> row, string key) => row.GetValueOrDefault(key);

    private static string S(object? value) => PyObj.Str(value);

    /// <summary>_finding: a finding dict whose id hashes its type, modality, severity, message, interval and references.</summary>
    public static Dictionary<string, object?> Finding(string kind, string modality, string severity, string message,
        IEnumerable<string>? evidenceRefs, bool veto, IReadOnlyList<object?>? interval, object? confidence, string action = "inspect")
    {
        // Every caller passes the confidence; an explicit None reads as 0, as _finite(None, 0.0) does.
        double conf = Py.Max(0.0, Py.Min(1.0, Finite(confidence, 0.0)));
        List<object?>? rounded = interval is null ? null : [Py.Round(Finite(interval[0]), 6), Py.Round(Finite(interval[1]), 6)];
        List<string> refs = (evidenceRefs ?? []).ToList();
        string token = string.Join("|", kind, modality, severity, message,
            PyRepr.Of(rounded), PyRepr.Of(refs.Order(StringComparer.Ordinal).ToList()));
        return new Dictionary<string, object?>
        {
            ["id"] = "finding_" + Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(token)))[..12],
            ["type"] = kind,
            ["modality"] = modality,
            ["severity"] = severity,
            ["message"] = message,
            ["evidence_refs"] = refs.Order(StringComparer.Ordinal).Select(r => (object?)r).ToList(),
            ["veto"] = veto,
            ["suggested_interval"] = rounded,
            ["confidence"] = Py.Round(conf, 5),
            ["action"] = action,
            ["learnable"] = conf >= 0.80 && !veto,
        };
    }

    /// <summary>A word as normalize_words returns it.</summary>
    public sealed record Word(string Id, string Text, double Start, double End, double Confidence, string? SourceTrack)
    {
        public Dictionary<string, object?> ToPython() => new()
        {
            ["id"] = Id, ["text"] = Text, ["start"] = Start, ["end"] = End, ["confidence"] = Confidence, ["source_track"] = SourceTrack,
        };
    }

    /// <summary>normalize_words: words under their various ASR field names, as absolute evidence sorted by time.</summary>
    public static List<Word> NormalizeWords(IEnumerable<object?>? words)
    {
        var rows = new List<Word>();
        int index = -1;
        foreach (object? word in words ?? [])
        {
            index++;
            object? start, end, text, confidence, track;
            string reference;
            if (word is Dictionary<string, object?> map)
            {
                start = map.TryGetValue("start", out object? s) ? s : map.GetValueOrDefault("start_time");
                end = map.TryGetValue("end", out object? e) ? e : map.GetValueOrDefault("end_time");
                text = map.TryGetValue("word", out object? w) ? w : map.GetValueOrDefault("text", "");
                confidence = map.TryGetValue("probability", out object? p) ? p
                    : map.TryGetValue("confidence", out object? c) ? c
                    : map.GetValueOrDefault("score", 1.0);
                track = map.TryGetValue("source_track", out object? st) ? st : map.GetValueOrDefault("track_id");
                object? id = map.GetValueOrDefault("id");
                reference = PyObj.Truthy(id) ? S(id) : $"word_{index:000000}";
            }
            else if (word is List<object?> { Count: >= 3 } list)
            {
                (start, end, text) = (list[0], list[1], list[2]);
                confidence = list.Count > 3 ? list[3] : 1.0;
                track = null;
                reference = $"word_{index:000000}";
            }
            else
            {
                continue;
            }
            double a = Finite(start, -1.0), b = Finite(end, -1.0);
            if (a < 0 || b <= a)
            {
                continue;
            }
            rows.Add(new Word(reference, PyObj.Truthy(text) ? S(text) : "", a, b, Py.Max(0.0, Py.Min(1.0, Finite(confidence, 0.0))),
                track is null ? null : S(track)));
        }
        return rows.OrderBy(r => r.Start).ThenBy(r => r.End).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// select_review_windows: both edges of every kept span (always), then within the extras
    /// budget uncertain words, semantic conflicts, chapter turns and score peaks on kept content.
    /// </summary>
    public static List<Dictionary<string, object?>> SelectReviewWindows(Dictionary<string, object?> data, IEnumerable<Interval> spans,
        IEnumerable<object?>? words, bool apiEnabled, int maxWindows = 28, double contextSeconds = 0.8)
    {
        double duration = Finite(data.GetValueOrDefault("duration"), 0.0);
        List<List<object?>> segments = PyObj.Items(data.GetValueOrDefault("segments")).OfType<List<object?>>().ToList();
        List<(double Start, double End)> raw = spans.Select(s => (s.Start, s.End)).Where(s => s.End > s.Start).OrderBy(s => s.Start).ThenBy(s => s.End).ToList();
        if (duration <= 0)
        {
            duration = new[] { 0.0 }.Concat(raw.Select(r => r.End)).Concat(segments.Where(r => r.Count >= 2).Select(r => Finite(r[1]))).Max();
        }
        List<(double Start, double End)> clean = raw.Where(r => Py.Min(duration, r.End) > Py.Max(0.0, r.Start))
            .Select(r => (Py.Max(0.0, r.Start), Py.Min(duration, r.End))).ToList();
        double context = Py.Max(0.2, contextSeconds);
        var candidates = new List<Dictionary<string, object?>>();

        void Add(int priority, string kind, double time, string reason, List<string> refs, List<string> modalities, int? spanIndex = null)
        {
            bool boundary = kind is "cut_start" or "cut_end";
            List<object?>? target = null;
            if (!boundary)
            {
                if (spanIndex is null)
                {
                    int found = clean.FindIndex(r => r.Start <= time && time <= r.End);
                    spanIndex = found >= 0 ? found : null;
                }
                if (spanIndex is not int si)
                {
                    return;
                }
                var (keptStart, keptEnd) = clean[si];
                if (!(keptStart <= time && time <= keptEnd))
                {
                    return;
                }
                double left = Py.Max(keptStart, time - 0.30), right = Py.Min(keptEnd, time + 0.30);
                if (right <= left)
                {
                    return;
                }
                target = [left, right];
            }
            time = Py.Max(0.0, Py.Min(duration, time));
            var candidate = new Dictionary<string, object?>
            {
                ["priority"] = (long)priority,
                ["kind"] = kind,
                ["time"] = time,
                ["interval"] = new List<object?> { Py.Max(0.0, time - context), Py.Min(duration, time + context) },
                ["reason"] = reason,
                ["evidence_refs"] = refs.Select(r => (object?)r).ToList(),
                ["modalities"] = modalities.Select(m => (object?)m).ToList(),
                ["span_index"] = spanIndex is int index ? (long)index : null,
            };
            if (target is not null)
            {
                candidate["target_interval"] = target;
            }
            candidates.Add(candidate);
        }

        for (int index = 0; index < clean.Count; index++)
        {
            var (start, end) = clean[index];
            Add(120, "cut_start", start, "成片入点需要听首字并检查画面承接", [$"span:{index}"], ["text", "audio", "visual"], index);
            Add(119, "cut_end", end, "成片出点需要听尾音并检查动作/结果是否完整", [$"span:{index}"], ["text", "audio", "visual"], index);
            bool dialogue = segments.Any(r => r.Count >= 2 && Finite(r[1]) > start && Finite(r[0]) < end);
            if (!dialogue)
            {
                Add(108, "no_dialogue_event", (start + end) / 2.0, "无对白保留区间需要用游戏声音和画面确认价值", [$"span:{index}"], ["audio", "visual"]);
            }
        }
        foreach (Word row in NormalizeWords(words))
        {
            if (row.Confidence < 0.62)
            {
                for (int si = 0; si < clean.Count; si++)
                {
                    double left = Py.Max(clean[si].Start, row.Start), right = Py.Min(clean[si].End, row.End);
                    if (right > left)
                    {
                        Add(112, "low_confidence_word", (left + right) / 2.0, "低置信度词需要同步复听和看口型/画面上下文", [row.Id], ["text", "audio", "visual"], si);
                    }
                }
            }
        }
        IReadOnlyList<object?> semantic = PyObj.Truthy(data.GetValueOrDefault("semantic_findings")) ? PyObj.Items(data["semantic_findings"]) : [];
        for (int index = 0; index < semantic.Count; index++)
        {
            if (semantic[index] is Dictionary<string, object?> finding)
            {
                object? time = finding.TryGetValue("time", out object? t) ? t : finding.GetValueOrDefault("start", 0.0);
                object? message = finding.GetValueOrDefault("message");
                Add(114, "semantic_conflict", Finite(time), PyObj.Truthy(message) ? S(message) : "文字语义和上下文存在冲突",
                    [$"semantic:{index}"], ["text", "audio", "visual"]);
            }
        }
        List<Dictionary<string, object?>> sections = StoryStages.ScriptSections(data);
        for (int index = 0; index < sections.Count; index++)
        {
            object? title = sections[index].GetValueOrDefault("title");
            Add(101, "chapter_transition", Finite(sections[index].GetValueOrDefault("start", 0.0)),
                "章节转折：" + (PyObj.Truthy(title) ? S(title) : "未命名章节"), [$"section:{index}"], ["text", "audio", "visual"]);
        }
        IReadOnlyList<object?> scores = apiEnabled ? [] : PyObj.Truthy(data.GetValueOrDefault("scores")) ? PyObj.Items(data["scores"]) : [];
        IReadOnlyList<object?> allSegments = PyObj.Items(data.GetValueOrDefault("segments"));
        if (scores.Count == allSegments.Count)
        {
            foreach (int index in Enumerable.Range(0, scores.Count).OrderBy(i => -Finite(scores[i])).ThenBy(i => i).Take(5))
            {
                var row = (List<object?>)allSegments[index]!;
                Add(90, "score_peak", (Finite(row[0]) + Finite(row[1])) / 2.0, "高价值语句需要确认声音情绪和结果画面",
                    [$"segment:{index}"], ["text", "audio", "visual"]);
            }
        }

        static double Time(Dictionary<string, object?> r) => (double)r["time"]!;
        static long Priority(Dictionary<string, object?> r) => (long)r["priority"]!;
        static string Kind(Dictionary<string, object?> r) => (string)r["kind"]!;
        candidates = candidates.OrderBy(r => -Priority(r)).ThenBy(Time).ThenBy(Kind, StringComparer.Ordinal).ToList();
        var selected = candidates.Where(r => Kind(r) is "cut_start" or "cut_end").ToList();
        int extrasAdded = 0;
        foreach (Dictionary<string, object?> row in candidates.Where(r => Kind(r) is not ("cut_start" or "cut_end")))
        {
            if (extrasAdded >= Math.Max(0, maxWindows))
            {
                break;
            }
            bool isProtected = Kind(row) == "semantic_conflict";
            if (!isProtected && selected.Any(other => Math.Abs(Time(row) - Time(other)) < 0.35 && Kind(row) == Kind(other)))
            {
                continue;
            }
            selected.Add(row);
            extrasAdded++;
        }
        selected = selected.OrderBy(Time).ThenBy(r => -Priority(r)).ThenBy(Kind, StringComparer.Ordinal).ToList();
        for (int index = 0; index < selected.Count; index++)
        {
            Dictionary<string, object?> row = selected[index];
            row["id"] = $"review_{index + 1:000}";
            row["time"] = Py.Round(Time(row), 6);
            row["interval"] = PyObj.Items(row["interval"]).Select(v => (object?)Py.Round((double)v!, 6)).ToList();
            if (row.TryGetValue("target_interval", out object? target))
            {
                row["target_interval"] = PyObj.Items(target).Select(v => (object?)Py.Round((double)v!, 6)).ToList();
            }
        }
        return selected;
    }

    /// <summary>np.percentile (linear) of float32 values: b − a in float32, the interpolation in float64.</summary>
    private static double Percentile(float[] values, double q)
    {
        float[] sorted = values.Order().ToArray();
        double index = q / 100.0 * (sorted.Length - 1);
        int lo = (int)Math.Floor(index);
        int hi = Math.Min(lo + 1, sorted.Length - 1);
        double t = index - lo;
        float a = sorted[lo], b = sorted[hi];
        double diff = b - a;
        diff = (float)diff;
        return t >= 0.5 ? b - (diff * (1 - t)) : a + (diff * t);
    }

    /// <summary>
    /// analyze_audio_span: one kept span on one real track. Waveform activity is compared just
    /// before, at, and after each cut; on a speech track a cut into an active word (or into
    /// sound with no word to tell) asks for the edge to move out; a non-speech event running past
    /// the out-point, near silence inside, and digital clipping are reported too.
    /// </summary>
    public static Dictionary<string, object?> AnalyzeAudioSpan(float[] samples, int sampleRate, (double Start, double End) span,
        IEnumerable<object?>? words = null, string trackId = "speech", string role = "speech", double contextSeconds = 0.35,
        double boundaryGuardSeconds = 0.08, double timeOffset = 0.0, bool checkStart = true, bool checkEnd = true, bool checkContent = true)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentException("sample_rate 必须大于 0");
        }
        timeOffset = Py.Max(0.0, timeOffset);
        double duration = timeOffset + (samples.Length / (double)sampleRate);
        double start = Py.Max(timeOffset, Py.Min(duration, span.Start));
        double end = Py.Max(start, Py.Min(duration, span.End));
        double context = Py.Max(0.12, contextSeconds);
        double windowStart = Py.Max(timeOffset, start - context), windowEnd = Py.Min(duration, end + context);
        int lo = Math.Max(0, (int)Math.Floor((windowStart - timeOffset) * sampleRate));
        int hi = Math.Min(samples.Length, (int)Math.Ceiling((windowEnd - timeOffset) * sampleRate));
        float[] window = hi > lo ? samples[lo..hi] : [];

        // _frame_rms: 20 ms frames every 10 ms in float32, frame times in float32 too.
        int frame = Math.Max(1, (int)Py.RoundToInteger(sampleRate * 20.0 / 1000.0));
        int hop = Math.Max(1, (int)Py.RoundToInteger(sampleRate * 10.0 / 1000.0));
        float[] padded = window.Length > 0 && window.Length < frame ? [.. window, .. new float[frame - window.Length]] : window;
        int count = padded.Length == 0 ? 0 : 1 + ((padded.Length - frame) / hop);
        var db = new float[count];
        var times = new float[count];
        var squares = new float[frame];
        float startF = (float)windowStart;
        for (int i = 0; i < count; i++)
        {
            for (int j = 0; j < frame; j++)
            {
                float v = padded[(i * hop) + j];
                squares[j] = v * v;
            }
            float rms = MathF.Sqrt((NumpyMath.PairwiseSum(squares) / frame) + 1e-12f);
            db[i] = 20f * MathF.Log10(Math.Max(rms, 1e-6f));
            times[i] = ((float)(i * hop) / (float)sampleRate) + startF;
        }
        double noise, peak, threshold;
        bool[] active;
        if (count > 0)
        {
            noise = Percentile(db, 20);
            peak = Percentile(db, 95);
            threshold = Py.Min(-24.0, Py.Max(-52.0, noise + Py.Max(7.0, (peak - noise) * 0.30)));
            float limit = (float)threshold;
            active = db.Select(v => v >= limit).ToArray();
        }
        else
        {
            noise = peak = threshold = -120.0;
            active = [];
        }
        double Ratio(double left, double right)
        {
            float l = (float)left, r = (float)right;
            int inside = 0, on = 0;
            for (int i = 0; i < count; i++)
            {
                if (times[i] >= l && times[i] < r)
                {
                    inside++;
                    on += active[i] ? 1 : 0;
                }
            }
            return inside > 0 ? on / (double)inside : 0.0;
        }
        double guard = Py.Max(0.04, boundaryGuardSeconds);
        double preRatio = Ratio(Py.Max(windowStart, start - 0.14), start);
        double headRatio = Ratio(start, Py.Min(end, start + guard));
        double tailRatio = Ratio(Py.Max(start, end - guard), end);
        double postRatio = Ratio(end, Py.Min(windowEnd, end + 0.14));
        double insideRatio = Ratio(start, end);

        List<Word> wordRows = NormalizeWords(words).Where(w => w.SourceTrack is null || w.SourceTrack == trackId).ToList();
        List<Word> overlap = wordRows.Where(w => w.End > start && w.Start < end).ToList();
        List<Word> startWords = wordRows.Where(w => w.End > start && w.Start < windowEnd).ToList();
        List<Word> endWords = wordRows.Where(w => w.Start < end && w.End > windowStart).ToList();
        Word? firstWord = startWords.Count == 0 ? null : startWords.Aggregate((x, y) => (y.Start, y.End).CompareTo((x.Start, x.End)) < 0 ? y : x);
        Word? lastWord = endWords.Count == 0 ? null : endWords.Aggregate((x, y) => (y.End, y.Start).CompareTo((x.End, x.Start)) > 0 ? y : x);
        List<string> refs = [$"audio:{trackId}"];
        var findings = new List<Dictionary<string, object?>>();
        double wordConfidence = overlap.Count > 0 ? overlap.Min(w => w.Confidence) : (role == "speech" ? 0.62 : 0.76);
        const double epsilon = 1e-6;
        bool startWordClose = firstWord is not null && firstWord.Start < start + guard - epsilon;
        bool endWordClose = lastWord is not null && lastWord.End > end - guard + epsilon;

        Dictionary<string, object?> BoundaryFinding(string side, Word? word, double left, double right)
        {
            List<string> wordRefs = word is null ? [] : [word.Id];
            Dictionary<string, object?> finding = Finding(
                "speech_cut_" + side, "audio", "critical",
                side == "start" ? "入点可能切进首字或连续发音" : "出点可能切掉末字、呼吸或情绪尾音",
                [.. refs, .. wordRefs], true, [left, right], word is null ? 0.72 : Py.Max(0.72, word.Confidence), "expand_" + side);
            finding["boundary_side"] = side;
            finding["boundary_time"] = Py.Round(side == "start" ? start : end, 6);
            finding["boundary_word_refs"] = wordRefs.Select(r => (object?)r).ToList();
            finding["evidence_kind"] = word is null ? "waveform_only" : "word_guard";
            finding["word_guard_seconds"] = Py.Round(guard, 6);
            finding["boundary_anchor"] = word is null ? null : new Dictionary<string, object?>
            {
                ["word_ref"] = word.Id, ["start"] = word.Start, ["end"] = word.End, ["source_track"] = word.SourceTrack,
            };
            return finding;
        }

        double suggestedStart = Py.Max(timeOffset, Py.Min(start - 0.16, firstWord is not null ? firstWord.Start - 0.12 : start - 0.12));
        if (checkStart && role == "speech" && headRatio >= 0.45 && (preRatio >= 0.15 || startWordClose)
            && (startWordClose || firstWord is null) && suggestedStart < start - Py.Max(0.01, 1.0 / sampleRate))
        {
            findings.Add(BoundaryFinding("start", startWordClose ? firstWord : null, suggestedStart, end));
        }
        double suggestedEnd = Py.Min(duration, Py.Max(end + 0.18, lastWord is not null ? lastWord.End + 0.14 : end + 0.14));
        if (checkEnd && role == "speech" && tailRatio >= 0.45 && (postRatio >= 0.15 || endWordClose)
            && (endWordClose || lastWord is null) && suggestedEnd > end + Py.Max(0.01, 1.0 / sampleRate))
        {
            findings.Add(BoundaryFinding("end", endWordClose ? lastWord : null, start, suggestedEnd));
        }
        double eventContrast = Py.Max(0.0, peak - noise);
        if (checkEnd && role != "speech" && tailRatio >= 0.40 && postRatio >= 0.25 && eventContrast >= 6.0)
        {
            findings.Add(Finding("important_audio_tail", "audio", "major", "非语音音轨在出点后仍有连续事件或游戏音效",
                refs, false, [start, Py.Min(duration, end + 0.30)], 0.84, "expand_end"));
        }
        if (checkContent && role == "speech" && end > start + 0.25 && insideRatio < 0.04)
        {
            findings.Add(Finding("unexpected_silence", "audio", "major", "保留区间内几乎没有可听语音活动",
                refs, false, [start, end], 0.82, "inspect_track_or_span"));
        }
        double clippingRatio = 0.0, crest = 0.0, zeroCrossing = 0.0;
        if (window.Length > 0)
        {
            const float clip = 0.995f;
            clippingRatio = window.Count(v => Math.Abs(v) >= clip) / (double)window.Length;
            float maxAbs = window.Max(v => Math.Abs(v));
            var sq = new float[window.Length];
            for (int i = 0; i < window.Length; i++)
            {
                sq[i] = window[i] * window[i];
            }
            float energy = MathF.Sqrt((NumpyMath.PairwiseSum(sq) / window.Length) + 1e-12f);
            crest = maxAbs / Py.Max(1e-6, energy);
            if (window.Length > 1)
            {
                int changes = 0;
                for (int i = 1; i < window.Length; i++)
                {
                    changes += float.IsNegative(window[i]) != float.IsNegative(window[i - 1]) ? 1 : 0;
                }
                zeroCrossing = changes / (double)(window.Length - 1);
            }
        }
        double dynamicRange = Py.Max(0.0, peak - noise);
        if (clippingRatio >= 0.003)
        {
            findings.Add(Finding("digital_clipping", "audio", "major", "音频存在明显数字削波，听感和识别结果可能失真",
                refs, false, [start, end], Py.Min(0.99, 0.80 + (clippingRatio * 10.0)), "inspect_audio"));
        }
        double score = Py.Max(0.0, 100.0 - Py.Sum(findings.Select(f => SeverityPenalty((string)f["severity"]!))));
        return new Dictionary<string, object?>
        {
            ["schema"] = "director_audio_evidence_v1",
            ["track_id"] = trackId,
            ["role"] = role,
            ["time_offset"] = Py.Round(timeOffset, 6),
            ["checks"] = new Dictionary<string, object?> { ["start"] = checkStart, ["end"] = checkEnd, ["content"] = checkContent },
            ["span"] = new List<object?> { Py.Round(start, 6), Py.Round(end, 6) },
            ["window"] = new List<object?> { Py.Round(windowStart, 6), Py.Round(windowEnd, 6) },
            ["sample_rate"] = (long)sampleRate,
            ["sample_count"] = (long)window.Length,
            ["actual_audio_inspected"] = window.Length > 0,
            ["word_refs"] = findings.SelectMany(f => PyObj.Items(f.GetValueOrDefault("boundary_word_refs")).Select(S))
                .Distinct().Order(StringComparer.Ordinal).Select(r => (object?)r).ToList(),
            ["context_word_refs"] = overlap.Select(w => (object?)w.Id).ToList(),
            ["word_confidence"] = Py.Round(wordConfidence, 5),
            ["metrics"] = new Dictionary<string, object?>
            {
                ["noise_floor_db"] = Py.Round(noise, 4),
                ["peak_db"] = Py.Round(peak, 4),
                ["activity_threshold_db"] = Py.Round(threshold, 4),
                ["pre_activity_ratio"] = Py.Round(preRatio, 5),
                ["head_activity_ratio"] = Py.Round(headRatio, 5),
                ["inside_activity_ratio"] = Py.Round(insideRatio, 5),
                ["tail_activity_ratio"] = Py.Round(tailRatio, 5),
                ["post_activity_ratio"] = Py.Round(postRatio, 5),
                ["clipping_ratio"] = Py.Round(clippingRatio, 7),
                ["dynamic_range_db"] = Py.Round(dynamicRange, 4),
                ["crest_factor"] = Py.Round(crest, 5),
                ["zero_crossing_rate"] = Py.Round(zeroCrossing, 6),
            },
            ["score"] = Py.Round(score, 3),
            ["findings"] = findings.Select(f => (object?)f).ToList(),
        };
    }

    private static double SeverityPenalty(string severity) => severity switch
    {
        "critical" => 35.0,
        "major" => 12.0,
        "minor" => 4.0,
        "info" => 0.0,
        _ => throw new KeyNotFoundException(severity),
    };

    private static List<Dictionary<string, object?>> Dicts(object? value) => PyObj.Items(value).OfType<Dictionary<string, object?>>().ToList();

    private static List<object?>? Interval2(object? value) =>
        value is List<object?> list ? list : null;

    /// <summary>_text_findings: the text review's issues as findings.</summary>
    public static List<Dictionary<string, object?>> TextFindings(Dictionary<string, object?>? report)
    {
        var findings = new List<Dictionary<string, object?>>();
        List<Dictionary<string, object?>> issues = Dicts(report?.GetValueOrDefault("issues"));
        for (int index = 0; index < issues.Count; index++)
        {
            Dictionary<string, object?> issue = issues[index];
            string severity = issue.TryGetValue("severity", out object? sv) ? S(sv) : "major";
            severity = SeverityRank.ContainsKey(severity) ? severity : "major";
            var refs = new List<string> { $"text_issue:{index}" };
            refs.AddRange(PyObj.Items(issue.GetValueOrDefault("indices", new List<object?>())).Select(v => "segment:" + S(v)));
            List<string> eventIds = PyObj.Items(issue.GetValueOrDefault("event_ids")).Select(S).ToList();
            refs.AddRange(eventIds.Select(e => "event:" + e));
            object? revisionValue = report?.GetValueOrDefault("source_timeline_revision");
            string sourceRevision = PyObj.Truthy(revisionValue) ? S(revisionValue) : "";
            if (sourceRevision.Length > 0)
            {
                refs.Add("source_timeline:" + sourceRevision[..Math.Min(16, sourceRevision.Length)]);
            }
            Dictionary<string, object?> finding = Finding(
                issue.TryGetValue("type", out object? t) ? S(t) : "text_issue", "text", severity,
                issue.TryGetValue("message", out object? m) ? S(m) : "文字结构需要复核", refs,
                severity == "critical", Interval2(issue.GetValueOrDefault("interval")),
                issue.TryGetValue("confidence", out object? c) ? c : 0.90,
                issue.TryGetValue("action", out object? a) ? S(a) : "inspect");
            finding["event_ids"] = eventIds.Select(e => (object?)e).ToList();
            object? space = issue.GetValueOrDefault("coordinate_space");
            finding["coordinate_space"] = PyObj.Truthy(space) ? S(space) : "source";
            finding["source_timeline_revision"] = sourceRevision.Length > 0 ? sourceRevision : null;
            findings.Add(finding);
        }
        return findings;
    }

    /// <summary>_visual_findings: issues of the visual review's key frames; only exact source frames may veto.</summary>
    public static List<Dictionary<string, object?>> VisualFindings(Dictionary<string, object?>? report)
    {
        var findings = new List<Dictionary<string, object?>>();
        foreach (Dictionary<string, object?> node in Dicts(report?.GetValueOrDefault("nodes")))
        {
            object? idValue = node.GetValueOrDefault("id");
            string nodeId = PyObj.Truthy(idValue) ? S(idValue) : "visual_unknown";
            object? precision = node.GetValueOrDefault("frame_precision");
            bool exact = (PyObj.Truthy(precision) ? S(precision) : "") != "review_proxy_nearest_0.5s";
            IReadOnlyList<object?> sampleTimes = PyObj.Truthy(node.GetValueOrDefault("sample_times")) ? PyObj.Items(node["sample_times"]) : [];
            List<object?> interval = sampleTimes.Count >= 2
                ? [sampleTimes.Min(v => Finite(v)), sampleTimes.Max(v => Finite(v))]
                : [Py.Max(0.0, Finite(node.GetValueOrDefault("time")) - 1.0), Finite(node.GetValueOrDefault("time")) + 1.0];
            foreach (Dictionary<string, object?> issue in Dicts(node.GetValueOrDefault("issues")))
            {
                object? kindValue = issue.GetValueOrDefault("type");
                string kind = PyObj.Truthy(kindValue) ? S(kindValue) : "visual_issue";
                bool veto = VisualVetoTypes.Contains(kind) && exact;
                object? sev = issue.GetValueOrDefault("severity");
                string severity = veto ? "critical" : (PyObj.Truthy(sev) ? S(sev) : "major");
                severity = SeverityRank.ContainsKey(severity) ? severity : "major";
                findings.Add(Finding(kind, "visual", severity, issue.TryGetValue("message", out object? m) ? S(m) : "关键画面需要复核",
                    [$"visual:{nodeId}"], veto, interval, issue.TryGetValue("confidence", out object? c) ? c : (veto ? 0.88 : 0.78),
                    issue.TryGetValue("action", out object? a) ? S(a) : "inspect_visual"));
            }
            var vlm = node.GetValueOrDefault("vlm") as Dictionary<string, object?>;
            var parsed = vlm?.GetValueOrDefault("parsed") as Dictionary<string, object?>;
            if (vlm is not null && S(vlm.GetValueOrDefault("status")) == "ok" && parsed is { Count: > 0 })
            {
                bool drop = S(parsed.GetValueOrDefault("risk")) == "drop" || S(parsed.GetValueOrDefault("continuity")) == "broken";
                bool black = S(parsed.GetValueOrDefault("scene_type")) == "loading_black";
                bool veto = exact && drop;
                if (black)
                {
                    veto = exact;
                }
                if (veto || (!exact && (drop || black)))
                {
                    object? summary = parsed.GetValueOrDefault("summary");
                    findings.Add(Finding(veto ? "vlm_visual_veto" : "vlm_proxy_review", "visual", veto ? "critical" : "major",
                        PyObj.Truthy(summary) ? S(summary) : "视觉模型确认关键画面不可用或不连续",
                        [$"visual:{nodeId}", $"vlm:{nodeId}"], veto, interval, veto ? 0.82 : 0.68,
                        veto ? "rebuild_interval" : "inspect_proxy_context"));
                }
            }
        }
        return findings;
    }

    /// <summary>_merge_intervals: sorted, joined across gaps up to 0.05 s, rounded to 1 µs.</summary>
    public static List<object?> MergeIntervals(IEnumerable<object?> intervals, double gap = 0.05)
    {
        var clean = intervals.Select(i => PyObj.Items(i)).Where(i => Finite(i[1]) > Finite(i[0]))
            .Select(i => (Finite(i[0]), Finite(i[1]))).OrderBy(r => r.Item1).ThenBy(r => r.Item2).ToList();
        var output = new List<double[]>();
        foreach (var (start, end) in clean)
        {
            if (output.Count > 0 && start <= output[^1][1] + gap)
            {
                output[^1][1] = Py.Max(output[^1][1], end);
            }
            else
            {
                output.Add([start, end]);
            }
        }
        return output.Select(r => (object?)new List<object?> { Py.Round(r[0], 6), Py.Round(r[1], 6) }).ToList();
    }

    /// <summary>_audio_findings: every track's findings, with one important_audio_tail per review window.</summary>
    public static List<Dictionary<string, object?>> AudioFindings(IEnumerable<Dictionary<string, object?>> reports)
    {
        var findings = new List<Dictionary<string, object?>>();
        var tails = new Dictionary<string, (List<object?> Intervals, List<string> Refs, double Confidence, object? Message, object? Action, string Severity, bool Learnable)>();
        foreach (Dictionary<string, object?> report in reports)
        {
            object? windowValue = report.GetValueOrDefault("review_window_id");
            string windowId = PyObj.Truthy(windowValue) ? S(windowValue) : "";
            foreach (Dictionary<string, object?> item in Dicts(report.GetValueOrDefault("findings")))
            {
                var row = new Dictionary<string, object?>(item);
                List<string> refs = PyObj.Items(row.GetValueOrDefault("evidence_refs")).Select(S).ToList();
                if (windowId.Length > 0)
                {
                    refs.Add("review:" + windowId);
                }
                row["evidence_refs"] = refs.Distinct().Order(StringComparer.Ordinal).Select(r => (object?)r).ToList();
                if (S(row.GetValueOrDefault("type")) != "important_audio_tail")
                {
                    findings.Add(row);
                    continue;
                }
                IReadOnlyList<object?> interval = PyObj.Truthy(row.GetValueOrDefault("suggested_interval")) ? PyObj.Items(row["suggested_interval"]) : [];
                string key = windowId.Length > 0 ? windowId
                    : interval.Count > 0 ? Py.FormatFixed(Finite(interval[0]), 3) : S(row.GetValueOrDefault("id"));
                if (!tails.TryGetValue(key, out var bucket))
                {
                    object? sev = row.GetValueOrDefault("severity");
                    bucket = ([], [], 0.0, row.GetValueOrDefault("message"), row.GetValueOrDefault("action"),
                        PyObj.Truthy(sev) ? S(sev) : "major", PyObj.Truthy(row.GetValueOrDefault("learnable", false)));
                }
                if (interval.Count == 2)
                {
                    bucket.Intervals.Add(interval.ToList());
                }
                bucket.Refs.AddRange(PyObj.Items(row["evidence_refs"]).Select(S));
                bucket.Confidence = Py.Max(bucket.Confidence, Finite(row.GetValueOrDefault("confidence"), 0.0));
                string rowSeverity = S(row.GetValueOrDefault("severity"));
                if (SeverityRank.GetValueOrDefault(rowSeverity, 0) > SeverityRank.GetValueOrDefault(bucket.Severity, 0))
                {
                    bucket.Severity = rowSeverity;
                }
                bucket.Learnable = bucket.Learnable && PyObj.Truthy(row.GetValueOrDefault("learnable", false));
                tails[key] = bucket;
            }
        }
        foreach (string key in tails.Keys.Order(StringComparer.Ordinal))
        {
            var bucket = tails[key];
            List<object?> merged = MergeIntervals(bucket.Intervals);
            List<object?>? interval = merged.Count > 0
                ? [merged.Min(r => (double)PyObj.Items(r)[0]!), merged.Max(r => (double)PyObj.Items(r)[1]!)]
                : null;
            Dictionary<string, object?> finding = Finding("important_audio_tail", "audio", bucket.Severity,
                PyObj.Truthy(bucket.Message) ? S(bucket.Message) : "非语音音轨在出点后仍有连续事件或游戏音效",
                bucket.Refs.Distinct().Order(StringComparer.Ordinal), false, interval, bucket.Confidence,
                PyObj.Truthy(bucket.Action) ? S(bucket.Action) : "expand_end");
            finding["learnable"] = bucket.Learnable;
            findings.Add(finding);
        }
        return findings;
    }

    private static List<Dictionary<string, object?>> Dedupe(List<Dictionary<string, object?>> findings)
    {
        var chosen = new Dictionary<string, Dictionary<string, object?>>();
        var order = new List<string>();
        foreach (Dictionary<string, object?> finding in findings)
        {
            string key = PyJson.DumpsCanonical(new List<object?>
            {
                finding["type"], finding["evidence_refs"], finding.GetValueOrDefault("suggested_interval") ?? new List<object?>(),
            });
            if (!chosen.TryGetValue(key, out var previous))
            {
                chosen[key] = finding;
                order.Add(key);
            }
            else if (SeverityRank[S(finding["severity"])] > SeverityRank[S(previous["severity"])])
            {
                chosen[key] = finding;
            }
        }
        return order.Select(k => chosen[k])
            .OrderBy(r => -SeverityRank[S(r["severity"])]).ThenBy(r => S(r["modality"]), StringComparer.Ordinal)
            .ThenBy(r => S(r["type"]), StringComparer.Ordinal).ThenBy(r => S(r["id"]), StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// combine_review: text and audio are the primary evidence (half each with dialogue, audio
    /// alone without); visual only subtracts and vetoes. Missing or mismatched evidence is a
    /// finding of its own; vetoes, criticals or more than four majors fail the review.
    /// </summary>
    public static Dictionary<string, object?> CombineReview(Dictionary<string, object?>? textReport, IReadOnlyList<Dictionary<string, object?>>? audioReports,
        Dictionary<string, object?>? visualReport, bool requireAudio = true, bool requireVisual = false, double learningConfidence = 0.80,
        bool textApplicable = true, IEnumerable<Dictionary<string, object?>>? expectedAudioWindows = null, string? expectedTimelineRevision = null)
    {
        List<Dictionary<string, object?>> audio = (audioReports ?? []).ToList();
        List<Dictionary<string, object?>> findings = TextFindings(textReport);
        findings.AddRange(AudioFindings(audio));
        findings.AddRange(VisualFindings(visualReport));

        if (!string.IsNullOrEmpty(expectedTimelineRevision))
        {
            var mismatches = new List<string>();
            string Revision(Dictionary<string, object?> r) => PyObj.Truthy(r.GetValueOrDefault("timeline_revision")) ? S(r["timeline_revision"]) : "";
            if (textReport is not null && Revision(textReport) != expectedTimelineRevision)
            {
                mismatches.Add("text");
            }
            if (audio.Any(r => Revision(r) != expectedTimelineRevision))
            {
                mismatches.Add("audio");
            }
            if (visualReport is not null && Revision(visualReport) != expectedTimelineRevision)
            {
                mismatches.Add("visual");
            }
            if (mismatches.Count > 0)
            {
                findings.Add(Finding("timeline_revision_mismatch", "container", "critical",
                    "文字/听觉/视觉没有审同一版最终时间轴：" + string.Join(",", mismatches.Distinct().Order(StringComparer.Ordinal)),
                    [$"timeline:{expectedTimelineRevision[..Math.Min(16, expectedTimelineRevision.Length)]}"], true, null, 1.0, "repeat_multimodal_review"));
            }
        }

        var expected = new HashSet<(string, string)>();
        foreach (Dictionary<string, object?> window in expectedAudioWindows ?? [])
        {
            if (S(window.GetValueOrDefault("kind")) is not ("cut_start" or "cut_end"))
            {
                continue;
            }
            object? idValue = window.GetValueOrDefault("id");
            string id = PyObj.Truthy(idValue) ? S(idValue) : "";
            foreach (object? track in PyObj.Items(window.GetValueOrDefault("expected_audio_tracks")))
            {
                expected.Add((id, S(track)));
            }
        }
        bool Inspected(Dictionary<string, object?> r) => PyObj.Truthy(r.GetValueOrDefault("actual_audio_inspected"));
        string Field(Dictionary<string, object?> r, string key) => PyObj.Truthy(r.GetValueOrDefault(key)) ? S(r[key]) : "";
        var reviewed = audio.Where(Inspected).Select(r => (Field(r, "review_window_id"), Field(r, "track_id"))).ToHashSet();
        int reviewedRequired = expected.Count(reviewed.Contains);
        int missing = expected.Count(p => !reviewed.Contains(p));
        double coverage = expected.Count > 0 ? reviewedRequired / (double)expected.Count : (audio.Any(Inspected) ? 1.0 : 0.0);
        var audioCoverage = new Dictionary<string, object?>
        {
            ["expected_edge_tracks"] = (long)expected.Count,
            ["reviewed_edge_tracks"] = (long)reviewedRequired,
            ["missing_edge_tracks"] = (long)missing,
            ["coverage"] = coverage,
        };
        bool coverageComplete = expected.Count == 0 || missing == 0;
        string visualStatus = PyObj.Truthy(visualReport?.GetValueOrDefault("nodes")) ? "available" : "not_requested";
        if (requireVisual && visualStatus != "available")
        {
            visualStatus = "missing";
        }
        var status = new Dictionary<string, object?>
        {
            ["text"] = !textApplicable ? "not_applicable" : textReport is not null ? "available" : "missing",
            ["audio"] = coverageComplete && audio.Any(Inspected) ? "available" : "missing",
            ["visual"] = visualStatus,
        };
        if (textApplicable && textReport is null)
        {
            findings.Add(Finding("text_evidence_missing", "text", "critical", "导演没有收到文字/剧本主证据", [], true, null, 1.0, "collect_text_evidence"));
        }
        if (requireAudio && (string)status["audio"]! != "available")
        {
            if (expected.Count > 0 && !coverageComplete)
            {
                findings.Add(Finding("audio_boundary_coverage_incomplete", "audio", "critical",
                    $"导演没有听完全部切口与所选音轨（{reviewedRequired}/{expected.Count}）", ["audio_edge_coverage"], true, null, 1.0,
                    "collect_all_boundary_audio"));
            }
            else
            {
                findings.Add(Finding("audio_evidence_missing", "audio", "critical", "导演没有收到可听的真实音频窗口", [], true, null, 1.0, "collect_audio_evidence"));
            }
        }
        if (requireVisual && (string)status["visual"]! != "available")
        {
            findings.Add(Finding("visual_evidence_missing", "visual", "major", "高风险节点没有可用关键画面", [], false, null, 1.0, "collect_visual_evidence"));
        }

        findings = Dedupe(findings);
        double textScore = Py.Max(0.0, Py.Min(100.0, Finite(textReport?.GetValueOrDefault("score"), textReport is null ? 0.0 : 100.0)));
        double audioScore = audio.Count > 0 ? Py.Sum(audio.Select(r => Finite(r.GetValueOrDefault("score"), 0.0))) / audio.Count : 0.0;
        (double Text, double Audio) weights = textApplicable ? (0.5, 0.5) : (0.0, 1.0);
        double primary = (weights.Text * textScore) + (weights.Audio * audioScore);
        double visualPenalty = Py.Sum(findings.Where(r => S(r["modality"]) == "visual").Select(r => S(r["severity"]) switch
        {
            "critical" => 18.0, "major" => 7.0, "minor" => 2.0, _ => 0.0,
        }));
        double score = Py.Max(0.0, primary - Py.Min(25.0, visualPenalty));
        List<Dictionary<string, object?>> vetoes = findings.Where(r => r["veto"] is true).ToList();
        int critical = findings.Count(r => S(r["severity"]) == "critical");
        int major = findings.Count(r => S(r["severity"]) == "major");
        List<object?> rework = MergeIntervals(findings
            .Where(r => r.GetValueOrDefault("suggested_interval") is not null && SeverityRank[S(r["severity"])] >= SeverityRank["major"])
            .Select(r => r["suggested_interval"]));
        List<object?> lowConfidence = findings.Where(r => Finite(r["confidence"]) < learningConfidence).Select(r => r["id"]).ToList();
        bool evidenceComplete = (string)status["text"]! is "available" or "not_applicable"
                                && (!requireAudio || (string)status["audio"]! == "available")
                                && (!requireVisual || (string)status["visual"]! == "available");
        bool passed = evidenceComplete && vetoes.Count == 0 && critical == 0 && major <= 4 && score >= 55.0;
        bool autoLearning = passed && lowConfidence.Count == 0 && findings.All(r => PyObj.Truthy(r.GetValueOrDefault("learnable", false)));
        return new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["timeline_revision"] = string.IsNullOrEmpty(expectedTimelineRevision) ? null : expectedTimelineRevision,
            ["evidence_status"] = status,
            ["audio_coverage"] = audioCoverage,
            ["primary_weights"] = new Dictionary<string, object?> { ["text"] = weights.Text, ["audio"] = weights.Audio },
            ["scores"] = new Dictionary<string, object?>
            {
                ["text"] = Py.Round(textScore, 3), ["audio"] = Py.Round(audioScore, 3),
                ["primary"] = Py.Round(primary, 3), ["final"] = Py.Round(score, 3),
            },
            ["passed"] = passed,
            ["vetoed"] = vetoes.Count > 0,
            ["veto_count"] = (long)vetoes.Count,
            ["critical_issues"] = (long)critical,
            ["major_issues"] = (long)major,
            ["findings"] = findings.Select(f => (object?)f).ToList(),
            ["rework_intervals"] = rework,
            ["low_confidence_findings"] = lowConfidence,
            ["auto_learning_eligible"] = autoLearning,
            ["learning_policy"] = new Dictionary<string, object?>
            {
                ["minimum_confidence"] = learningConfidence,
                ["unverified_observations_are_promoted"] = false,
            },
        };
    }
}
