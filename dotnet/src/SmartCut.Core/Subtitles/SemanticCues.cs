namespace SmartCut.Core.Subtitles;

/// <summary>
/// One-meaning caption cues in source time (subtitles.semantic_segment_cues), each with the
/// slice of word evidence it covers, before visual pagination.
/// </summary>
public static class SemanticCues
{
    /// <summary>
    /// semantic_segment_cues: every sentence split into semantic chunks, timed by its word
    /// timestamps where they prove the boundary (character proportion otherwise); boundaries
    /// closer than 40 ms are merged, never dropped. Standalone fillers join a neighbour.
    /// </summary>
    public static (List<Caption> Rows, List<Dictionary<string, object?>> Evidence) Build(
        IReadOnlyList<Caption> segments,
        IReadOnlyList<object?>? wordSegments = null,
        int targetChars = 15,
        int maxChars = 15,
        int minChars = 6)
    {
        var rows = new List<Caption>();
        var evidenceRows = new List<Dictionary<string, object?>>();
        for (int index = 0; index < segments.Count; index++)
        {
            var (start, end, text) = segments[index];
            if (!double.IsFinite(start + end) || end <= start)
            {
                continue;
            }
            string cleaned = CaptionText.Clean(text);
            List<string> chunks = CaptionText.SemanticChunks(cleaned, targetChars, maxChars, minChars);
            if (chunks.Count == 0)
            {
                continue;
            }
            object? evidence = wordSegments is not null && index < wordSegments.Count
                ? wordSegments[index]
                : new Dictionary<string, object?>();
            IReadOnlyList<object?> words = evidence is Dictionary<string, object?> map
                ? WordsOf(PyObj.Get(map, "words", new List<object?>()))
                : Array.Empty<object?>();
            Dictionary<int, double>? acoustic = Captions.WordBoundaryTimes(cleaned, words, start, end);
            int total = PyText.Length(PyText.Compact(cleaned));
            if (total == 0)
            {
                total = 1;
            }

            var records = new List<Record>();
            int offset = 0;
            foreach (string chunk in chunks)
            {
                int width = PyText.Length(PyText.Compact(chunk));
                records.Add(new Record { Text = chunk, StartOffset = offset, EndOffset = offset + width });
                offset += width;
            }

            var stable = new List<Record>();
            double cursorTime = start;
            foreach (Record record in records)
            {
                int boundaryOffset = record.EndOffset;
                double? found = boundaryOffset >= total
                    ? end
                    : acoustic is not null && acoustic.TryGetValue(boundaryOffset, out double at) ? at : null;
                double boundaryTime = found ?? start + ((end - start) * boundaryOffset / total);
                boundaryTime = Py.Max(cursorTime, Py.Min(end, boundaryTime));
                if (stable.Count > 0 && boundaryTime - cursorTime < 0.04)
                {
                    Record previous = stable[^1];
                    previous.Text = CaptionText.JoinPhrases([previous.Text, record.Text]);
                    previous.EndOffset = record.EndOffset;
                    previous.EndTime = boundaryTime;
                    cursorTime = boundaryTime;
                    continue;
                }
                record.StartTime = cursorTime;
                record.EndTime = boundaryTime;
                stable.Add(record);
                cursorTime = boundaryTime;
            }
            if (stable.Count > 0)
            {
                stable[^1].EndTime = end;
            }
            foreach (Record record in stable)
            {
                if (record.EndTime <= record.StartTime)
                {
                    continue;
                }
                rows.Add(new Caption(record.StartTime, record.EndTime, record.Text));
                evidenceRows.Add(SliceEvidence(evidence, cleaned, record.StartOffset, record.EndOffset, record.Text, record.StartTime, record.EndTime));
            }
        }
        return MergeNonlexicalCues(rows, evidenceRows);
    }

    /// <summary>The words value Python iterates with "for word in words or []": nothing unless it is a list.</summary>
    private static IReadOnlyList<object?> WordsOf(object? value) => PyObj.Truthy(value) ? PyObj.Items(value) : Array.Empty<object?>();

    private sealed class Record
    {
        public string Text { get; set; } = "";

        public int StartOffset { get; set; }

        public int EndOffset { get; set; }

        public double StartTime { get; set; }

        public double EndTime { get; set; }
    }

