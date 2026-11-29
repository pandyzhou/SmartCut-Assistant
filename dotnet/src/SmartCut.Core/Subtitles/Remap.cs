using SmartCut.Core.Render;

namespace SmartCut.Core.Subtitles;

/// <summary>A source subtitle row refused for impossible timing.</summary>
public sealed record BlockedRow(int Index, double Start, double End, string Text, string Reason, int? SegmentCount = null, int? EvidenceCount = null)
{
    public Dictionary<string, object?> ToPython()
    {
        var map = new Dictionary<string, object?>
        {
            ["index"] = (long)Index,
            ["start"] = Start,
            ["end"] = End,
            ["text"] = Text,
            ["reason"] = Reason,
        };
        if (SegmentCount is not null)
        {
            map["segment_count"] = (long)SegmentCount.Value;
        }
        if (EvidenceCount is not null)
        {
            map["evidence_count"] = (long)EvidenceCount.Value;
        }
        return map;
    }
}

/// <summary>
/// Moving source-time subtitles onto the edited timeline (subtitles.remap and its helpers,
/// pr_subtitles._timeline and mapped_segments). Evidence travels as the index's dicts:
/// "words" (word/text, start, end, probability…), "text", "text_original", "asr_flags".
/// </summary>
public static class Remap
{
    private static readonly string[] TemplateTokens =
        ["请不吝", "感谢观看", "字幕由", "中文字幕", "订阅转发", "支持明镜", "语言为普通话", "amara.org"];

    private static Dictionary<string, object?>? AsDict(object? value) => value as Dictionary<string, object?>;

    /// <summary>evidence.get(key) or [] as a list.</summary>
    private static IReadOnlyList<object?> ListOf(Dictionary<string, object?>? map, string key)
    {
        if (map is null)
        {
            return Array.Empty<object?>();
        }
        object? value = PyObj.Get(map, key);
        return PyObj.Truthy(value) ? PyObj.Items(value) : Array.Empty<object?>();
    }

    /// <summary>compact(evidence.get("text_original") or evidence.get("text")).</summary>
    private static string OriginalText(Dictionary<string, object?> evidence)
    {
        object? original = PyObj.Get(evidence, "text_original");
        return PyText.Compact(PyObj.Truthy(original) ? original : PyObj.Get(evidence, "text"));
    }

    /// <summary>
    /// timing_alignment_issue: why one source subtitle's ASR timing is impossible, or "" when it
    /// is fine — flagged by the index, too long for its text, broken word timestamps, a known
    /// Whisper hallucination template, or a gap of over 8 s between words.
    /// </summary>
    public static string TimingAlignmentIssue(double start, double end, string? text, object? evidence)
    {
        Dictionary<string, object?> ev = AsDict(evidence) ?? new Dictionary<string, object?>();
        var flags = ListOf(ev, "asr_flags").Select(PyObj.Str).ToHashSet(StringComparer.Ordinal);
        foreach (string blocked in new[] { "timestamp_alignment_suspected", "alignment_repair_failed" })
        {
            if (flags.Contains(blocked))
            {
                return blocked;
            }
        }
        double duration = end - start;
        int visible = PyText.VisibleLength(text ?? "");
        if (visible > 0 && duration > Py.Max(6.0, visible * 2.5))
        {
            return "short_text_long_duration";
        }

        var words = new List<(double Start, double End)>();
        int zeroWords = 0;
        var probabilities = new List<double>();
        foreach (object? item in ListOf(ev, "words"))
        {
            if (item is not Dictionary<string, object?> word || !PyObj.TryTimes(word, out double wordStart, out double wordEnd))
            {
                continue;
            }
            object? rawValue = PyObj.WordText(word, "");
            string value = PyObj.Truthy(rawValue) ? PyObj.Str(rawValue) : "";
            if (PyObj.Float(PyObj.Get(word, "probability")) is double probability && double.IsFinite(probability))
            {
                probabilities.Add(probability);
            }
            int wordVisible = PyText.VisibleLength(value);
            if (wordVisible > 0 && wordEnd - wordStart > Py.Max(2.5, wordVisible * 1.5))
            {
                return "word_duration_outlier";
            }
            if (wordEnd - wordStart < 0.015)
            {
                zeroWords++;
            }
            words.Add((wordStart, wordEnd));
        }
        if (visible >= 4 && 0.0 < duration && duration < 0.40
            && visible / Py.Max(duration, 1e-6) > 14.0
            && zeroWords >= Math.Max(2, words.Count / 2)
            && probabilities.Count > 0 && probabilities.Min() < 0.05)
        {
            return "collapsed_word_timestamps";
        }
        string compactText = PyText.Compact(text).ToLowerInvariant();
        if (probabilities.Count > 0 && probabilities.Min() < 0.01
            && TemplateTokens.Any(token => compactText.Contains(token, StringComparison.Ordinal)))
        {
            return "template_hallucination_suspected";
        }
        words = words.OrderBy(w => w.Start).ThenBy(w => w.End).ToList();
        for (int i = 0; i + 1 < words.Count; i++)
        {
            if (words[i + 1].Start - words[i].End > 8.0)
            {
                return "word_gap_outlier";
            }
        }
        return "";
    }

