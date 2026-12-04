using SmartCut.Core.Analysis;
using SmartCut.Core.Render;

namespace SmartCut.Core.Editing;

/// <summary>
/// seam_continuity: how a rendered seam sounds and looks — the audio's rate of change, a quiet
/// valley at the cut with the background still running (a natural pause), tone breaks, and
/// the picture's colour, structure and brightness either side. Scores are 0–1: ≥ 0.75 smooth,
/// below the gate (0.60 by default, 0.45 in the pipeline) a jarring seam.
/// </summary>
public static class SeamContinuity
{
    public const int SampleRate = 16000;
    public const double Window = 0.30;
    private const double HardCutDrop = 6.0;
    public const double ScoreGate = 0.60;
    private const double CentroidRatioBreak = 3.0, HighRatioBreak = 0.40, CentroidRatioMask = 1.5;

    private static (double[] Spec, double[] Freq) Spectrum2(ReadOnlySpan<float> samples, int sr)
    {
        double[] spec = Spectrum.WindowedMagnitudes(samples);
        return (spec, Spectrum.RfftFreq(samples.Length, sr));
    }

    public static double BandEnergy(ReadOnlySpan<float> samples, int sr = SampleRate, double low = 80.0, double high = 800.0)
    {
        if (samples.Length < 256)
        {
            return -120.0;
        }
        var (spec, freq) = Spectrum2(samples, sr);
        var picked = new List<double>();
        for (int i = 0; i < spec.Length; i++)
        {
            if (freq[i] >= low && freq[i] <= high)
            {
                picked.Add(spec[i]);
            }
        }
        if (picked.Count == 0)
        {
            return -120.0;
        }
        double mean = NumpyMath.PairwiseSum(picked.ToArray()) / picked.Count;
        return 20 * Math.Log10(Py.Max(mean, 1e-9));
    }

    public static double SpectralCentroid(ReadOnlySpan<float> samples, int sr = SampleRate)
    {
        if (samples.Length < 256)
        {
            return 0.0;
        }
        var (spec, freq) = Spectrum2(samples, sr);
        double total = NumpyMath.PairwiseSum(spec);
        var weighted = new double[spec.Length];
        for (int i = 0; i < spec.Length; i++)
        {
            weighted[i] = spec[i] * freq[i];
        }
        return total != 0 ? NumpyMath.PairwiseSum(weighted) / total : 0.0;
    }

    public static double HighRatio(ReadOnlySpan<float> samples, int sr = SampleRate, double edge = 1000.0)
    {
        if (samples.Length < 256)
        {
            return 0.0;
        }
        var (spec, freq) = Spectrum2(samples, sr);
        double total = NumpyMath.PairwiseSum(spec) + 1e-12;
        var high = new List<double>();
        for (int i = 0; i < spec.Length; i++)
        {
            if (freq[i] > edge)
            {
                high.Add(spec[i]);
            }
        }
        return NumpyMath.PairwiseSum(high.ToArray()) / total;
    }

    /// <summary>mfcc_like: log mel-ish band energies (16 bands, 80 Hz to 7.6 kHz).</summary>
    public static double[] MfccLike(ReadOnlySpan<float> samples, int sr = SampleRate, int banks = 16)
    {
        if (samples.Length < 512)
        {
            return new double[banks];
        }
        var (spec, freq) = Spectrum2(samples, sr);
        double stop = Py.Min(7600.0, (sr / 2.0) - 100);
        double step = (stop - 80.0) / banks;
        var edges = new double[banks + 1];
        for (int i = 0; i <= banks; i++)
        {
            edges[i] = (i * step) + 80.0;
        }
        edges[banks] = stop;
        var output = new double[banks];
        for (int b = 0; b < banks; b++)
        {
            var picked = new List<double>();
            for (int i = 0; i < spec.Length; i++)
            {
                if (freq[i] >= edges[b] && freq[i] < edges[b + 1])
                {
                    picked.Add(spec[i] * spec[i]);
                }
            }
            double energy = picked.Count > 0 ? NumpyMath.PairwiseSum(picked.ToArray()) : 1e-12;
            output[b] = Math.Log(energy + 1e-12);
        }
        return output;
    }

    private static double LevelDb(ReadOnlySpan<float> seg) => SeamPickerLevel(seg);

