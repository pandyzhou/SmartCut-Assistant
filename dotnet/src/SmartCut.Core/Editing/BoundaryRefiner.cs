namespace SmartCut.Core.Editing;

/// <summary>
/// Deterministic, conservative edit-boundary refinement (boundary_refiner.py). The model only
/// nominates what to keep; word timestamps, audio activity and picture boundaries decide how
/// much surrounding material stays, and a kept span is never shrunk.
/// </summary>
public static class BoundaryRefiner
{
    private static readonly HashSet<string> ExpressiveSecondaryKinds = ["breath", "laughter", "laugh", "emotion", "prosody"];

    /// <summary>
    /// RMS activity of mono PCM (detect_activity_intervals): 20 ms frames every 10 ms, active
    /// above min(peak − 3 dB, noise + 8 dB) where noise and peak are the 20th and 95th
    /// percentile; nothing when the signal is flat. Times rounded to 1 ns, confidence to 1e-6.
    /// </summary>
    public static List<ActivityInterval> DetectActivityIntervals(
        ReadOnlySpan<float> samples,
        int sampleRate,
        BoundaryConfig? config = null,
        string track = "primary",
        string kind = "speech")
    {
        BoundaryConfig cfg = config ?? BoundaryConfig.Default;
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "sample_rate must be positive");
        }
        var result = new List<ActivityInterval>();
        if (samples.Length == 0)
        {
            return result;
        }
        int win = Math.Max(1, (int)Math.Round(sampleRate * cfg.ActivityFrameMs / 1000.0, MidpointRounding.ToEven));
        int hop = Math.Max(1, (int)Math.Round(sampleRate * cfg.ActivityHopMs / 1000.0, MidpointRounding.ToEven));
        float[] audio = new float[Math.Max(samples.Length, win)];
        samples.CopyTo(audio);
        int count = 1 + ((audio.Length - win) / hop);
        var db = new double[count];
        for (int i = 0; i < count; i++)
        {
            double sum = 0;
            int offset = i * hop;
            for (int j = 0; j < win; j++)
            {
                double sample = audio[offset + j];
                sum += sample * sample;
            }
            double rms = Math.Sqrt((sum / win) + 1e-12);
            db[i] = 20.0 * Math.Log10(Math.Max(rms, 1e-6));
        }
        double noise = Percentile(db, 20.0);
        double peak = Percentile(db, 95.0);
        double threshold = Py.Min(peak - 3.0, noise + cfg.ActivityMarginDb);
        bool anyActive = db.Any(value => value >= threshold);
        if (!anyActive || peak - noise < 3.0)
        {
            return result;
        }

        var raw = new List<(double Start, double End, double Confidence)>();
        int begin = -1;
        for (int index = 0; index <= count; index++)
        {
            bool active = index < count && db[index] >= threshold;
            if (active && begin < 0)
            {
                begin = index;
            }
            else if (!active && begin >= 0)
            {
                int endIndex = index - 1;
                double startTime = (double)(hop * begin) / sampleRate;
                double endTime = Py.Min((double)audio.Length / sampleRate, (double)((hop * endIndex) + win) / sampleRate);
                double segmentPeak = db[begin];
                for (int k = begin + 1; k < index; k++)
                {
                    segmentPeak = Math.Max(segmentPeak, db[k]);
                }
                double confidence = Py.Min(1.0, Py.Max(0.0, ((segmentPeak - threshold) / 20.0) + 0.5));
                raw.Add((startTime, endTime, confidence));
                begin = -1;
            }
        }

        var joined = new List<(double Start, double End, double Confidence)>();
        foreach (var (start, end, confidence) in raw)
        {
            if (joined.Count > 0 && start - joined[^1].End <= cfg.ActivityJoinSeconds)
            {
                joined[^1] = (joined[^1].Start, end, Py.Max(joined[^1].Confidence, confidence));
            }
            else
            {
                joined.Add((start, end, confidence));
            }
        }
        foreach (var (start, end, confidence) in joined)
        {
            if (end - start >= cfg.ActivityMinSeconds)
            {
                result.Add(new ActivityInterval(RoundTime(start), RoundTime(end), Py.Round(confidence, 6), track, kind, "energy"));
            }
        }
        return result;
    }

    /// <summary>numpy.percentile with the default linear method.</summary>
    internal static double Percentile(double[] values, double q)
    {
        double[] sorted = (double[])values.Clone();
        Array.Sort(sorted);
        int n = sorted.Length;
        double quantile = q / 100.0;
        double virtualIndex = (n * quantile) + (1.0 + (quantile * -1.0)) - 1.0;
        if (virtualIndex >= n - 1)
        {
            return sorted[n - 1];
        }
        if (virtualIndex < 0)
        {
            return sorted[0];
        }
        double previous = Math.Floor(virtualIndex);
        int lo = (int)previous;
        double gamma = virtualIndex - previous;
        double a = sorted[lo];
        double b = sorted[lo + 1];
        double diff = b - a;
        return gamma >= 0.5 ? b - (diff * (1 - gamma)) : a + (diff * gamma);
    }

    /// <summary>
    /// Moves cut points onto the speech track's RMS edges within a small window
    /// (snap_spans_to_activity_edges), with word timestamps as hard guards: silence at the
    /// edges goes, retained speech is never clipped and no deleted gap is crossed.
    /// </summary>
    public static (List<Interval> Spans, List<SnapChange> Changes) SnapSpansToActivityEdges(
        IEnumerable<Interval> spans,
        IEnumerable<ActivityInput>? activity,
        IEnumerable<Interval>? words = null,
        double? duration = null,
        WaveformEdgeConfig? config = null)
    {
        WaveformEdgeConfig cfg = config ?? new WaveformEdgeConfig();
        double? timelineEnd = duration is double d && double.IsFinite(d) ? d : null;
        if (timelineEnd is <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "duration must be positive");
        }

        var rows = new List<double[]>();
        foreach (Interval span in spans)
        {
            if (!TryBounds(span.Start, span.End, out double start, out double end))
            {
                continue;
            }
            if (timelineEnd is double limit)
            {
                end = Py.Min(end, limit);
            }
            if (end > start)
            {
                rows.Add([start, end]);
            }
        }
        rows = rows.OrderBy(r => r[0]).ThenBy(r => r[1]).ToList();
        List<ActivityInterval> activities = NormaliseActivity(activity, "primary", "speech");
        var changes = new List<SnapChange>();
        if (rows.Count == 0 || activities.Count == 0)
        {
            return (rows.Select(r => new Interval(r[0], r[1])).ToList(), changes);
        }

        var wordRows = new List<Interval>();
        foreach (Interval word in words ?? Array.Empty<Interval>())
        {
            if (TryBounds(word.Start, word.End, out double start, out double end))
            {
                wordRows.Add(new Interval(start, end));
            }
        }
        wordRows = AutoCut.Sorted(wordRows).ToList();

        double search = Py.Max(0.0, cfg.SearchSeconds);
        double preroll = Py.Max(0.0, cfg.PrerollSeconds);
        double postroll = Py.Max(0.0, cfg.PostrollSeconds);
        double wordGuard = Py.Max(0.0, cfg.WordGuardSeconds);
        double minimum = Py.Max(0.0, cfg.MinimumSpanSeconds);

        ActivityInterval? Pick(double boundary, bool atStart, List<Interval> retained)
        {
            // An edge exactly at the search-window border means the signal stayed active for the
            // whole probe: there is no observed onset/offset to snap to.
            double observedLimit = Py.Max(0.0, search - 0.02);
            var candidates = activities
                .Where(row => Math.Abs((atStart ? row.Start : row.End) - boundary) <= observedLimit)
                .ToList();
            if (candidates.Count == 0)
            {
                return null;
            }
            if (retained.Count > 0)
            {
                Interval anchor = atStart ? retained[0] : retained[^1];
                var anchored = candidates
                    .Where(row => row.End >= anchor.Start - 0.08 && row.Start <= anchor.End + 0.08)
                    .ToList();
                if (anchored.Count > 0)
                {
                    // Several selected microphone tracks may hold the same utterance: keep the outer edge.
                    return atStart ? FirstMin(anchored, (x, y) => x.Start < y.Start) : FirstMin(anchored, (x, y) => x.End > y.End);
                }
            }
            return FirstMin(candidates, (x, y) =>
            {
                double dx = Math.Abs((atStart ? x.Start : x.End) - boundary);
                double dy = Math.Abs((atStart ? y.Start : y.End) - boundary);
                if (dx != dy)
                {
                    return dx < dy;
                }
                if (x.Confidence != y.Confidence)
                {
                    return -x.Confidence < -y.Confidence;
                }
                if (x.Start != y.Start)
                {
                    return x.Start < y.Start;
                }
                return x.End < y.End;
            });
        }

        var originals = rows.Select(r => (Start: r[0], End: r[1])).ToList();
        for (int index = 0; index < rows.Count; index++)
        {
            double[] row = rows[index];
            double oldStart = row[0];
            double oldEnd = row[1];
            var retained = wordRows.Where(w => w.End > oldStart && w.Start < oldEnd).ToList();
            ActivityInterval? startActivity = Pick(oldStart, true, retained);
            ActivityInterval? endActivity = Pick(oldEnd, false, retained);

            double newStart = oldStart;
            if (startActivity is not null)
            {
                newStart = Py.Max(0.0, startActivity.Start - preroll);
                if (retained.Count > 0)
                {
                    newStart = Py.Min(newStart, retained[0].Start - wordGuard);
                }
                newStart = Py.Max(0.0, newStart);
            }

            double newEnd = oldEnd;
            if (endActivity is not null)
            {
                newEnd = endActivity.End + postroll;
                if (retained.Count > 0)
                {
                    newEnd = Py.Max(newEnd, retained[^1].End + wordGuard);
                }
                if (timelineEnd is double limit)
                {
                    newEnd = Py.Min(limit, newEnd);
                }
            }

            // Every original gap is a deletion the model chose: an energy edge may approach it,
            // but not cross into the neighbouring span and merge the deletion away.
            if (index > 0 && newStart <= originals[index - 1].End + 1e-9)
            {
                newStart = oldStart;
                startActivity = null;
            }
            if (index + 1 < originals.Count && newEnd >= originals[index + 1].Start - 1e-9)
            {
                newEnd = oldEnd;
                endActivity = null;
            }
            if (newEnd - newStart < minimum)
            {
                newStart = oldStart;
                newEnd = oldEnd;
            }
            row[0] = newStart;
            row[1] = newEnd;
            if (Math.Abs(newStart - oldStart) > 1e-9 || Math.Abs(newEnd - oldEnd) > 1e-9)
            {
                changes.Add(new SnapChange(
                    index,
                    new Interval(RoundTime(oldStart), RoundTime(oldEnd)),
                    new Interval(RoundTime(newStart), RoundTime(newEnd)),
                    startActivity,
                    endActivity));
            }
        }

        var merged = new List<double[]>();
        foreach (double[] row in rows.OrderBy(r => r[0]).ThenBy(r => r[1]))
        {
            if (merged.Count > 0 && row[0] <= merged[^1][1])
            {
                merged[^1][1] = Py.Max(merged[^1][1], row[1]);
            }
            else
            {
                merged.Add([row[0], row[1]]);
            }
        }
        return (merged.Select(r => new Interval(RoundTime(r[0]), RoundTime(r[1]))).ToList(), changes);
    }

    /// <summary>
    /// Refines one semantic span (refine_span): the words inside it are protected with guards,
    /// connected speech and short secondary events (breaths, laughter) around it are kept,
    /// picture boundaries close by are honoured, and the result is aligned outward to whole
    /// frames. Throws where Python raises ValueError.
    /// </summary>
    public static BoundaryRefinement RefineSpan(
        SemanticSpan semanticSpan,
        IEnumerable<BoundaryWord>? words = null,
        IEnumerable<ActivityInput>? primaryActivity = null,
        SecondaryActivity? secondaryActivity = null,
        IEnumerable<VisualInput>? visualBoundaries = null,
        double fps = 30.0,
        double? duration = null,
        string? taskSeed = null,
        BoundaryConfig? config = null,
        int? sourceIndex = null)
    {
        BoundaryConfig cfg = config ?? BoundaryConfig.Default;
        if (fps <= 0.0 || !double.IsFinite(fps))
        {
            throw new ArgumentOutOfRangeException(nameof(fps), "fps must be positive and finite");
        }
        if (!TryBounds(semanticSpan.Start, semanticSpan.End, out double originalStart, out double originalEnd))
        {
            throw new ArgumentException("boundary interval must have finite start < end", nameof(semanticSpan));
        }
        double? durationValue = duration is double d && double.IsFinite(d) ? d : null;
        if (durationValue is <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "duration must be positive");
        }
        double timelineEnd = durationValue ?? double.PositiveInfinity;
        double semanticConfidence = Confidence(semanticSpan.Confidence, 0.75);

        var selectedWords = new List<RequiredWord>();
        foreach (BoundaryWord word in words ?? Array.Empty<BoundaryWord>())
        {
            if (!TryBounds(word.Start, word.End, out double start, out double end))
            {
                continue;
            }
            if (end > originalStart && start < originalEnd && word.Required)
            {
                selectedWords.Add(new RequiredWord(start, end, word.Text, Confidence(word.Confidence, 0.5), word.Track ?? "primary"));
            }
        }
        selectedWords = selectedWords
            .OrderBy(w => w.Start)
            .ThenBy(w => w.End)
            .ThenBy(w => w.Text, StringComparer.Ordinal)
            .ToList();

        double coreStart;
        double coreEnd;
        double wordConfidence;
        if (selectedWords.Count > 0)
        {
            coreStart = Py.Min(originalStart, selectedWords[0].Start);
            coreEnd = Py.Max(originalEnd, selectedWords[^1].End);
            double total = 0;
            foreach (RequiredWord word in selectedWords)
            {
                total += word.Confidence;
            }
            wordConfidence = total / selectedWords.Count;
        }
        else
        {
            coreStart = originalStart;
            coreEnd = originalEnd;
            wordConfidence = 0.45;
        }

        double searchStart = Py.Max(0.0, Py.Min(originalStart, coreStart) - cfg.SearchLead);
        double searchEnd = Py.Min(timelineEnd, Py.Max(originalEnd, coreEnd) + cfg.SearchTrail);
        double protectionStart = Py.Max(searchStart, coreStart - cfg.WordGuardBefore);
        double protectionEnd = Py.Min(searchEnd, coreEnd + cfg.WordGuardAfter);
        double combinedConfidence = Py.Min(1.0, Py.Max(0.0, (0.55 * semanticConfidence) + (0.45 * wordConfidence)));
        bool lowConfidence = combinedConfidence < cfg.LowConfidenceThreshold;
        double preroll = lowConfidence ? cfg.LowConfidencePreroll : cfg.NormalPreroll;
        double postroll = lowConfidence ? cfg.LowConfidencePostroll : cfg.NormalPostroll;
        double finalStart = Py.Max(searchStart, Py.Min(originalStart, protectionStart) - preroll);
        double finalEnd = Py.Min(searchEnd, Py.Max(originalEnd, protectionEnd) + postroll);
        var reasons = new List<string>
        {
            "semantic_span_preserved",
            selectedWords.Count > 0 ? "word_core_protected" : "word_evidence_missing",
        };
        if (lowConfidence)
        {
            reasons.Add("low_confidence_keep_more");
        }

        List<ActivityInterval> primary = NormaliseActivity(primaryActivity, "primary", "speech");
        List<ActivityInterval> secondary = NormaliseSecondary(secondaryActivity);
        (finalStart, finalEnd, List<ActivityInterval> primaryUsed) =
            ConnectedUnion(finalStart, finalEnd, primary, cfg.PrimaryJoinGap, searchStart, searchEnd);
        if (primaryUsed.Count > 0)
        {
            reasons.Add("primary_audio_activity_preserved");
        }
        var (secondaryEligible, secondaryRejected) =
            EligibleSecondaryActivity(secondary, finalStart, finalEnd, searchStart, searchEnd, cfg);
        (finalStart, finalEnd, List<ActivityInterval> secondaryUsed) =
            ConnectedUnion(finalStart, finalEnd, secondaryEligible, cfg.SecondaryJoinGap, searchStart, searchEnd);
        if (secondaryUsed.Count > 0)
        {
            reasons.Add("audio_event_tail_preserved");
            if (secondaryUsed.Any(row => ExpressiveSecondaryKinds.Contains(row.Kind.ToLowerInvariant())))
            {
                reasons.Add("breath_laughter_or_emotion_preserved");
            }
        }
        if (secondaryRejected.Count > 0)
        {
            reasons.Add("continuous_or_distant_secondary_audio_ignored");
        }

        bool covered = primary.Any(row => row.Start <= searchStart + (1.0 / fps) && row.End >= searchEnd - (1.0 / fps));
        if (covered)
        {
            finalStart = searchStart;
            finalEnd = searchEnd;
            reasons.Add("no_silence_conservative_fallback");
        }

        var visuals = VisualRows(visualBoundaries).Where(row => row.Confidence >= cfg.VisualMinConfidence).ToList();
        var startCandidates = visuals
            .Where(row => searchStart <= row.Time && row.Time <= finalStart && finalStart - row.Time <= cfg.VisualSnapLimit)
            .ToList();
        var endCandidates = visuals
            .Where(row => finalEnd <= row.Time && row.Time <= searchEnd && row.Time - finalEnd <= cfg.VisualSnapLimit)
            .ToList();
        var visualUsed = new List<VisualBoundary>();
        if (startCandidates.Count > 0)
        {
            // The latest boundary before the cut, the most confident on a tie.
            VisualBoundary selected = FirstMin(startCandidates, (x, y) =>
                x.Time != y.Time ? x.Time > y.Time : x.Confidence > y.Confidence);
            finalStart = selected.Time;
            visualUsed.Add(selected);
            reasons.Add("visual_start_boundary_kept");
        }
        if (endCandidates.Count > 0)
        {
            VisualBoundary selected = FirstMin(endCandidates, (x, y) =>
                x.Time != y.Time ? x.Time < y.Time : -x.Confidence < -y.Confidence);
            finalEnd = selected.Time;
            visualUsed.Add(selected);
            reasons.Add("visual_end_boundary_kept");
        }

        finalStart = Py.Max(0.0, FrameFloor(Py.Min(Py.Min(finalStart, protectionStart), coreStart), fps));
        finalEnd = Py.Min(timelineEnd, FrameCeil(Py.Max(Py.Max(finalEnd, protectionEnd), coreEnd), fps));
        if (finalEnd <= finalStart)
        {
            throw new InvalidOperationException("refined span collapsed after frame alignment");
        }
        reasons.Add("frame_safe_start_floor_end_ceil");

        var evidence = primaryUsed.Concat(secondaryUsed).Select(row => row.Confidence)
            .Concat(visualUsed.Select(row => row.Confidence))
            .ToList();
        double boundaryConfidence;
        if (evidence.Count > 0)
        {
            double total = 0;
            foreach (double value in evidence)
            {
                total += value;
            }
            boundaryConfidence = (0.7 * combinedConfidence) + (0.3 * (total / evidence.Count));
        }
        else
        {
            boundaryConfidence = combinedConfidence * 0.85;
        }

        return new BoundaryRefinement(
            sourceIndex is int index ? new List<int> { index } : new List<int>(),
            new Interval(RoundTime(originalStart), RoundTime(originalEnd)),
            new Interval(RoundTime(searchStart), RoundTime(searchEnd)),
            new Interval(RoundTime(coreStart), RoundTime(coreEnd)),
            new Interval(RoundTime(protectionStart), RoundTime(protectionEnd)),
            new Interval(RoundTime(finalStart), RoundTime(finalEnd)),
            Py.Round(Py.Min(1.0, Py.Max(0.0, boundaryConfidence)), 6),
            lowConfidence,
            DistinctInOrder(reasons),
            selectedWords,
            primaryUsed,
            secondaryUsed,
            visualUsed,
            fps,
            taskSeed,
            cfg);
    }

    /// <summary>
    /// Refines every span of a timeline and merges the refined spans that now overlap
    /// (refine_spans), ordered by their final interval.
    /// </summary>
    public static List<BoundaryRefinement> RefineSpans(
        IReadOnlyList<SemanticSpan> semanticSpans,
        IEnumerable<BoundaryWord>? words = null,
        IEnumerable<ActivityInput>? primaryActivity = null,
        SecondaryActivity? secondaryActivity = null,
        IEnumerable<VisualInput>? visualBoundaries = null,
        double fps = 30.0,
        double? duration = null,
        string? taskSeed = null,
        BoundaryConfig? config = null)
    {
        BoundaryConfig cfg = config ?? BoundaryConfig.Default;
        var wordRows = (words ?? Array.Empty<BoundaryWord>()).ToList();
        var primaryRows = (primaryActivity ?? Array.Empty<ActivityInput>()).ToList();
        var visualRows = (visualBoundaries ?? Array.Empty<VisualInput>()).ToList();
        var refined = semanticSpans
            .Select((span, index) => RefineSpan(span, wordRows, primaryRows, secondaryActivity, visualRows, fps, duration, taskSeed, cfg, index))
            .ToList();
        refined = refined
            .OrderBy(r => r.FinalInterval.Start)
            .ThenBy(r => r.FinalInterval.End)
            .ThenBy(r => r.SourceSpanIndices, IntListComparer.Instance)
            .ToList();
        var merged = new List<BoundaryRefinement>();
        foreach (BoundaryRefinement row in refined)
        {
            if (merged.Count > 0 && row.FinalInterval.Start <= merged[^1].FinalInterval.End + cfg.MergeGap)
            {
                merged[^1] = MergeRows(merged[^1], row, fps);
            }
            else
            {
                merged.Add(row);
            }
        }
        return merged;
    }

    private static BoundaryRefinement MergeRows(BoundaryRefinement left, BoundaryRefinement right, double fps)
    {
        static Interval Hull(Interval a, Interval b) => new(Py.Min(a.Start, b.Start), Py.Max(a.End, b.End));
        Interval final = Hull(left.FinalInterval, right.FinalInterval);
        return left with
        {
            SemanticSpan = Hull(left.SemanticSpan, right.SemanticSpan),
            SearchWindow = Hull(left.SearchWindow, right.SearchWindow),
            ImmutableSemanticCore = Hull(left.ImmutableSemanticCore, right.ImmutableSemanticCore),
            SpeechProtectionInterval = Hull(left.SpeechProtectionInterval, right.SpeechProtectionInterval),
            FinalInterval = new Interval(RoundTime(FrameFloor(final.Start, fps)), RoundTime(FrameCeil(final.End, fps))),
            SourceSpanIndices = left.SourceSpanIndices.Concat(right.SourceSpanIndices).Distinct().Order().ToList(),
            Confidence = Py.Round(Py.Min(left.Confidence, right.Confidence), 6),
            LowConfidence = left.LowConfidence || right.LowConfidence,
            Reasons = left.Reasons.Concat(right.Reasons).Append("overlapping_refined_spans_merged")
                .Distinct().Order(StringComparer.Ordinal).ToList(),
            RequiredWords = left.RequiredWords.Concat(right.RequiredWords).ToList(),
            PrimaryActivity = left.PrimaryActivity.Concat(right.PrimaryActivity).ToList(),
            SecondaryActivity = left.SecondaryActivity.Concat(right.SecondaryActivity).ToList(),
            VisualBoundaries = left.VisualBoundaries.Concat(right.VisualBoundaries).ToList(),
        };
    }

    /// <summary>Python's _bounds on a pair: both finite and start &lt; end, each clamped at 0.</summary>
    internal static bool TryBounds(double start, double end, out double clampedStart, out double clampedEnd)
    {
        clampedStart = Py.Max(0.0, start);
        clampedEnd = Py.Max(0.0, end);
        return double.IsFinite(start) && double.IsFinite(end) && end > start;
    }

    /// <summary>A confidence clamped to 0..1, the default where none (or no finite one) was given.</summary>
    internal static double Confidence(double? value, double fallback) =>
        Py.Min(1.0, Py.Max(0.0, value is double v && double.IsFinite(v) ? v : fallback));

    internal static List<ActivityInterval> NormaliseActivity(IEnumerable<ActivityInput>? values, string defaultTrack, string defaultKind)
    {
        var result = new List<ActivityInterval>();
        foreach (ActivityInput value in values ?? Array.Empty<ActivityInput>())
        {
            if (!TryBounds(value.Start, value.End, out double start, out double end))
            {
                throw new ArgumentException("boundary interval must have finite start < end", nameof(values));
            }
            result.Add(new ActivityInterval(
                start,
                end,
                Confidence(value.Confidence, 1.0),
                string.IsNullOrEmpty(value.Track) ? defaultTrack : value.Track,
                string.IsNullOrEmpty(value.Kind) ? defaultKind : value.Kind,
                string.IsNullOrEmpty(value.Source) ? "provided" : value.Source));
        }
        return result
            .OrderBy(r => r.Start)
            .ThenBy(r => r.End)
            .ThenBy(r => r.Track, StringComparer.Ordinal)
            .ThenBy(r => r.Kind, StringComparer.Ordinal)
            .ThenBy(r => r.Source, StringComparer.Ordinal)
            .ToList();
    }

    private static List<ActivityInterval> NormaliseSecondary(SecondaryActivity? values)
    {
        if (values?.ByTrack is { } byTrack)
        {
            var rows = new List<ActivityInterval>();
            foreach (string track in byTrack.Keys.Order(StringComparer.Ordinal))
            {
                rows.AddRange(NormaliseActivity(byTrack[track], track, "audio_event"));
            }
            return rows;
        }
        return NormaliseActivity(values?.Rows, "secondary", "audio_event");
    }

    /// <summary>Nearby short secondary events are kept; continuous background audio is not.</summary>
    private static (List<ActivityInterval> Eligible, List<ActivityInterval> Rejected) EligibleSecondaryActivity(
        List<ActivityInterval> intervals, double start, double end, double windowStart, double windowEnd, BoundaryConfig cfg)
    {
        var eligible = new List<ActivityInterval>();
        var rejected = new List<ActivityInterval>();
        double windowSeconds = Py.Max(1e-9, windowEnd - windowStart);
        foreach (ActivityInterval row in intervals)
        {
            double a = row.Start;
            double b = row.End;
            double overlap = Py.Max(0.0, Py.Min(b, windowEnd) - Py.Max(a, windowStart));
            double coverage = overlap / windowSeconds;
            string kind = (string.IsNullOrEmpty(row.Kind) ? "audio_event" : row.Kind).ToLowerInvariant();
            double durationLimit = cfg.SecondaryMaxSeconds;
            if (ExpressiveSecondaryKinds.Contains(kind))
            {
                durationLimit *= 1.5;
            }
            bool tooLong = b - a > durationLimit;
            bool coversWindow = coverage >= cfg.SecondaryWindowCoverage;
            bool reachesStart = a < start && b >= start - cfg.SecondaryEdgeLimit;
            bool reachesEnd = b > end && a <= end + cfg.SecondaryEdgeLimit;
            if (overlap > 0.0 && !tooLong && !coversWindow && (reachesStart || reachesEnd))
            {
                eligible.Add(row);
            }
            else
            {
                rejected.Add(row);
            }
        }
        return (eligible, rejected);
    }

    /// <summary>Grows start..end over every interval connected to it within the search window.</summary>
    private static (double Start, double End, List<ActivityInterval> Used) ConnectedUnion(
        double start, double end, List<ActivityInterval> intervals, double gap, double windowStart, double windowEnd)
    {
        var used = new List<ActivityInterval>();
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (ActivityInterval row in intervals)
            {
                if (used.Contains(row))
                {
                    continue;
                }
                double a = row.Start;
                double b = row.End;
                if (b < windowStart || a > windowEnd)
                {
                    continue;
                }
                if (a <= end + gap && b >= start - gap)
                {
                    double nextStart = Py.Max(windowStart, Py.Min(start, a));
                    double nextEnd = Py.Min(windowEnd, Py.Max(end, b));
                    used.Add(row);
                    if (nextStart != start || nextEnd != end)
                    {
                        start = nextStart;
                        end = nextEnd;
                        changed = true;
                    }
                }
            }
        }
        return (start, end, used);
    }

    private static List<VisualBoundary> VisualRows(IEnumerable<VisualInput>? values)
    {
        var rows = new List<VisualBoundary>();
        foreach (VisualInput value in values ?? Array.Empty<VisualInput>())
        {
            if (value.Time is double time && double.IsFinite(time) && time >= 0.0)
            {
                rows.Add(new VisualBoundary(time, Confidence(value.Confidence, 1.0), string.IsNullOrEmpty(value.Kind) ? "visual_boundary" : value.Kind));
            }
        }
        return rows.OrderBy(r => r.Time).ThenBy(r => r.Kind, StringComparer.Ordinal).ToList();
    }

    internal static double FrameFloor(double value, double fps) => Math.Floor((value * fps) + 1e-9) / fps;

    internal static double FrameCeil(double value, double fps) => Math.Ceiling((value * fps) - 1e-9) / fps;

    internal static double RoundTime(double value) => Py.Round(value, 9);

    /// <summary>The first element no other comes before, as Python's min() with a key keeps the first of equals.</summary>
    private static T FirstMin<T>(List<T> items, Func<T, T, bool> before)
    {
        T best = items[0];
        for (int i = 1; i < items.Count; i++)
        {
            if (before(items[i], best))
            {
                best = items[i];
            }
        }
        return best;
    }

    private static List<string> DistinctInOrder(IEnumerable<string> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return items.Where(seen.Add).ToList();
    }

    /// <summary>Python list comparison for lists of ints.</summary>
    private sealed class IntListComparer : IComparer<IReadOnlyList<int>>
    {
        public static readonly IntListComparer Instance = new();

        public int Compare(IReadOnlyList<int>? x, IReadOnlyList<int>? y)
        {
            if (x is null || y is null)
            {
                return (x is null).CompareTo(y is null) * -1;
            }
            for (int i = 0; i < Math.Min(x.Count, y.Count); i++)
            {
                int order = x[i].CompareTo(y[i]);
                if (order != 0)
                {
                    return order;
                }
            }
            return x.Count.CompareTo(y.Count);
        }
    }
}
