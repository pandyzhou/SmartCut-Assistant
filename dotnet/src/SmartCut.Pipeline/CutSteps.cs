using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>
/// The deterministic editing steps of the workflow, each the C# twin of an autopilot
/// _WorkflowRun method: the rule editor, boundary refinement, cut-point finalisation and the
/// boundary closure. They take the index and the shared PCM explicitly, so a test can feed
/// them exactly what the Python workflow gets.
/// </summary>
public static class CutSteps
{
    /// <summary>_WorkflowRun.ARTIFACTS, with the editor marked as the C# rule editor (it is not Python's CUT-V3).</summary>
    public static Dictionary<string, object?> Versions() => new()
    {
        ["analyze"] = "INDEX-V2",
        ["writer"] = "SCRIPT-V2",
        ["editor"] = "CUT-DOTNET-RULES-V1",
        ["boundary"] = "BOUNDARY-V2",
        ["director"] = "REVIEW-V4",
        ["transition"] = "TRANSITION-V3",
        ["renderer"] = "RENDER-V3",
        ["finalize"] = "FINAL-V2",
    };

    /// <summary>
    /// The rule editor: keep every spoken stretch, remove each transcript-free stretch at
    /// least cut_strength.no_dialogue_gap_seconds long (pads as silence_trim.trim_no_dialogue).
    /// With no transcript at all the whole material stays, as the Python editor does for
    /// confirmed no-dialogue material.
    /// </summary>
    public static List<Interval> RuleEditorSpans(IndexData data, double keepRatio, Action<string>? log = null)
    {
        double duration = data.Duration;
        List<Interval> segments = data.SegmentIntervals();
        if (segments.Count == 0)
        {
            if (duration <= 0)
            {
                return [];
            }
            log?.Invoke(data.ConfirmedNoDialogue
                ? "确认无对白：保守保留全片，交由声音和关键画面导演审核"
                : "索引里没有台词：保守保留全片");
            return [new Interval(0.0, duration)];
        }
        double gap = CutStrength.NoDialogueGapSeconds(keepRatio);
        var (spans, gaps) = SilenceTrim.TrimNoDialogue([new Interval(0.0, duration)], segments, gap);
        log?.Invoke($"规则剪辑：保留全部台词，删掉 {gaps.Count} 段 ≥{Py.FormatFixed(gap, 1)} 秒的无对白空段（{spans.Count} 段，{Py.FormatFixed(Total(spans) / 60.0, 1)} 分钟）");
        return spans;
    }