    /// <summary>
    /// sanitize_source_segments: drops only rows with proven corrupt timing, keeping the
    /// evidence list aligned. A count mismatch between segments and evidence refuses everything.
    /// </summary>
    public static (List<Caption> Kept, List<object?>? KeptEvidence, List<BlockedRow> Blocked) SanitizeSourceSegments(
        IReadOnlyList<Caption> segments, IReadOnlyList<object?>? wordSegments)
    {
        var kept = new List<Caption>();
        var blocked = new List<BlockedRow>();
        bool hasEvidence = wordSegments is not null;
        if (hasEvidence && segments.Count != wordSegments!.Count)
        {
            blocked.Add(new BlockedRow(-1, 0.0, 0.0, "", "segment_evidence_count_mismatch", segments.Count, wordSegments.Count));
            return (kept, new List<object?>(), blocked);
        }
        var keptEvidence = new List<object?>();
        for (int index = 0; index < segments.Count; index++)
        {
            var (start, end, text) = segments[index];
            object? evidence = hasEvidence && index < wordSegments!.Count ? wordSegments[index] : new Dictionary<string, object?>();
            string issue = TimingAlignmentIssue(start, end, text, evidence);
            if (issue.Length > 0)
            {
                blocked.Add(new BlockedRow(index, start, end, text ?? "", issue));
                continue;
            }
            kept.Add(new Caption(start, end, text ?? ""));
            if (hasEvidence)
            {
                keptEvidence.Add(evidence);
            }
        }
        return (kept, hasEvidence ? keptEvidence : null, blocked);
    }

    /// <summary>
    /// _crop_text_to_window: the part of a split utterance audible inside one kept window —
    /// by word timestamps when they cover the text exactly, by character proportion otherwise.
    /// </summary>
    public static string CropTextToWindow(string? text, object? evidence, double windowStart, double windowEnd, double segmentStart, double segmentEnd)
    {
        string current = PyText.Compact(text);
        if (current.Length == 0)
        {
            return "";
        }
        Dictionary<string, object?>? ev = AsDict(evidence);
        string aligned = "";
        int alignedLength = 0;
        var offsets = new List<(int Lo, int Hi, double Start, double End)>();
        foreach (object? item in ListOf(ev, "words"))
        {
            if (item is not Dictionary<string, object?> word || !PyObj.TryTimes(word, out double start, out double end))
            {
                continue;
            }
            string value = PyText.Compact(PyObj.WordText(word, ""));
            if (value.Length == 0 || end < start)
            {
                continue;
            }
            int begin = alignedLength;
            aligned += value;
            alignedLength += PyText.Length(value);
            offsets.Add((begin, alignedLength, start, end));
        }
        string original = ev is null ? "" : OriginalText(ev);
        int currentLength = PyText.Length(current);
        if (offsets.Count > 0 && aligned == original && currentLength == PyText.Length(original))
        {
            var chosen = offsets.Where(o => windowStart <= (o.Start + o.End) / 2.0 && (o.Start + o.End) / 2.0 < windowEnd).ToList();
            if (chosen.Count == 0)
            {
                return "";
            }
            return PyText.Slice(current, chosen.Min(o => o.Lo), chosen.Max(o => o.Hi));
        }
        // Old or third-party indexes may lack a complete word alignment: proportional cropping
        // beats repeating the whole sentence on both sides of a cut.
        double duration = Py.Max(1e-6, segmentEnd - segmentStart);
        double left = Py.Max(0.0, Py.Min(1.0, (windowStart - segmentStart) / duration));
        double right = Py.Max(left, Py.Min(1.0, (windowEnd - segmentStart) / duration));
        int lo = Math.Min(currentLength, (int)Math.Floor(left * currentLength));
        int hi = Math.Min(currentLength, (int)Math.Ceiling(right * currentLength));
        return PyText.Slice(current, lo, hi);
    }