    /// <summary>
    /// _slice_semantic_evidence: the word evidence for characters startOffset..endOffset of the
    /// sentence, cutting inside a word where the cue boundary falls there; an empty dict when
    /// the words don't account for the cue text exactly.
    /// </summary>
    public static Dictionary<string, object?> SliceEvidence(
        object? evidence, string fullText, int startOffset, int endOffset, string pieceText, double pieceStart, double pieceEnd)
    {
        if (evidence is not Dictionary<string, object?> ev)
        {
            return new Dictionary<string, object?>();
        }
        var tokens = new List<(Dictionary<string, object?> Word, int[] Value, int TokenStart, int TokenEnd, double Start, double End)>();
        int cursor = 0;
        foreach (object? item in WordsOf(PyObj.Get(ev, "words")))
        {
            if (item is not Dictionary<string, object?> word || !PyObj.TryTimes(word, out double start, out double end))
            {
                return new Dictionary<string, object?>();
            }
            int[] value = PyText.CodePoints(PyText.Compact(PyObj.WordText(word, "")));
            if (value.Length == 0 || end < start)
            {
                continue;
            }
            tokens.Add((word, value, cursor, cursor + value.Length, start, end));
            cursor += value.Length;
        }
        if (cursor != PyText.Length(PyText.Compact(fullText)))
        {
            return new Dictionary<string, object?>();
        }

        var sliced = new List<object?>();
        string joined = "";
        foreach (var (word, value, tokenStart, tokenEnd, start, end) in tokens)
        {
            int left = Math.Max(startOffset, tokenStart);
            int right = Math.Min(endOffset, tokenEnd);
            if (right <= left)
            {
                continue;
            }
            int localLeft = left - tokenStart;
            int localRight = right - tokenStart;
            Dictionary<string, object?> row = PyObj.Copy(word);
            row.Remove("word");
            string part = PyText.FromCodePoints(value[localLeft..localRight]);
            row["text"] = part;
            double width = Py.Max(0.0, end - start);
            row["start"] = start + (width * localLeft / value.Length);
            row["end"] = start + (width * localRight / value.Length);
            sliced.Add(row);
            joined += part;
        }
        if (joined != PyText.Compact(pieceText))
        {
            return new Dictionary<string, object?>();
        }
        Dictionary<string, object?> result = PyObj.Copy(ev);
        result["start"] = pieceStart;
        result["end"] = pieceEnd;
        result["text"] = pieceText ?? "";
        result["text_original"] = pieceText ?? "";
        result["words"] = sliced;
        return result;
    }

    /// <summary>
    /// _merge_nonlexical_cues: a standalone filler (嗯, 呃…) joins the previous cue when it follows
    /// within <paramref name="maxGap"/> seconds, else the next one; it is never deleted.
    /// </summary>
    public static (List<Caption> Rows, List<Dictionary<string, object?>> Evidence) MergeNonlexicalCues(
        IReadOnlyList<Caption> rows, IReadOnlyList<Dictionary<string, object?>> evidenceRows, double maxGap = 0.45)
    {
        var mergedRows = new List<Caption>();
        var mergedEvidence = new List<Dictionary<string, object?>>();
        Caption? pending = null;
        Dictionary<string, object?>? pendingEvidence = null;
        for (int index = 0; index < rows.Count; index++)
        {
            double start = rows[index].Start;
            double end = rows[index].End;
            string text = rows[index].Text ?? "";
            Dictionary<string, object?> evidence = index < evidenceRows.Count ? evidenceRows[index] : new Dictionary<string, object?>();
            string compact = PyText.Compact(text);
            if (CaptionText.Fillers.Contains(compact))
            {
                if (mergedRows.Count > 0 && start - mergedRows[^1].End <= maxGap)
                {
                    Caption last = mergedRows[^1];
                    mergedRows[^1] = new Caption(last.Start, end, CaptionText.JoinPhrases([last.Text, text]));
                    // The merged cue needs no pagination; partial evidence would claim a false alignment.
                    mergedEvidence[^1] = new Dictionary<string, object?>();
                    continue;
                }
                double? nextStart = index + 1 < rows.Count ? rows[index + 1].Start : null;
                if (nextStart is double next && next - end <= maxGap)
                {
                    pending = new Caption(start, end, text);
                    pendingEvidence = evidence;
                    continue;
                }
            }
            if (pending is not null)
            {
                start = pending.Start;
                text = CaptionText.JoinPhrases([pending.Text, text]);
                evidence = new Dictionary<string, object?>();
                pending = null;
                pendingEvidence = null;
            }
            mergedRows.Add(new Caption(start, end, text));
            mergedEvidence.Add(evidence);
        }
        if (pending is not null)
        {
            mergedRows.Add(pending);
            mergedEvidence.Add(pendingEvidence ?? new Dictionary<string, object?>());
        }
        return (mergedRows, mergedEvidence);
    }
}