    private static double SeamPickerLevel(ReadOnlySpan<float> seg)
    {
        var squares = new float[seg.Length];
        for (int i = 0; i < seg.Length; i++)
        {
            squares[i] = seg[i] * seg[i];
        }
        float mean = NumpyMath.PairwiseSum(squares) / seg.Length;
        return 20 * Math.Log10(Py.Max(MathF.Sqrt(mean), 1e-9));
    }

    /// <summary>The 10 ms dB curve of a span in float32, as numpy computes it.</summary>
    private static float[] FrameDb(ReadOnlySpan<float> seg, int size) => TrackAudit.Envelope(seg.ToArray(), size, 1.0);

    public static double CrossSeamDropDb(float[] audio, int centre, int sr = SampleRate, double before = 0.05, double after = 0.05)
    {
        int l0 = Math.Max(0, centre - (int)(before * sr));
        int r1 = Math.Min(audio.Length, centre + (int)(after * sr));
        int lc = Math.Max(0, Math.Min(centre, audio.Length) - l0);
        int rc = Math.Max(0, r1 - centre);
        if (lc < 128 || rc < 128)
        {
            return 0.0;
        }
        double left = LevelDb(audio.AsSpan(l0, lc)), right = LevelDb(audio.AsSpan(centre, rc));
        return Py.Max(0.0, left - right);
    }

    public static double TailDropDb(float[] audio, int centre, int sr = SampleRate, double span = 0.20, double frame = 0.010)
    {
        int size = Math.Max(1, (int)(frame * sr));
        int start = Math.Max(0, centre - (int)(span * sr));
        int end = Math.Min(Math.Max(centre, 0), audio.Length);
        int length = Math.Max(0, end - start);
        int count = length / size;
        if (count < 3)
        {
            return 0.0;
        }
        float[] db = FrameDb(audio.AsSpan(start, count * size), size);
        float min = float.PositiveInfinity;
        for (int i = 1; i < db.Length; i++)
        {
            min = MathF.Min(min, db[i] - db[i - 1]);
        }
        float negated = -min;
        return negated > 0f ? negated : 0.0;
    }

    public static double ValleyDb(float[] audio, int centre, int sr = SampleRate, double span = 0.12, double frame = 0.010)
    {
        int size = Math.Max(1, (int)(frame * sr));
        int start = Math.Max(0, centre - (int)(span * sr));
        int end = Math.Min(audio.Length, centre + (int)(span * sr));
        int count = Math.Max(0, end - start) / size;
        if (count < 3)
        {
            return 0.0;
        }
        return FrameDb(audio.AsSpan(start, count * size), size).Min();
    }

