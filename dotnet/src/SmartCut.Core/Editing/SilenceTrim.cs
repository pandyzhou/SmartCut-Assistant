namespace SmartCut.Core.Editing;

/// <summary>
/// Cuts the long pauses out of the kept spans (silence_trim.py). A pause is removed only
/// where the speech track stays below −45 dB for at least 1.2 s and no word is spoken;
/// short pauses are the rhythm of speech and stay. Separately, long stretches with no
/// transcript at all go even when game audio is loud.
/// </summary>
public static class SilenceTrim
{
    public const int SampleRate = 16000;

    /// <summary>Below this a 20 ms frame counts as nearly silent.</summary>
    public const double SilenceDb = -45.0;

    /// <summary>Silences at least this long are cut.</summary>
    public const double MinSilence = 1.2;

    /// <summary>Breathing room left at each end of a cut.</summary>
    public const double EdgePad = 0.20;

    /// <summary>Each remaining piece is at least this long.</summary>
    public const double MinRemain = 0.5;

    /// <summary>Silences with less than this of sound between them count as one.</summary>
    public const double MergeGap = 0.10;

    /// <summary>Breathing room kept at each end of a stretch without dialogue.</summary>
    public const double NoDialoguePad = 0.25;

    /// <summary>A word touching a silence protects only itself and this margin, not the whole silence.</summary>
    public const double WordGuard = 0.15;

    /// <summary>The RMS level of each frame in dB (window seconds long, 20 ms by default).</summary>
    public static double[] Envelope(ReadOnlySpan<float> audio, int sampleRate = SampleRate, double window = 0.02)
    {
        int step = Math.Max(1, (int)(sampleRate * window));
        int frames = audio.Length / step;
        var db = new double[frames];
        for (int k = 0; k < frames; k++)
        {
            double sum = 0;
            foreach (float sample in audio.Slice(k * step, step))
            {
                sum += (double)sample * sample;
            }
            db[k] = 20 * Math.Log10(Math.Max(Math.Sqrt(sum / step), 1e-9));
        }
        return db;
    }

    /// <summary>
    /// The long silences of mono PCM (samples in −1..1), in seconds, minus the words spoken
    /// in them (each with a 0.15 s guard); only what stays at least <paramref name="minSilence"/> long counts.
    /// </summary>
    public static List<Interval> FindSilence(
        ReadOnlySpan<float> audio,
        IReadOnlyList<Interval>? words = null,
        int sampleRate = SampleRate,
        double silenceDb = SilenceDb,
        double minSilence = MinSilence)
    {
        const double window = 0.02;
        double[] env = Envelope(audio, sampleRate, window);
        var output = new List<Interval>();
        if (env.Length == 0)
        {
            return output;
        }
        var quiet = new List<Interval>();
        int start = -1;
        for (int k = 0; k < env.Length; k++)
        {
            bool isQuiet = env[k] < silenceDb;
            if (isQuiet && start < 0)
            {
                start = k;
            }
            else if (!isQuiet && start >= 0)
            {
                quiet.Add(new Interval(start * window, k * window));
                start = -1;
            }
        }
        if (start >= 0)
        {
            quiet.Add(new Interval(start * window, env.Length * window));
        }

        var merged = new List<Interval>();
        foreach (Interval span in quiet)
        {
            if (merged.Count > 0 && span.Start - merged[^1].End <= MergeGap)
            {
                merged[^1] = new Interval(merged[^1].Start, span.End);
            }
            else
            {
                merged.Add(span);
            }
        }

        foreach (var (s, e) in merged)
        {
            var pieces = new List<Interval> { new(s, e) };
            foreach (Interval word in words ?? Array.Empty<Interval>())
            {
                double wordStart = word.Start - WordGuard;
                double wordEnd = word.End + WordGuard;
                if (wordEnd <= s || wordStart >= e)
                {
                    continue;
                }
                var next = new List<Interval>();
                foreach (var (left, right) in pieces)
                {
                    if (wordEnd <= left || wordStart >= right)
                    {
                        next.Add(new Interval(left, right));
                        continue;
                    }
                    if (wordStart > left)
                    {
                        next.Add(new Interval(left, Py.Min(right, wordStart)));
                    }
                    if (wordEnd < right)
                    {
                        next.Add(new Interval(Py.Max(left, wordEnd), right));
                    }
                }
                pieces = next;
                if (pieces.Count == 0)
                {
                    break;
                }
            }
            foreach (var (left, right) in pieces)
            {
                if (right - left >= minSilence)
                {
                    output.Add(new Interval(Py.Round(left, 3), Py.Round(right, 3)));
                }
            }
        }
        return output;
    }

    /// <summary>silence_trim._speech_intervals: transcript segments merged into speech coverage, bridging gaps up to <paramref name="bridge"/> s.</summary>
    public static List<Interval> SpeechIntervals(IEnumerable<Interval> segments, double bridge = 0.35)
    {
        var merged = new List<Interval>();
        foreach (var (start, end) in AutoCut.Sorted(segments.Where(s => s.End > s.Start)))
        {
            if (merged.Count > 0 && start <= merged[^1].End + bridge)
            {
                merged[^1] = merged[^1] with { End = Py.Max(merged[^1].End, end) };
            }
            else
            {
                merged.Add(new Interval(start, end));
            }
        }
        return merged;
    }