    /// <summary>
    /// _corrected_char_words: a length-changing glossary correction projected onto the
    /// original words' timing, one dict per character; empty when that isn't possible.
    /// </summary>
    public static List<Dictionary<string, object?>> CorrectedCharWords(string? text, object? evidence)
    {
        var none = new List<Dictionary<string, object?>>();
        if (AsDict(evidence) is not { } ev)
        {
            return none;
        }
        string current = PyText.Compact(text);
        string original = OriginalText(ev);
        if (current.Length == 0 || original.Length == 0 || current == original)
        {
            return none;
        }
        var sourceChars = new List<(string Text, double Start, double End, object? Probability)>();
        string aligned = "";
        foreach (object? item in ListOf(ev, "words"))
        {
            if (item is not Dictionary<string, object?> word || !PyObj.TryTimes(word, out double start, out double end))
            {
                return none;
            }
            string value = PyText.Compact(PyObj.WordText(word, ""));
            if (value.Length == 0 || end < start)
            {
                continue;
            }
            aligned += value;
            int[] points = PyText.CodePoints(value);
            for (int index = 0; index < points.Length; index++)
            {
                sourceChars.Add((
                    char.ConvertFromUtf32(points[index]),
                    start + ((end - start) * index / points.Length),
                    start + ((end - start) * (index + 1) / points.Length),
                    PyObj.Get(word, "probability")));
            }
        }
        int[] originalPoints = PyText.CodePoints(original);
        if (aligned != original || sourceChars.Count != originalPoints.Length)
        {
            return none;
        }

        int[] currentPoints = PyText.CodePoints(current);
        var projected = new List<Dictionary<string, object?>>();
        foreach (Opcode op in new SequenceMatcher(originalPoints, currentPoints).GetOpcodes())
        {
            if (op.J2 <= op.J1)
            {
                continue;
            }
            double start;
            double end;
            object? probability;
            if (op.I2 > op.I1)
            {
                start = sourceChars[op.I1].Start;
                end = sourceChars[op.I2 - 1].End;
                probability = null;
                foreach (var row in sourceChars.Skip(op.I1).Take(op.I2 - op.I1))
                {
                    if (row.Probability is null)
                    {
                        continue;
                    }
                    if (probability is null || PyObj.Float(row.Probability) < PyObj.Float(probability))
                    {
                        probability = row.Probability;
                    }
                }
            }
            else
            {
                double left = op.I1 > 0 ? sourceChars[op.I1 - 1].End : sourceChars[0].Start;
                double right = op.I1 < sourceChars.Count ? sourceChars[op.I1].Start : left;
                start = end = (left + right) / 2.0;
                probability = null;
            }
            double width = Py.Max(0.0, end - start);
            int count = op.J2 - op.J1;
            for (int offset = 0; offset < count; offset++)
            {
                var row = new Dictionary<string, object?>
                {
                    ["text"] = char.ConvertFromUtf32(currentPoints[op.J1 + offset]),
                    ["start"] = start + (width * offset / count),
                    ["end"] = start + (width * (offset + 1) / count),
                };
                if (probability is not null)
                {
                    row["probability"] = probability;
                }
                projected.Add(row);
            }
        }
        return string.Concat(projected.Select(r => (string)r["text"]!)) == current ? projected : none;
    }

