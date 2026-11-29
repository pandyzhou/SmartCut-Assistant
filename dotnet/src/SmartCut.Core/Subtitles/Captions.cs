using System.Text;

namespace SmartCut.Core.Subtitles;

/// <summary>Caption timing and SRT output from subtitles.py.</summary>
public static class Captions
{
    /// <summary>
    /// _word_boundary_times: the acoustic time of each character offset of the text, from a
    /// complete word alignment (word dicts with word/text, start, end); null when the words
    /// don't cover the text exactly or any is broken.
    /// </summary>
    public static Dictionary<int, double>? WordBoundaryTimes(string text, IReadOnlyList<object?> words, double start, double end)
    {
        var tokens = new List<(int Length, double A, double B)>();
        foreach (object? item in words)
        {
            if (item is not Dictionary<string, object?> word || !PyObj.TryTimes(word, out double a, out double b))
            {
                return null;
            }
            string value = PyText.Compact(PyObj.WordText(word, ""));
            if (value.Length == 0)
            {
                continue;
            }
            if (!double.IsFinite(a + b) || b < a)
            {
                return null;
            }
            tokens.Add((PyText.Length(value), Py.Max(start, Py.Min(end, a)), Py.Max(start, Py.Min(end, b))));
        }
        if (tokens.Count == 0 || tokens.Sum(t => t.Length) != PyText.Length(PyText.Compact(text)))
        {
            return null;
        }
        var times = new Dictionary<int, double> { [0] = start };
        int offset = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            var (length, a, b) = tokens[i];
            for (int k = 1; k <= length; k++)
            {
                times[offset + k] = a + ((b - a) * k / length);
            }
            offset += length;
            if (i + 1 < tokens.Count)
            {
                times[offset] = (b + Py.Max(b, tokens[i + 1].A)) / 2;
            }
        }
        times[offset] = end;
        return times;
    }

    /// <summary>
    /// paginate_segments: long captions split into consecutive pages, keeping every spoken
    /// character. Page times follow the word timestamps when the words match the whole
    /// sentence, character proportions otherwise; the sentence's time span never changes.
    /// <paramref name="wordSegments"/> holds, per caption, its evidence dict (with "words") or a word list.
    /// </summary>
    public static List<Caption> Paginate(IReadOnlyList<Caption> segments, int maxChars, int maxLines, IReadOnlyList<object?>? wordSegments = null)
    {
        maxChars = Math.Max(1, maxChars);
        maxLines = Math.Max(1, maxLines);
        var output = new List<Caption>();
        for (int i = 0; i < segments.Count; i++)
        {
            var (a, b, rawText) = segments[i];
            if (!double.IsFinite(a + b) || b <= a)
            {
                continue;
            }
            string text = CaptionText.Clean(rawText);
            if (text.Length == 0)
            {
                continue;
            }
            List<string> pages = CaptionText.BalancedPages(text, maxChars, maxLines);
            if (pages.Count == 0)
            {
                continue;
            }
            int[] weights = pages.Select(page => PyText.Length(PyText.CollapseSpace(page, ""))).ToArray();
            int total = weights.Sum();
            if (total == 0)
            {
                total = 1;
            }
            IReadOnlyList<object?> words = Array.Empty<object?>();
            if (wordSegments is not null && i < wordSegments.Count)
            {
                object? item = wordSegments[i];
                words = item is Dictionary<string, object?> map
                    ? PyObj.Items(PyObj.Get(map, "words", new List<object?>()))
                    : PyObj.Items(item);
            }
            Dictionary<int, double>? acoustic = WordBoundaryTimes(text, words, a, b);
            double cursor = a;
            int count = 0;
            for (int j = 0; j < pages.Count; j++)
            {
                count += weights[j];
                double nextTime;
                if (j == pages.Count - 1)
                {
                    nextTime = b;
                }
                else if (acoustic is not null && acoustic.TryGetValue(count, out double at))
                {
                    nextTime = at;
                }
                else
                {
                    nextTime = a + ((b - a) * count / total);
                }
                // Bad alignments must not create reversed or zero-length cues.
                if (nextTime <= cursor || nextTime > b)
                {
                    acoustic = null;
                    nextTime = a + ((b - a) * count / total);
                }
                if (nextTime <= cursor)
                {
                    // Speech too short for millisecond pages: keep the text in the previous cue.
                    if (output.Count > 0 && output[^1].End == cursor)
                    {
                        Caption last = output[^1];
                        output[^1] = last with { End = b, Text = last.Text + "\n" + pages[j] };
                    }
                    else
                    {
                        output.Add(new Caption(a, b, pages[j]));
                    }
                    continue;
                }
                output.Add(new Caption(cursor, nextTime, pages[j]));
                cursor = nextTime;
            }
        }
        return output;
    }

    /// <summary>
    /// normalize_caption_overlaps: one strictly non-overlapping track without losing text. An
    /// earlier cue is cut back to the later cue's start; if that would leave it under
    /// <paramref name="minDuration"/>, its text moves into the later cue instead.
    /// </summary>
    public static (List<Caption> Captions, int Repairs) NormalizeOverlaps(IEnumerable<Caption> segments, double minDuration = 0.04)
    {
        var ordered = segments
            .Where(s => double.IsFinite(s.Start + s.End) && s.End > s.Start)
            .OrderBy(s => s.Start)
            .ThenBy(s => s.End)
            .ToList();
        var output = new List<Caption>();
        int repairs = 0;
        double minimum = Py.Max(0.001, minDuration);
        foreach (Caption row in ordered)
        {
            double start = row.Start;
            double end = row.End;
            string text = row.Text ?? "";
            if (Py.Strip(text).Length == 0)
            {
                continue;
            }
            while (output.Count > 0 && start < output[^1].End - 1e-9)
            {
                Caption previous = output[^1];
                repairs++;
                if (start - previous.Start >= minimum)
                {
                    output[^1] = previous with { End = start };
                    break;
                }
                output.RemoveAt(output.Count - 1);
                start = Py.Min(start, previous.Start);
                string previousText = Py.Strip(previous.Text);
                if (previousText.Length > 0 && !text.Contains(previousText, StringComparison.Ordinal))
                {
                    text = PyText.RStrip(previous.Text) + "\n" + PyText.LStrip(text);
                }
            }
            if (end <= start)
            {
                continue;
            }
            output.Add(new Caption(start, end, text));
        }
        return (output, repairs);
    }

    /// <summary>_tc_srt: an SRT timestamp HH:MM:SS,mmm.</summary>
    public static string TimestampSrt(double t)
    {
        if (t < 0)
        {
            t = 0;
        }
        long h = (long)Py.FloorDiv(t, 3600);
        long m = (long)Py.FloorDiv(Py.Mod(t, 3600), 60);
        long s = (long)Py.Mod(t, 60);
        long ms = Py.RoundToInteger((t - Math.Truncate(t)) * 1000);
        if (ms >= 1000)
        {
            ms = 999;
        }
        return $"{h:00}:{m:00}:{s:00},{ms:000}";
    }

    /// <summary>
    /// The text write_srt writes: captions paginated (unless already <paramref name="paginated"/>),
    /// overlaps resolved, numbered from 1. Lines end in "\n"; <see cref="WriteSrt"/> writes them as
    /// Python does on Windows. Returns the text and how many cues it holds.
    /// </summary>
    public static (string Text, int Count) RenderSrt(
        IReadOnlyList<Caption> segments,
        int maxChars,
        int maxLines,
        IReadOnlyList<object?>? wordSegments = null,
        bool paginated = false)
    {
        IReadOnlyList<Caption> captions = paginated ? segments : Paginate(segments, maxChars, maxLines, wordSegments);
        var sb = new StringBuilder();
        int n = 0;
        foreach (var (a, b, text) in NormalizeOverlaps(captions).Captions)
        {
            List<string> lines = Py.SplitLines(CaptionText.Clean(text));
            if (lines.Count == 0)
            {
                continue;
            }
            n++;
            sb.Append(n).Append('\n');
            sb.Append(TimestampSrt(a)).Append(" --> ").Append(TimestampSrt(b)).Append('\n');
            sb.Append(string.Join("\n", lines)).Append("\n\n");
        }
        return (sb.ToString(), n);
    }

    /// <summary>Writes an SRT file the way Python's text mode does on Windows: UTF-8 without BOM, CRLF line ends.</summary>
    public static int WriteSrt(string path, IReadOnlyList<Caption> segments, int maxChars, int maxLines, IReadOnlyList<object?>? wordSegments = null, bool paginated = false)
    {
        var (text, count) = RenderSrt(segments, maxChars, maxLines, wordSegments, paginated);
        File.WriteAllText(path, text.Replace("\n", "\r\n"), new UTF8Encoding(false));
        return count;
    }
}