    /// <summary>
    /// The stretches inside the kept spans where nobody speaks for at least
    /// <paramref name="minGap"/> seconds (never under 0.5), however loud the audio is.
    /// </summary>
    public static List<Interval> FindNoDialogue(IEnumerable<Interval> spans, IEnumerable<Interval> segments, double minGap = 4.0)
    {
        List<Interval> speech = SpeechIntervals(segments);
        double threshold = Py.Max(0.5, minGap);
        var gaps = new List<Interval>();
        foreach (var (start, end) in spans)
        {
            if (end <= start)
            {
                continue;
            }
            double cursor = start;
            foreach (var (speechStart, speechEnd) in speech)
            {
                if (speechEnd <= start)
                {
                    continue;
                }
                if (speechStart >= end)
                {
                    break;
                }
                double left = Py.Max(start, speechStart);
                double right = Py.Min(end, speechEnd);
                if (left - cursor >= threshold)
                {
                    gaps.Add(new Interval(cursor, left));
                }
                cursor = Py.Max(cursor, right);
            }
            if (end - cursor >= threshold)
            {
                gaps.Add(new Interval(cursor, end));
            }
        }
        return gaps.Select(g => new Interval(Py.Round(g.Start, 3), Py.Round(g.End, 3))).ToList();
    }

    /// <summary>
    /// Cuts the silences out of the spans, leaving <paramref name="pad"/> seconds at each end of
    /// every cut and pieces of at least <paramref name="minRemain"/> seconds; pieces less than
    /// 0.15 s apart are joined again. Times rounded to 0.001 s; with no silences or no spans
    /// the spans come back untouched.
    /// </summary>
    public static List<Interval> Apply(
        IReadOnlyList<Interval> spans,
        IReadOnlyList<Interval> silences,
        double pad = EdgePad,
        double minRemain = MinRemain)
    {
        if (silences.Count == 0 || spans.Count == 0)
        {
            return spans.ToList();
        }
        var output = new List<Interval>();
        foreach (var (a, b) in spans)
        {
            var cuts = new List<Interval>();
            foreach (var (s, e) in silences)
            {
                double cutStart = Py.Max(a, s + pad);
                double cutEnd = Py.Min(b, e - pad);
                if (cutEnd - cutStart > 0.05)
                {
                    cuts.Add(new Interval(cutStart, cutEnd));
                }
            }
            if (cuts.Count == 0)
            {
                output.Add(new Interval(a, b));
                continue;
            }
            double cursor = a;
            foreach (var (cutStart, cutEnd) in AutoCut.Sorted(cuts))
            {
                if (cutStart > cursor + minRemain)
                {
                    output.Add(new Interval(cursor, cutStart));
                }
                cursor = Py.Max(cursor, cutEnd);
            }
            if (b > cursor + minRemain)
            {
                output.Add(new Interval(cursor, b));
            }
        }
        var merged = new List<Interval>();
        foreach (var (a, b) in output)
        {
            if (merged.Count > 0 && a - merged[^1].End < 0.15)
            {
                merged[^1] = new Interval(merged[^1].Start, b);
            }
            else
            {
                merged.Add(new Interval(a, b));
            }
        }
        return merged
            .Where(m => m.End - m.Start > 0.1)
            .Select(m => new Interval(Py.Round(m.Start, 3), Py.Round(m.End, 3)))
            .ToList();
    }

    /// <summary>
    /// silence_trim.trim on PCM already decoded from the speech track: find the long
    /// silences and cut them out. Returns the new spans and the silences found.
    /// </summary>
    public static (List<Interval> Spans, List<Interval> Silences) Trim(
        ReadOnlySpan<float> audio,
        IReadOnlyList<Interval> spans,
        IReadOnlyList<Interval>? words = null,
        double minSilence = MinSilence,
        double pad = EdgePad,
        int sampleRate = SampleRate)
    {
        if (audio.Length < sampleRate)
        {
            return (spans.ToList(), new List<Interval>());
        }
        List<Interval> silences = FindSilence(audio, words, sampleRate, minSilence: minSilence);
        if (silences.Count == 0)
        {
            return (spans.ToList(), silences);
        }
        return (Apply(spans, silences, pad), silences);
    }

    /// <summary>silence_trim.trim_no_dialogue: cuts the transcript-free stretches out of the spans.</summary>
    public static (List<Interval> Spans, List<Interval> Gaps) TrimNoDialogue(
        IReadOnlyList<Interval> spans,
        IEnumerable<Interval> segments,
        double minGap = 4.0,
        double pad = NoDialoguePad)
    {
        List<Interval> gaps = FindNoDialogue(spans, segments, minGap);
        if (gaps.Count == 0)
        {
            return (spans.ToList(), gaps);
        }
        return (Apply(spans, gaps, pad), gaps);
    }
}