    /// <summary>
    /// refine_boundaries: activity on every selected track around each span (speech tracks as
    /// primary evidence, the others as secondary), words and picture changes, through
    /// boundary_refiner.refine_spans. An audio failure only drops the audio evidence.
    /// </summary>
    public static (List<Interval> Spans, List<BoundaryRefinement> Details, Dictionary<string, object?> Summary) RefineBoundaries(
        IndexData data, IReadOnlyList<Interval> spans, string? taskSeed, AudioEvidence? audio, IReadOnlyList<int> selected, Action<string>? log = null)
    {
        List<IndexWord> words = data.Words();
        var speech = data.SpeechTracks(selected).ToHashSet();
        var primary = new List<ActivityInput>();
        var secondary = new List<ActivityInput>();
        string? audioError = null;
        try
        {
            if (audio is not null)
            {
                foreach (int track in selected)
                {
                    string kind = speech.Contains(track) ? "speech" : "audio_event";
                    foreach (Interval span in spans)
                    {
                        List<ActivityInterval> rows = audio.ActivityIntervals(track, Py.Max(0.0, span.Start - 0.80), span.End + 0.95, kind);
                        (speech.Contains(track) ? primary : secondary).AddRange(rows.Select(ToInput));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            audioError = $"{ex.GetType().Name}: {Cut(ex.Message, 160)}";
            log?.Invoke("   边界音频证据暂不可用，保留词级保护：" + audioError);
        }
        List<VisualBoundary> visual = data.VisualBoundaries(spans);
        List<BoundaryRefinement> details = BoundaryRefiner.RefineSpans(
            spans.Select(s => new SemanticSpan(s.Start, s.End)).ToList(),
            words.Select(w => w.ToBoundaryWord()),
            primary,
            SecondaryActivity.FromRows(secondary),
            visual.Select(v => new VisualInput(v.Time, v.Confidence, v.Kind)),
            fps: data.Fps,
            duration: data.Limit,
            taskSeed: taskSeed);
        var summary = new Dictionary<string, object?>
        {
            ["words"] = (long)words.Count,
            ["primary_activity"] = (long)primary.Count,
            ["secondary_activity"] = (long)secondary.Count,
            ["visual_boundaries"] = (long)visual.Count,
            ["audio_error"] = audioError,
        };
        return (details.Select(d => d.FinalInterval).ToList(), details, summary);
    }

    /// <summary>
    /// finalize_cut_points: the seam picker's three-axis re-pick (with the director's model
    /// judging the text across each cut), long silences on the speech track (then a re-pick of
    /// the new seams without the model), the no-dialogue hard limit, the boundary closure, the
    /// no-dialogue mask once more, and the three-axis review that only counts seams over the
    /// limit for the transition stage. Returns the frozen timeline and the cut_final record.
    /// </summary>
    public static (List<Interval> Spans, Dictionary<string, object?> CutFinal) FinalizeCutPoints(
        IndexData data, IReadOnlyList<Interval> input, double keepRatio, AudioEvidence? audio, IReadOnlyList<int> selected,
        List<string> logs, Action<string>? log = null, bool silenceTrim = true, SeamOptions? seam = null)
    {
        var spans = input.Where(s => s.End > s.Start).ToList();
        List<IndexWord> words = data.Words();
        List<Interval> wordSpans = words.Select(w => w.Span).ToList();
        List<int> speech = data.SpeechTracks(selected);
        int speechTrack = speech.Count > 0 ? speech[0] : selected.Count > 0 ? selected[0] : 0;
        double trimmed = 0.0;
        long moved = 0, fallback = 0, semanticRejected = 0, protectedOver = 0;
        bool seamEnabled = seam?.Enabled ?? false;
        IReadOnlyList<object?> segmentRows = PyObj.Items(data.Data.GetValueOrDefault("segments"));
        void AddLog(string message)
        {
            logs.Add(message);
            log?.Invoke("   " + message);
        }

        float[]? pcmCache = null;
        float[] LoadAudio()
        {
            if (pcmCache is not null)
            {
                return pcmCache;
            }
            if (audio is null)
            {
                throw new InvalidOperationException("没有可用的共享音频索引");
            }
            pcmCache = audio.ReviewSamples(speechTrack, 0.0, audio.Duration(speechTrack));
            return pcmCache;
        }

        bool CrossesUnselectedWord(double old, double now)
        {
            double lo = Math.Min(old, now), hi = Math.Max(old, now);
            if (hi - lo <= 0.02)
            {
                return false;
            }
            foreach (Interval word in wordSpans)
            {
                if (Py.Min(hi, word.End) - Py.Max(lo, word.Start) <= 0.025)
                {
                    continue;
                }
                if (word.Start - 0.025 <= old && old <= word.End + 0.025)
                {
                    continue;
                }
                return true;
            }
            return false;
        }

        List<(double, double)> Gaps() => Enumerable.Range(0, spans.Count - 1).Select(i => (spans[i].End, spans[i + 1].Start)).ToList();

        long ApplyCandidates(List<Dictionary<string, object?>> cuts, double minimum)
        {
            long changed = 0;
            for (int index = 0; index < cuts.Count; index++)
            {
                if (cuts[index].GetValueOrDefault("best") is not Dictionary<string, object?> best || index >= spans.Count - 1)
                {
                    continue;
                }
                double oldLeft = spans[index].End, oldRight = spans[index + 1].Start;
                double leftEnd = (double)best["left_t"]!, rightStart = (double)best["right_t"]!;
                if (Math.Abs(leftEnd - oldLeft) < 0.02 && Math.Abs(rightStart - oldRight) < 0.02)
                {
                    continue;
                }
                if (leftEnd - spans[index].Start < minimum || spans[index + 1].End - rightStart < minimum || rightStart <= leftEnd + 0.2)
                {
                    continue;
                }
                if (CrossesUnselectedWord(oldLeft, leftEnd) || CrossesUnselectedWord(oldRight, rightStart))
                {
                    semanticRejected++;
                    continue;
                }
                spans[index] = new Interval(spans[index].Start, leftEnd);
                spans[index + 1] = new Interval(rightStart, spans[index + 1].End);
                changed++;
                double Num(string key) => PyObj.Truthy(best.GetValueOrDefault(key)) ? PyObj.Float(best[key])!.Value : 0.0;
                AddLog($"切点重选：{Py.FormatFixed(oldLeft, 2)}→{Py.FormatFixed(oldRight, 2)} 改为 {Py.FormatFixed(leftEnd, 2)}→{Py.FormatFixed(rightStart, 2)}"
                       + $"（能量{Py.FormatFixed(Num("energy_gap"), 1)}dB/音色{Py.FormatFixed(Num("tone_gap_hz"), 0)}Hz/形状{Py.FormatFixed(Num("shape_rms"), 1)}dB）");
            }
            moved += changed;
            return changed;
        }

        if (seamEnabled && spans.Count > 1)
        {
            try
            {
                float[] pcm = LoadAudio();
                Func<string, string, string> chat = seam!.Chat ?? throw new InvalidOperationException(seam.ChatUnavailable ?? "没有可用的大模型");
                List<Dictionary<string, object?>> cuts = SeamPicker.PickCuts(segmentRows, pcm, Gaps(), wordSpans, chat, AudioEvidence.SampleRate, seam.Weights);
                ApplyCandidates(cuts, 0.5);
                fallback = cuts.Count(row => row.GetValueOrDefault("best") is Dictionary<string, object?> best && PyObj.Truthy(best.GetValueOrDefault("fallback")));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not SmartCut.Llm.ApiRequestException)
            {
                AddLog("切点重选跳过：" + Cut(ex.Message, 100));
            }
        }
        if (semanticRejected > 0)
        {
            AddLog($"内容保护：{semanticRejected} 个波形候选跨过其他台词，保持模型/导演切点");
        }

        if (silenceTrim && spans.Count > 0)
        {
            try
            {
                float[] pcm = LoadAudio();
                double before = Total(spans);
                var (trimmedSpans, silences) = SilenceTrim.Trim(pcm, spans, wordSpans, sampleRate: AudioEvidence.SampleRate);
                if (silences.Count > 0)
                {
                    double total = Py.Sum(silences.Select(s => s.End - s.Start));
                    AddLog($"   停顿空段：{silences.Count} 段，共 {Py.FormatFixed(total, 1)} 秒（两端各留 {Py.FormatFixed(SilenceTrim.EdgePad, 1)} 秒气口）");
                    double removed = 0.0;
                    foreach (Interval silence in silences)
                    {
                        foreach (Interval span in spans)
                        {
                            double lo = Py.Max(span.Start, silence.Start + SilenceTrim.EdgePad);
                            double hi = Py.Min(span.End, silence.End - SilenceTrim.EdgePad);
                            if (hi > lo)
                            {
                                removed += hi - lo;
                            }
                        }
                    }
                    AddLog($"   实际删掉 {Py.FormatFixed(removed, 1)} 秒（成片 {Py.FormatFixed(before, 1)} → {Py.FormatFixed(Total(trimmedSpans), 1)} 秒）");
                }
                spans = trimmedSpans;
                double after = Total(spans);
                trimmed = Py.Max(0.0, before - after);
                if (trimmed > 0.0 && spans.Count > 1 && seamEnabled)
                {
                    long extra = ApplyCandidates(SeamPicker.PickCuts(segmentRows, pcm, Gaps(), wordSpans, null, AudioEvidence.SampleRate, seam!.Weights), 0.3);
                    if (extra > 0)
                    {
                        log?.Invoke($"   停顿后三轴重选：{extra} 处");
                    }
                }
                if (silences.Count > 0 && trimmed > 0.0)
                {
                    log?.Invoke($"   停顿空段：{silences.Count} 段，成片缩短 {Py.FormatFixed(trimmed, 1)} 秒");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AddLog("停顿空段跳过：" + Cut(ex.Message, 100));
            }
        }

        double gapLimit = CutStrength.NoDialogueGapSeconds(keepRatio);
        List<Interval> segments = data.SegmentIntervals();
        if (spans.Count > 0 && data.HasSegments)
        {
            double before = Total(spans);
            (spans, List<Interval> gaps) = NoDialogue(spans, segments, gapLimit, AddLog);
            double after = Total(spans);
            if (gaps.Count > 0 && before > after)
            {
                trimmed += before - after;
                log?.Invoke($"   无对白硬约束：最终时间轴缩短 {Py.FormatFixed(before - after, 1)} 秒，不用空段凑比例");
            }
        }

        List<Interval> reselect = spans.ToList();
        var (closed, closure) = CloseTimelineBoundaries(data, spans, words, audio, selected, logs, [], log);
        spans = closed;
        string closedRevision = SpanGuards.TimelineRevision(spans);
        string closureRevision = PyObj.Truthy(closure.GetValueOrDefault("timeline_revision")) ? PyObj.Str(closure["timeline_revision"]) : closedRevision;
        if (spans.Count > 0 && data.HasSegments)
        {
            double before = Total(spans);
            (spans, List<Interval> gaps) = NoDialogue(spans, segments, gapLimit, AddLog);
            double after = Total(spans);
            if (gaps.Count > 0 && before > after)
            {
                trimmed += before - after;
                log?.Invoke($"   最终无对白遮罩：再次移除 {Py.FormatFixed(before - after, 1)} 秒，时间轴已冻结");
            }
        }
        string delivered = SpanGuards.TimelineRevision(spans);
        string revision;
        if (delivered == closedRevision)
        {
            revision = closureRevision;
        }
        else
        {
            revision = delivered;
            closure["timeline_revision"] = revision;
        }
        // The three-axis scores only steer the transition choice; they never overrule word, sentence or waveform protection.
        if (spans.Count > 1)
        {
            try
            {
                float[] pcm = LoadAudio();
                for (int index = 0; index < spans.Count - 1; index++)
                {
                    Dictionary<string, object?> axes = SeamPicker.SeamAxes(pcm, spans[index].End, spans[index + 1].Start, AudioEvidence.SampleRate);
                    if (Coords.Combine(Coords.EnergyGrade(axes["energy_db"]), Coords.ToneGrade(axes["tone_hz"]), Coords.ShapeGrade(axes["shape_db"])) == "over")
                    {
                        protectedOver++;
                    }
                }
                if (protectedOver > 0)
                {
                    AddLog($"三轴复核：{protectedOver} 处超标，保留语义安全切点并交给转场处理");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AddLog("三轴复核跳过：" + Cut(ex.Message, 80));
            }
        }
        var cutFinal = new Dictionary<string, object?>
        {
            ["finalized"] = true,
            ["moved"] = moved,
            ["trimmed_seconds"] = Py.Round(trimmed, 3),
            ["reverts"] = 0L,
            ["protected_over"] = protectedOver,
            ["fallback"] = fallback,
            ["semantic_rejected"] = semanticRejected,
            ["speech_track"] = (long)speechTrack,
            ["reselect_spans"] = reselect.Select(s => (object?)new List<object?> { Py.Round(s.Start, 3), Py.Round(s.End, 3) }).ToList(),
            ["segments"] = (long)spans.Count,
            ["duration"] = Py.Round(Total(spans), 6),
            ["timeline_revision"] = revision,
            ["boundary_closure"] = closure,
        };
        return (spans, cutFinal);
    }

    /// <summary>
    /// close_timeline_boundaries: word guard, sentence guard, waveform edges on the speech
    /// tracks, the word guard again, then frame alignment, in that order, so the reviewed
    /// timeline is the rendered one.
    /// </summary>
    public static (List<Interval> Spans, Dictionary<string, object?> Closure) CloseTimelineBoundaries(
        IndexData data, IReadOnlyList<Interval> input, IReadOnlyList<IndexWord> words, AudioEvidence? audio, IReadOnlyList<int> selected,
        List<string> logs, List<Dictionary<string, object?>> modifications, Action<string>? log = null)
    {
        void AddLog(string message)
        {
            logs.Add(message);
            log?.Invoke("   " + message);
        }
        double limit = data.Limit;
        string beforeRevision = SpanGuards.TimelineRevision(input);
        List<Interval> wordSpans = words.Select(w => w.Span).ToList();
        var (spans, initialSnaps) = SpanGuards.WordSafeSpans(input, wordSpans, duration: limit);
        if (initialSnaps.Count > 0)
        {
            double gained = Gained(initialSnaps);
            AddLog($"刀口收口：{initialSnaps.Count} 处切口落在字中间，已收到字边界（成片 {Signed(gained)} 秒）");
            modifications.Add(new Dictionary<string, object?>
            {
                ["source"] = "word_safe_boundary", ["round"] = "final",
                ["snapped"] = (long)initialSnaps.Count, ["gained_seconds"] = Py.Round(gained, 3),
            });
        }

        (spans, SentenceStats sentence) = SpanGuards.SentenceSafeSpans(spans, data.SegmentIntervals(), duration: limit);
        if (sentence.Expanded > 0 || sentence.Dropped > 0)
        {
            AddLog($"句级收口：补全 {sentence.Expanded} 句、去掉 {sentence.Dropped} 处半句碎片（成片 {Signed(sentence.After - sentence.Before)} 秒）");
            modifications.Add(new Dictionary<string, object?>
            {
                ["source"] = "sentence_safe_boundary", ["round"] = "final",
                ["expanded"] = (long)sentence.Expanded, ["dropped"] = (long)sentence.Dropped,
                ["gained_seconds"] = Py.Round(sentence.After - sentence.Before, 3),
            });
        }

        List<SnapChange> waveformChanges = [];
        List<int> waveformTracks = [];
        string? waveformError = null;
        try
        {
            (spans, waveformChanges, waveformTracks) = WaveformEdgeSpans(data, spans, wordSpans, audio, selected);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            waveformError = $"{ex.GetType().Name}: {Cut(ex.Message, 160)}";
            AddLog("波形边缘吸附跳过：" + waveformError);
        }
        if (waveformChanges.Count > 0)
        {
            double delta = Py.Sum(waveformChanges.Select(c => (c.After.End - c.After.Start) - (c.Before.End - c.Before.Start)));
            AddLog($"波形边缘：{waveformChanges.Count} 段已按{string.Join("/", waveformTracks.Select(t => $"A{t + 1}"))}的真实起音/尾音吸附（成片 {Signed(delta)} 秒）");
            modifications.Add(new Dictionary<string, object?>
            {
                ["source"] = "waveform_edge_boundary", ["round"] = "final",
                ["snapped"] = (long)waveformChanges.Count,
                ["tracks"] = waveformTracks.Select(t => (object?)(long)t).ToList(),
                ["gained_seconds"] = Py.Round(delta, 3),
            });
        }

        (spans, List<SpanChange> finalSnaps) = SpanGuards.WordSafeSpans(spans, wordSpans, duration: limit);
        if (finalSnaps.Count > 0)
        {
            double gained = Gained(finalSnaps);
            AddLog($"刀口保护：{finalSnaps.Count} 处波形边缘触到字内，已向外收到字边界（成片 {Signed(gained)} 秒）");
            modifications.Add(new Dictionary<string, object?>
            {
                ["source"] = "word_safe_boundary", ["round"] = "final",
                ["snapped"] = (long)finalSnaps.Count, ["gained_seconds"] = Py.Round(gained, 3),
            });
        }

        List<Interval> frameSafe = SpanGuards.FrameSafeSpans(spans, data.Fps, limit);
        bool frameAligned = SpanGuards.TimelineRevision(frameSafe) != SpanGuards.TimelineRevision(spans);
        spans = frameSafe;
        if (frameAligned)
        {
            modifications.Add(new Dictionary<string, object?>
            {
                ["source"] = "frame_safe_boundary", ["round"] = "final", ["aligned"] = (long)spans.Count,
            });
        }
        string revision = SpanGuards.TimelineRevision(spans);
        var closure = new Dictionary<string, object?>
        {
            ["before_revision"] = beforeRevision,
            ["timeline_revision"] = revision,
            ["changed"] = revision != beforeRevision,
            ["sentence"] = new Dictionary<string, object?>
            {
                ["expanded"] = (long)sentence.Expanded, ["dropped"] = (long)sentence.Dropped,
                ["before"] = sentence.Before, ["after"] = sentence.After,
            },
            ["word_snaps"] = (long)(initialSnaps.Count + finalSnaps.Count),
            ["waveform_snaps"] = (long)waveformChanges.Count,
            ["waveform_tracks"] = waveformTracks.Select(t => (object?)(long)t).ToList(),
            ["waveform_error"] = waveformError,
            ["frame_aligned"] = frameAligned,
            ["breath_pads"] = 0L,
        };
        return (spans, closure);
    }

    /// <summary>
    /// waveform_edge_spans: speech-track activity in a ±0.8 s window around every cut (one
    /// row per track and time, the most confident kept), then snap_spans_to_activity_edges
    /// with the words as hard guards.
    /// </summary>
    public static (List<Interval> Spans, List<SnapChange> Changes, List<int> Tracks) WaveformEdgeSpans(
        IndexData data, IReadOnlyList<Interval> spans, IReadOnlyList<Interval> words, AudioEvidence? audio, IReadOnlyList<int> selected)
    {
        List<int> tracks = data.SpeechTracks(selected);
        if (tracks.Count == 0)
        {
            return (spans.ToList(), [], []);
        }
        if (audio is null)
        {
            return (spans.ToList(), [], tracks);
        }
        var config = new WaveformEdgeConfig(SearchSeconds: 0.80, PrerollSeconds: 0.040, PostrollSeconds: 0.070);
        double search = config.SearchSeconds;
        double limit = data.Limit;
        var windows = new SortedSet<(double Lo, double Hi)>();
        foreach (Interval span in spans)
        {
            foreach (double boundary in new[] { span.Start, span.End })
            {
                double lo = Py.Max(0.0, boundary - search);
                double hi = limit != 0.0 ? Py.Min(limit, boundary + search) : boundary + search;
                if (hi > lo)
                {
                    windows.Add((Py.Round(lo, 6), Py.Round(hi, 6)));
                }
            }
        }
        var activity = new List<ActivityInterval>();
        foreach (int track in tracks)
        {
            foreach (var (lo, hi) in windows)
            {
                activity.AddRange(audio.ActivityIntervals(track, lo, hi, "speech"));
            }
        }
        var unique = new Dictionary<(string Track, double Start, double End), ActivityInterval>();
        foreach (ActivityInterval row in activity)
        {
            var key = (row.Track ?? "", Py.Round(row.Start, 6), Py.Round(row.End, 6));
            if (!unique.TryGetValue(key, out ActivityInterval? previous) || row.Confidence > previous.Confidence)
            {
                unique[key] = row;
            }
        }
        var ordered = unique.Keys
            .OrderBy(k => k.Track, PyText.CodePointOrder)
            .ThenBy(k => k.Start)
            .ThenBy(k => k.End)
            .Select(k => ToInput(unique[k]))
            .ToList();
        var (snapped, changes) = BoundaryRefiner.SnapSpansToActivityEdges(
            spans, ordered, words, limit != 0.0 ? limit : (double?)null, config);
        return (snapped, changes, tracks);
    }

    private static (List<Interval>, List<Interval>) NoDialogue(List<Interval> spans, List<Interval> segments, double minGap, Action<string> addLog)
    {
        var (result, gaps) = SilenceTrim.TrimNoDialogue(spans, segments, minGap);
        if (gaps.Count > 0)
        {
            double before = Py.Sum(spans.Select(s => s.End - s.Start));
            double after = Py.Sum(result.Select(s => s.End - s.Start));
            if (before - after > 0.0)
            {
                addLog($"   无对白长段：{gaps.Count} 段，删掉 {Py.FormatFixed(before - after, 1)} 秒（阈值 {Py.FormatFixed(minGap, 1)} 秒）");
            }
        }
        return (result, gaps);
    }

    private static ActivityInput ToInput(ActivityInterval row) => new(row.Start, row.End, row.Confidence, row.Track, row.Kind, row.Source);

    private static double Gained(IEnumerable<SpanChange> changes) =>
        Py.Sum(changes.Select(c => (c.NewEnd - c.NewStart) - (c.OldEnd - c.OldStart)));

    internal static double Total(IEnumerable<Interval> spans) => Py.Sum(spans.Select(s => s.End - s.Start));

    /// <summary>Python "%+.1f".</summary>
    internal static string Signed(double value)
    {
        string text = Py.FormatFixed(value, 1);
        return text.StartsWith('-') ? text : "+" + text;
    }

    internal static string Cut(string text, int length) => text.Length > length ? text[..length] : text;
}

/// <summary>
/// The seam picker's settings for one finalisation: seam_pick_enabled, the director's model as
/// (system, question) → answer (null with the reason when there is none — then the first pick
/// is skipped, as Python's failing model server skips it) and decision.json's rank weights.
/// </summary>
public sealed record SeamOptions(bool Enabled, Func<string, string, string>? Chat, string? ChatUnavailable, (double Semantic, double Axes) Weights);
