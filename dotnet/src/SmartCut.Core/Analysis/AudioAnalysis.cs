namespace SmartCut.Core.Analysis;

/// <summary>Statistics pick_audio_stream gathers for one candidate track.</summary>
public sealed record StreamCandidate(int Ordinal, string Label, double Level, double Silence, int Runs, double Score);

/// <summary>
/// index.py's audio analysis on 16 kHz mono samples: the 50 ms loudness envelope, where
/// someone is talking (Otsu threshold on the dB histogram), per-second loudness, the static
/// gain fed to the recogniser, and telling speech tracks from game sound and music.
/// numpy works in float32 here, and so does this port; levels can still differ from Python
/// by a few float32 rounding steps, which the golden tests allow.
/// </summary>
public static class AudioAnalysis
{
    public const int SampleRate = 16000;

    /// <summary>audio_energy: one RMS value per <paramref name="hop"/> seconds (whole frames only).</summary>
    public static (float[] Rms, double Hop) Energy(ReadOnlySpan<float> audio, int sampleRate = SampleRate, double hop = 0.05)
    {
        int n = Math.Max(1, (int)(sampleRate * hop));
        int frames = audio.Length / n;
        var rms = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            rms[f] = MathF.Sqrt(MeanSquare(audio.Slice(f * n, n)));
        }
        return (rms, hop);
    }

    /// <summary>The mean of the squares as numpy computes it for float32: pairwise sums of float32 values.</summary>
    internal static float MeanSquare(ReadOnlySpan<float> frame)
    {
        if (frame.Length == 0)
        {
            return float.NaN;
        }
        Span<float> squares = frame.Length <= 4096 ? stackalloc float[frame.Length] : new float[frame.Length];
        for (int i = 0; i < frame.Length; i++)
        {
            squares[i] = frame[i] * frame[i];
        }
        return PairwiseSum(squares) / frame.Length;
    }

    /// <summary>numpy's pairwise summation (blocks of 128 with eight accumulators), in float32.</summary>
    internal static float PairwiseSum(ReadOnlySpan<float> a)
    {
        if (a.Length < 8)
        {
            float sum = 0f;
            foreach (float v in a)
            {
                sum += v;
            }
            return sum;
        }
        if (a.Length <= 128)
        {
            Span<float> r = stackalloc float[8];
            for (int k = 0; k < 8; k++)
            {
                r[k] = a[k];
            }
            int i = 8;
            for (; i < a.Length - (a.Length % 8); i += 8)
            {
                for (int k = 0; k < 8; k++)
                {
                    r[k] += a[i + k];
                }
            }
            float res = ((r[0] + r[1]) + (r[2] + r[3])) + ((r[4] + r[5]) + (r[6] + r[7]));
            for (; i < a.Length; i++)
            {
                res += a[i];
            }
            return res;
        }
        int half = a.Length / 2;
        half -= half % 8;
        return PairwiseSum(a[..half]) + PairwiseSum(a[half..]);
    }

    /// <summary>numpy's pairwise summation for float64 values.</summary>
    internal static double PairwiseSum(ReadOnlySpan<double> a)
    {
        if (a.Length < 8)
        {
            double sum = 0;
            foreach (double v in a)
            {
                sum += v;
            }
            return sum;
        }
        if (a.Length <= 128)
        {
            Span<double> r = stackalloc double[8];
            for (int k = 0; k < 8; k++)
            {
                r[k] = a[k];
            }
            int i = 8;
            for (; i < a.Length - (a.Length % 8); i += 8)
            {
                for (int k = 0; k < 8; k++)
                {
                    r[k] += a[i + k];
                }
            }
            double res = ((r[0] + r[1]) + (r[2] + r[3])) + ((r[4] + r[5]) + (r[6] + r[7]));
            for (; i < a.Length; i++)
            {
                res += a[i];
            }
            return res;
        }
        int half = a.Length / 2;
        half -= half % 8;
        return PairwiseSum(a[..half]) + PairwiseSum(a[half..]);
    }

    /// <summary>20·log10(max(rms, floor)) in float32.</summary>
    public static float[] Db(ReadOnlySpan<float> rms, float floor = 1e-6f)
    {
        var db = new float[rms.Length];
        for (int i = 0; i < rms.Length; i++)
        {
            db[i] = 20f * MathF.Log10(rms[i] > floor || float.IsNaN(rms[i]) ? rms[i] : floor);
        }
        return db;
    }

    /// <summary>numpy.percentile with linear interpolation (numpy's lerp, which counts back from the upper value past the middle).</summary>
    public static double Percentile(ReadOnlySpan<float> values, double q)
    {
        if (values.Length == 0)
        {
            return double.NaN;
        }
        float[] sorted = values.ToArray();
        Array.Sort(sorted);
        double position = q / 100.0 * (sorted.Length - 1);
        int low = (int)Math.Floor(position);
        int high = Math.Min(low + 1, sorted.Length - 1);
        double t = position - low;
        double a = sorted[low];
        double b = sorted[high];
        double diff = b - a;
        return t >= 0.5 ? b - (diff * (1 - t)) : a + (diff * t);
    }

    /// <summary>_otsu_threshold: the split of a two-peaked histogram (64 bins) that best separates the peaks.</summary>
    public static double OtsuThreshold(ReadOnlySpan<float> values, int bins = 64)
    {
        if (values.Length == 0)
        {
            return 0.0;
        }
        float min = float.PositiveInfinity;
        float max = float.NegativeInfinity;
        foreach (float v in values)
        {
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }
        float first = min;
        float last = max;
        if (first == last)
        {
            first -= 0.5f;
            last += 0.5f;
        }
        // np.linspace works in the input's float32: edge k = k·step + first, the last edge exact.
        var edges = new float[bins + 1];
        float step = (last - first) / bins;
        for (int k = 0; k < bins; k++)
        {
            float scaled = k * step;
            edges[k] = scaled + first;
        }
        edges[bins] = last;
        var hist = new long[bins];
        foreach (float v in values)
        {
            int lo = 0;
            int hi = bins - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (v >= edges[mid])
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            hist[lo]++;
        }
        var centers = new float[bins];
        for (int k = 0; k < bins; k++)
        {
            centers[k] = (edges[k] + edges[k + 1]) / 2.0f;
        }
        long total = hist.Sum();
        var weighted = new double[bins];
        for (int k = 0; k < bins; k++)
        {
            weighted[k] = hist[k] * (double)centers[k];
        }
        double sumAll = PairwiseSum(weighted);
        double cum = 0;
        double wb = 0;
        int best = -1;
        double bestBetween = double.NegativeInfinity;
        bool anyValid = false;
        for (int k = 0; k < bins; k++)
        {
            wb += hist[k];
            cum += hist[k] * (double)centers[k];
            double wf = total - wb;
            double between = -1;
            if (wb > 0 && wf > 0)
            {
                anyValid = true;
                double mb = cum / Math.Max(wb, 1e-9);
                double mf = (sumAll - cum) / Math.Max(wf, 1e-9);
                between = wb * wf * ((mb - mf) * (mb - mf));
            }
            if (between > bestBetween)
            {
                bestBetween = between;
                best = k;
            }
        }
        return anyValid ? centers[best] : Percentile(values, 50);
    }

    /// <summary>
    /// speech_runs: the stretches someone is talking, from the dB envelope: Otsu splits the
    /// noise floor from the voice; a recording that is nearly all voice (or all silence)
    /// gets a percentile threshold instead. Pauses under <paramref name="minGap"/> join runs;
    /// runs under <paramref name="minLen"/> are dropped.
    /// </summary>
    public static List<(double Start, double End)> SpeechRuns(ReadOnlySpan<float> rms, double hop, double minGap = 0.65,
        double minLen = 0.35, double floorDb = -60.0)
    {
        var runs = new List<(double Start, double End)>();
        if (rms.Length == 0)
        {
            return runs;
        }
        float[] db = Db(rms);
        for (int i = 0; i < db.Length; i++)
        {
            db[i] = Math.Max(db[i], -100f);
        }
        double threshold = OtsuThreshold(db);
        double voicedRatio = Ratio(db, v => v > (float)threshold);
        if (voicedRatio > 0.92 || voicedRatio < 0.02)
        {
            threshold = Py.Max(floorDb, Percentile(db, 99) - 12.0);
            if (voicedRatio > 0.92)
            {
                threshold = Percentile(db, 10);
            }
        }
        float limit = (float)threshold;
        int? start = null;
        int gap = 0;
        for (int i = 0; i < db.Length; i++)
        {
            if (db[i] > limit)
            {
                start ??= i;
                gap = 0;
            }
            else if (start is int s)
            {
                gap++;
                if (gap * hop >= minGap)
                {
                    int end = i - gap + 1;
                    if ((end - s) * hop >= minLen)
                    {
                        runs.Add((s * hop, end * hop));
                    }
                    start = null;
                    gap = 0;
                }
            }
        }
        if (start is int open)
        {
            int end = db.Length - gap;
            if ((end - open) * hop >= minLen)
            {
                runs.Add((open * hop, end * hop));
            }
        }
        return runs;
    }

    /// <summary>peak_score: how this stretch's loudness ranks in the whole recording (0–1).</summary>
    public static double PeakScore(ReadOnlySpan<float> db, double a, double b, double hop)
    {
        if (db.Length == 0)
        {
            return 0.0;
        }
        int i0 = Math.Max(0, (int)(a / hop));
        int i1 = Math.Max(1, (int)(b / hop));
        if (i0 >= Math.Min(i1, db.Length))
        {
            return 0.0;
        }
        double level = Percentile(db[i0..Math.Min(i1, db.Length)], 95);
        return Ratio(db, v => v <= level);
    }

    /// <summary>_fold_db: the 90th-percentile dB of each second, rounded to 0.1 dB, for silence judgements.</summary>
    public static List<double> FoldDb(ReadOnlySpan<float> db, double hop, double grid = 1.0)
    {
        var folded = new List<double>();
        if (db.Length == 0)
        {
            return folded;
        }
        int per = Math.Max(1, (int)Py.RoundToInteger(grid / Py.Max(hop, 1e-6)));
        for (int i = 0; i < db.Length; i += per)
        {
            folded.Add(Py.Round(Percentile(db.Slice(i, Math.Min(per, db.Length - i)), 90), 1));
        }
        return folded;
    }

    /// <summary>
    /// normalize_for_asr: a static gain per 20-second window (towards a 90th-percentile level
    /// of 0.12, between ×0.5 and ×12; true silence untouched), clipped to ±1. Only for the
    /// recogniser: it would lift the noise floor and hide silences from the cut analysis.
    /// </summary>
    public static float[] NormalizeForAsr(float[] audio, double target = 0.12, double maxGain = 12.0)
    {
        if (audio.Length == 0)
        {
            return audio;
        }
        const int Window = SampleRate * 20;
        var output = new float[audio.Length];
        for (int a = 0; a < audio.Length; a += Window)
        {
            int b = Math.Min(audio.Length, a + Window);
            ReadOnlySpan<float> window = audio.Length <= Window ? audio : audio.AsSpan(a, b - a);
            var magnitudes = new float[window.Length];
            for (int i = 0; i < window.Length; i++)
            {
                magnitudes[i] = Math.Abs(window[i]);
            }
            double reference = Percentile(magnitudes, 90.0);
            if (reference < 1e-5)
            {
                if (audio.Length <= Window)
                {
                    return audio; // the whole clip is silent: hand it back unchanged
                }
                window.CopyTo(output.AsSpan(a));
                continue;
            }
            float gain = (float)Py.Min(maxGain, Py.Max(0.5, target / reference));
            for (int i = 0; i < window.Length; i++)
            {
                output[a + i] = Math.Clamp(window[i] * gain, -1f, 1f);
            }
        }
        return output;
    }

    /// <summary>
    /// probe_tracks for one track: the share of loud (over -45 dB) and quiet (under -55 dB)
    /// 50 ms frames. Talking has pauses (speech); constant sound is music or effects (dense);
    /// mostly quiet is an empty or sparse track (other).
    /// </summary>
    public static Dictionary<string, object?> TrackKind(ReadOnlySpan<float> audio, int sampleRate = SampleRate)
    {
        if (audio.Length < sampleRate)
        {
            return new Dictionary<string, object?> { ["voice_ratio"] = 0.0, ["kind"] = "empty" };
        }
        int window = Math.Max(1, (int)(sampleRate * 0.05));
        int n = audio.Length / window;
        var db = new float[n];
        for (int f = 0; f < n; f++)
        {
            float rms = MathF.Sqrt(MeanSquare(audio.Slice(f * window, window)));
            db[f] = 20f * MathF.Log10(rms > 1e-9f ? rms : 1e-9f);
        }
        double voiced = Ratio(db, v => v > -45f);
        double silent = Ratio(db, v => v < -55f);
        string kind = voiced >= 0.35 && silent >= 0.30 ? "speech" : voiced >= 0.55 ? "dense" : "other";
        return new Dictionary<string, object?>
        {
            ["voice_ratio"] = Py.Round(voiced, 3),
            ["silent_ratio"] = Py.Round(silent, 3),
            ["kind"] = kind,
        };
    }

    /// <summary>pick_audio_stream's numbers for one track (its first minutes); null when under a second long.</summary>
    public static StreamCandidate? StreamStats(int ordinal, string label, ReadOnlySpan<float> audio)
    {
        if (audio.Length < SampleRate)
        {
            return null;
        }
        (float[] rms, double hop) = Energy(audio);
        float[] db = Db(rms);
        double level = Percentile(db, 90);
        double low = Percentile(db, 10);
        float threshold = (float)(low + (0.3 * (level - low)));
        double silence = Ratio(db, v => v <= threshold);
        int runs = SpeechRuns(rms, hop).Count;
        double perMinute = runs / Py.Max(0.1, audio.Length / 16000.0 / 60.0);
        double score = 0.0;
        if (silence > 0.03 && silence < 0.92 && runs >= 2)
        {
            score = perMinute * (1.0 - Math.Abs(silence - 0.35)); // closest to a third of the time in pauses looks most like a voice
        }
        return new StreamCandidate(ordinal, label, level, silence, runs, score);
    }

    /// <summary>
    /// pick_audio_stream's choice: report every candidate, drop tracks more than 15 dB quieter
    /// than the loudest, then take the best pause structure (ties: the louder, then the earlier).
    /// </summary>
    public static int PickStream(IReadOnlyList<StreamCandidate> candidates, int fallback, Action<string>? log = null)
    {
        if (candidates.Count == 0)
        {
            return fallback;
        }
        double loudest = candidates.Max(c => c.Level);
        List<StreamCandidate> keep = candidates.Where(c => c.Level >= loudest - 15.0).ToList();
        foreach (StreamCandidate c in candidates)
        {
            log?.Invoke($"{c.Label}：电平 {Py.FormatFixed(c.Level, 0)} dB，静音 {Py.FormatFixed(c.Silence * 100, 0)}%，"
                        + $"{c.Runs} 段说话，匹配度 {Py.FormatFixed(c.Score, 1)}" + (keep.Contains(c) ? "" : "（太轻，排除）"));
        }
        StreamCandidate best = keep[0];
        foreach (StreamCandidate c in keep.Skip(1))
        {
            if (c.Score > best.Score || (c.Score == best.Score && c.Level > best.Level))
            {
                best = c;
            }
        }
        return best.Ordinal;
    }

    private static double Ratio(ReadOnlySpan<float> values, Func<float, bool> test)
    {
        int count = 0;
        foreach (float v in values)
        {
            if (test(v))
            {
                count++;
            }
        }
        return count / (double)values.Length;
    }
}