    /// <summary>audio_seam: (score, detail) for the audio either side of sample <paramref name="centre"/>.</summary>
    public static (double Score, Dictionary<string, object?> Detail) AudioSeam(float[] audio, int centre, int sr = SampleRate, double window = Window)
    {
        int pad = (int)(window * sr);
        int p0 = Math.Max(0, centre - pad);
        int pc = Math.Max(0, Math.Min(centre, audio.Length) - p0);
        int nc = Math.Max(0, Math.Min(audio.Length, centre + pad) - centre);
        if (pc < 512 || nc < 512)
        {
            return (0.5, new Dictionary<string, object?> { ["note"] = "样本不足" });
        }
        ReadOnlySpan<float> prev = audio.AsSpan(p0, pc), next = audio.AsSpan(centre, nc);
        double drop = CrossSeamDropDb(audio, centre, sr);
        double tail = TailDropDb(audio, centre, sr);
        double bandGap = Math.Abs(BandEnergy(prev) - BandEnergy(next));
        double centPrev = SpectralCentroid(prev), centNext = SpectralCentroid(next);
        double centGap = Math.Abs(centPrev - centNext);
        double centRatio = Py.Max(centPrev, centNext) / Py.Max(Py.Min(centPrev, centNext), 1.0);
        double hiGap = Math.Abs(HighRatio(prev) - HighRatio(next));
        double[] mPrev = MfccLike(prev), mNext = MfccLike(next);
        double[] diffs = mPrev.Select((v, i) => Math.Abs(v - mNext[i])).ToArray();
        double mfccGap = NumpyMath.PairwiseSum(diffs) / diffs.Length;
        double sTransient = Py.Max(0.0, Py.Min(1.0, 1.0 - ((Py.Max(drop, tail) - HardCutDrop) / 18.0)));
        double sBand = Py.Max(0.0, Py.Min(1.0, 1.0 - (bandGap / 15.0)));
        bool toneBroken = centRatio >= CentroidRatioBreak || hiGap >= HighRatioBreak;
        double sTone = toneBroken ? 0.05 : Py.Max(0.0, Py.Min(1.0, 1.0 - ((centRatio - 1.0) / (CentroidRatioBreak - 1.0))));
        double sMfcc = Py.Max(0.0, Py.Min(1.0, 1.0 - (mfccGap / 2.5)));
        double valley = ValleyDb(audio, centre, sr);
        bool natural = (valley < -42.0 && bandGap <= 12.0) || ((drop <= HardCutDrop || tail <= HardCutDrop) && bandGap <= 6.0);
        if (toneBroken)
        {
            natural = false;
        }
        double score;
        if (natural)
        {
            score = Py.Min(1.0, 0.55 + (0.45 * Py.Min(1.0, sBand + 0.25)));
        }
        else
        {
            double product = Py.Max(sTransient, 0.05) * Py.Max(sBand, 0.05) * Py.Max(sTone, 0.05) * Py.Max(sMfcc, 0.05);
            score = Math.Pow(product, 1.0 / 4);
        }
        return (Py.Round(score, 3), new Dictionary<string, object?>
        {
            ["cross_drop_db"] = Py.Round(drop, 1),
            ["tail_drop_db_per_10ms"] = Py.Round(tail, 1),
            ["valley_db"] = Py.Round(valley, 1),
            ["band_db_gap"] = Py.Round(bandGap, 1),
            ["centroid_gap_hz"] = Py.Round(centGap, 0),
            ["centroid_ratio"] = Py.Round(centRatio, 2),
            ["hi_ratio_gap"] = Py.Round(hiGap, 2),
            ["tone_broken"] = toneBroken,
            ["tone_maskable"] = CentroidRatioMask <= centRatio && centRatio < CentroidRatioBreak && hiGap < HighRatioBreak,
            ["mfcc_gap"] = Py.Round(mfccGap, 2),
            ["natural_pause"] = natural,
        });
    }

    private static float[] ChannelHist(BgrFrame frame, int channel)
    {
        var counts = new float[32];
        byte[] p = frame.Pixels;
        for (int i = 0; i < frame.PixelCount; i++)
        {
            var (h, s, v) = FrameHistograms.Hsv(p[3 * i], p[(3 * i) + 1], p[(3 * i) + 2]);
            int bin = channel switch
            {
                0 => Math.Min(31, (int)Math.Floor(h * (32 / 180.0))),
                1 => s >> 3,
                _ => v >> 3,
            };
            counts[bin]++;
        }
        double norm = 0.0;
        for (int i = 0; i + 3 < counts.Length; i += 4)
        {
            double v0 = counts[i], v1 = counts[i + 1], v2 = counts[i + 2], v3 = counts[i + 3];
            norm += (v0 * v0) + (v1 * v1) + (v2 * v2) + (v3 * v3);
        }
        float scale = (float)(Math.Sqrt(norm) > double.Epsilon ? 1.0 / Math.Sqrt(norm) : 0.0);
        for (int i = 0; i < counts.Length; i++)
        {
            counts[i] *= scale;
        }
        return counts;
    }