    /// <summary>
    /// _remapped_word_evidence: the source words heard inside one kept window, moved onto the
    /// output timeline; an empty dict when the words can't account for the text exactly.
    /// </summary>
    public static Dictionary<string, object?> RemappedWordEvidence(
        object? evidence, string? text, double sourceStart, double sourceEnd,
        double segmentStart, double segmentEnd, double outputStart, double outputEnd)
    {
        if (AsDict(evidence) is not { } ev)
        {
            return new Dictionary<string, object?>();
        }
        string current = PyText.Compact(text);
        string original = OriginalText(ev);
        string aligned = "";
        var tokens = new List<(Dictionary<string, object?> Word, string Value, double Start, double End)>();
        foreach (object? item in ListOf(ev, "words"))
        {
            if (item is not Dictionary<string, object?> word || !PyObj.TryTimes(word, out double start, out double end))
            {
                return new Dictionary<string, object?>();
            }
            string value = PyText.Compact(PyObj.WordText(word, ""));
            if (value.Length == 0 || end < start)
            {
                continue;
            }
            aligned += value;
            tokens.Add((word, value, start, end));
        }
        // Same-length homophone fixes keep the acoustic character offsets.
        if (tokens.Count == 0 || aligned != original)
        {
            return new Dictionary<string, object?>();
        }
        if (PyText.Length(current) != PyText.Length(original))
        {
            List<Dictionary<string, object?>> projected = CorrectedCharWords(text, ev);
            if (projected.Count == 0)
            {
                return new Dictionary<string, object?>();
            }
            tokens = projected.Select(w => (w, (string)w["text"]!, (double)w["start"]!, (double)w["end"]!)).ToList();
        }
        var selected = tokens.Where(t => sourceStart <= (t.Start + t.End) / 2.0 && (t.Start + t.End) / 2.0 < sourceEnd).ToList();
        if (PyText.Length(current) != selected.Sum(t => PyText.Length(t.Value)))
        {
            return new Dictionary<string, object?>();
        }
        var mappedWords = new List<object?>();
        foreach (var (word, value, start, end) in selected)
        {
            Dictionary<string, object?> row = PyObj.Copy(word);
            object? shown = word.TryGetValue("text", out object? t) ? t : word.TryGetValue("word", out object? w) ? w : value;
            row["text"] = PyObj.Truthy(shown) ? PyObj.Str(shown) : value;
            row.Remove("word");
            double rowStart = Py.Max(outputStart, Py.Min(outputEnd, outputStart + (Py.Max(start, sourceStart) - sourceStart)));
            row["start"] = rowStart;
            row["end"] = Py.Max(rowStart, Py.Min(outputEnd, outputStart + (Py.Min(end, sourceEnd) - sourceStart)));
            mappedWords.Add(row);
        }
        if (mappedWords.Count == 0)
        {
            return new Dictionary<string, object?>();
        }
        Dictionary<string, object?> result = PyObj.Copy(ev);
        result["start"] = outputStart;
        result["end"] = outputEnd;
        result["text"] = text ?? "";
        result["text_original"] = text ?? "";
        result["words"] = mappedWords;
        return result;
    }

    /// <summary>The legacy render timeline: (output start, source start, duration) per kept piece.</summary>
    public readonly record struct TimelineRow(double OutputStart, double SourceStart, double Duration);

    /// <summary>pr_subtitles._timeline: keep spans laid end to end, with the total output length.</summary>
    public static (List<TimelineRow> Rows, double Total) KeepTimeline(IEnumerable<Interval> keepSpans)
    {
        double cursor = 0.0;
        var rows = new List<TimelineRow>();
        foreach (var (start, end) in keepSpans)
        {
            if (end <= start)
            {
                continue;
            }
            rows.Add(new TimelineRow(cursor, start, end - start));
            cursor += end - start;
        }
        return (rows, cursor);
    }

    /// <summary>The rows remap follows on a lane-aware timeline: what is heard (audio lanes, else video), once each.</summary>
    public static List<TimelineRow> RowsOf(SequenceTimeline timeline)
    {
        var rows = new List<TimelineRow>();
        var seen = new HashSet<(double, double, double, string)>();
        foreach (TimelinePiece piece in timeline.Pieces)
        {
            IReadOnlyList<LaneMapping> lanes = piece.Audio.Count > 0 ? piece.Audio : piece.Video;
            foreach (LaneMapping lane in lanes)
            {
                var key = (Py.Round(lane.OutputStart, 6), Py.Round(lane.SourceStart, 6), Py.Round(lane.SourceEnd - lane.SourceStart, 6), lane.Role ?? "");
                if (seen.Contains(key) || key.Item3 <= 0)
                {
                    continue;
                }
                seen.Add(key);
                rows.Add(new TimelineRow(key.Item1, key.Item2, key.Item3));
            }
        }
        return rows;
    }