    /// <summary>visual_seam: (score, detail) for the frames either side of the seam (both already 320×180).</summary>
    public static (double Score, Dictionary<string, object?> Detail) VisualSeam(BgrFrame? a, BgrFrame? b)
    {
        if (a is null || b is null || a.Width != b.Width || a.Height != b.Height)
        {
            return (0.5, new Dictionary<string, object?> { ["note"] = "读帧失败" });
        }
        double histCorr = 0.0;
        for (int ch = 0; ch < 3; ch++)
        {
            histCorr += FrameHistograms.Correlation(ChannelHist(a, ch), ChannelHist(b, ch));
        }
        histCorr /= 3.0;
        byte[] ga = VisualCritic.Gray(a), gb = VisualCritic.Gray(b);
        double meanA = ga.Sum(v => (double)v) / ga.Length, meanB = gb.Sum(v => (double)v) / gb.Length;
        double num = 0, da = 0, db = 0;
        for (int i = 0; i < ga.Length; i++)
        {
            double x = ga[i] - meanA, y = gb[i] - meanB;
            num += x * y;
            da += x * x;
            db += y * y;
        }
        double ssim = da > 0 && db > 0 ? num / Math.Sqrt(da * db) : 0.0;
        double brightGap = Math.Abs(meanA - meanB);
        double sHist = Py.Max(0.0, Py.Min(1.0, (histCorr + 1) / 2));
        double sStruct = Py.Max(0.0, Py.Min(1.0, (ssim + 1) / 2));
        double sBright = Py.Max(0.0, Py.Min(1.0, 1.0 - (brightGap / 60.0)));
        double score = Math.Pow(Py.Max(sHist, 0.05) * Py.Max(sStruct, 0.05) * Py.Max(sBright, 0.05), 1.0 / 3);
        return (Py.Round(score, 3), new Dictionary<string, object?>
        {
            ["hist_corr"] = Py.Round(histCorr, 2), ["ssim"] = Py.Round(ssim, 2), ["brightness_gap"] = Py.Round(brightGap, 0),
        });
    }

    /// <summary>combine: the seam's total, sound weighted 0.7 by default.</summary>
    public static double Combine(double audioScore, double visualScore, double audioWeight = 0.7)
    {
        double weight = Py.Max(0.0, Py.Min(1.0, audioWeight));
        return Py.Round((weight * audioScore) + ((1.0 - weight) * visualScore), 3);
    }

    /// <summary>_is_bridge: piece <paramref name="index"/> continues the previous one's source (a fade or micro-bridge).</summary>
    public static bool IsBridge(IReadOnlyList<(double Out, double Src, double Dur)> stamps, int index, double gap = 0.05)
    {
        if (index <= 0 || index >= stamps.Count)
        {
            return false;
        }
        var prev = stamps[index - 1];
        return Math.Abs((prev.Src + prev.Dur) - stamps[index].Src) <= gap;
    }

    /// <summary>The seams score_seams evaluates: (output time, piece number) for every real cut away from the ends.</summary>
    public static List<(double At, int Index)> SeamsToScore(IReadOnlyList<(double Out, double Src, double Dur)> stamps, IReadOnlyList<double>? smoothAt,
        double total, double window = Window)
    {
        var result = new List<(double, int)>();
        if (stamps.Count < 2)
        {
            return result;
        }
        bool haveSmooth = smoothAt is { Count: > 0 };
        double cursor = 0.0;
        for (int index = 0; index < stamps.Count - 1; index++)
        {
            cursor += stamps[index].Dur;
            double at = cursor;
            if (haveSmooth && smoothAt!.Any(x => Math.Abs(at - x) <= 0.05))
            {
                continue;
            }
            if (!haveSmooth && (IsBridge(stamps, index) || IsBridge(stamps, index + 1)))
            {
                continue;
            }
            if (at <= window + 0.1 || at >= total - window - 0.1)
            {
                continue;
            }
            result.Add((at, index + 1));
        }
        return result;
    }

    /// <summary>summarize: counts of smooth, noticeable and jarring seams, the eight worst first.</summary>
    public static Dictionary<string, object?> Summarize(IReadOnlyList<Dictionary<string, object?>> rows, double gate = ScoreGate)
    {
        double Total(Dictionary<string, object?> r) => PyObj.Float(r["total"]) ?? 0.0;
        int bad = rows.Count(r => Total(r) < gate);
        int warn = rows.Count(r => gate <= Total(r) && Total(r) < 0.75);
        return new Dictionary<string, object?>
        {
            ["schema"] = "smartcut.seam-continuity", ["schema_version"] = 1L, ["gate"] = gate, ["count"] = (long)rows.Count,
            ["ok"] = (long)(rows.Count - bad - warn), ["warn"] = (long)warn, ["bad"] = (long)bad, ["passed"] = bad == 0,
            ["worst"] = rows.OrderBy(Total).Take(8).Select(r => (object?)r).ToList(),
            ["seams"] = rows.Select(r => (object?)r).ToList(),
        };
    }
}