    /// <summary>
    /// subtitles.remap: source-time subtitles onto the output timeline. A sentence crossing a
    /// cut becomes one row per side, cropped to what is heard there; the acoustic end is kept
    /// exactly. Rows come out sorted and unique, each with its remapped word evidence.
    /// </summary>
    public static (List<Caption> Rows, List<Dictionary<string, object?>> Evidence) RemapSegments(
        IReadOnlyList<Caption> segments, IReadOnlyList<TimelineRow> timeline, IReadOnlyList<object?>? wordSegments = null)
    {
        var emptyRows = new List<Caption>();
        var emptyEvidence = new List<Dictionary<string, object?>>();
        if (segments.Count == 0 || timeline.Count == 0)
        {
            return (emptyRows, emptyEvidence);
        }
        var (segs, evidenceRows, _) = SanitizeSourceSegments(segments, wordSegments);
        if (segs.Count == 0)
        {
            return (emptyRows, emptyEvidence);
        }
        var unique = new Dictionary<(double, double, string), Dictionary<string, object?>>();
        var order = new List<(double, double, string)>();
        foreach (TimelineRow row in timeline)
        {
            double o1 = row.OutputStart;
            double s1 = row.SourceStart;
            double e1 = s1 + row.Duration;
            for (int segmentIndex = 0; segmentIndex < segs.Count; segmentIndex++)
            {
                var (a, b, text) = segs[segmentIndex];
                if (b <= s1 || a >= e1)
                {
                    continue;
                }
                double aa = Py.Max(a, s1);
                double bb = Py.Min(b, e1);
                // Only edges grazing a sample or two are dropped; a short "嗯" must survive.
                if (bb - aa < 0.04)
                {
                    continue;
                }
                double oa = o1 + (aa - s1);
                double ob = Py.Min(o1 + row.Duration, o1 + (bb - s1));
                object? evidence = evidenceRows is not null && segmentIndex < evidenceRows.Count
                    ? evidenceRows[segmentIndex]
                    : new Dictionary<string, object?>();
                string value = text;
                if (aa > a + 0.02 || bb < b - 0.02)
                {
                    value = CropTextToWindow(text, evidence, aa, bb, a, b);
                }
                if (ob > oa && Py.Strip(value ?? "").Length > 0)
                {
                    var key = (Py.Round(oa, 3), Py.Round(ob, 3), value!);
                    if (!unique.ContainsKey(key))
                    {
                        unique[key] = RemappedWordEvidence(evidence, value, aa, bb, a, b, key.Item1, key.Item2);
                        order.Add(key);
                    }
                }
            }
        }
        var sorted = order
            .OrderBy(k => k.Item1)
            .ThenBy(k => k.Item2)
            .ThenBy(k => k.Item3, PyText.CodePointOrder)
            .ToList();
        return (sorted.Select(k => new Caption(k.Item1, k.Item2, k.Item3)).ToList(), sorted.Select(k => unique[k]).ToList());
    }

    /// <summary>
    /// pr_subtitles.mapped_segments without the index file: source subtitles onto the compact
    /// Premiere sequence built from the keep spans, cleaned, de-duplicated and sorted.
    /// </summary>
    public static (List<Caption> Rows, List<Dictionary<string, object?>> Evidence, List<BlockedRow> Blocked) MappedSegments(
        IReadOnlyList<Caption> sourceSegments, IReadOnlyList<object?>? sourceEvidence, IEnumerable<Interval> keepSpans)
    {
        var (segments, evidence, blocked) = SanitizeSourceSegments(sourceSegments, sourceEvidence);
        var (timeline, total) = KeepTimeline(keepSpans);
        var (mapped, mappedEvidence) = RemapSegments(segments, timeline, evidence);
        var cleaned = new List<(Caption Row, Dictionary<string, object?> Evidence)>();
        var seen = new HashSet<(double, double, string)>();
        for (int index = 0; index < mapped.Count; index++)
        {
            double start = Py.Max(0.0, mapped[index].Start);
            double end = Py.Min(total, mapped[index].End);
            string value = Py.Strip(PyText.CollapseSpace(mapped[index].Text ?? "", " "));
            if (value.Length == 0 || end - start < 0.04)
            {
                continue;
            }
            var key = (Py.Round(start, 3), Py.Round(end, 3), value);
            if (!seen.Add(key))
            {
                continue;
            }
            cleaned.Add((new Caption(key.Item1, key.Item2, value),
                index < mappedEvidence.Count ? mappedEvidence[index] : new Dictionary<string, object?>()));
        }
        var paired = cleaned
            .OrderBy(p => p.Row.Start)
            .ThenBy(p => p.Row.End)
            .ThenBy(p => p.Row.Text, PyText.CodePointOrder)
            .ToList();
        return (paired.Select(p => p.Row).ToList(), paired.Select(p => p.Evidence).ToList(), blocked);
    }
}
