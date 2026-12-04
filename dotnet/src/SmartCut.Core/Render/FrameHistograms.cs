namespace SmartCut.Core.Render;

/// <summary>A decoded picture: rows of B, G, R bytes (OpenCV's channel order), no padding.</summary>
public sealed record BgrFrame(int Width, int Height, byte[] Pixels)
{
    public int PixelCount => Width * Height;
}

/// <summary>
/// The picture comparisons of the transition judge and the shot detector, done the way
/// OpenCV and numpy do them: autocut._hist_distance (HSV hue × saturation histograms,
/// min-max normalised, 1 − correlation) and frames.shot_boundaries over 8×8×8 BGR histograms.
/// </summary>
public static class FrameHistograms
{
    private const int HsvShift = 12;
    private static readonly int[] SaturationDivide = BuildTable(255.0, 1.0);
    private static readonly int[] HueDivide = BuildTable(180.0, 6.0);

    /// <summary>OpenCV's RGB2HSV_b tables: saturate_cast&lt;int&gt;((scale &lt;&lt; 12) / (factor·i)), 0 at 0.</summary>
    private static int[] BuildTable(double scale, double factor)
    {
        var table = new int[256];
        for (int i = 1; i < 256; i++)
        {
            table[i] = (int)Math.Round(scale * (1 << HsvShift) / (factor * i), MidpointRounding.ToEven);
        }
        return table;
    }

    /// <summary>cv2.cvtColor(BGR2HSV) for one 8-bit pixel: hue 0..179, saturation and value 0..255.</summary>
    public static (int H, int S, int V) Hsv(byte blue, byte green, byte red)
    {
        int b = blue, g = green, r = red;
        int v = Math.Max(b, Math.Max(g, r));
        int vmin = Math.Min(b, Math.Min(g, r));
        int diff = v - vmin;
        int vr = v == r ? -1 : 0;
        int vg = v == g ? -1 : 0;
        int s = ((diff * SaturationDivide[v]) + (1 << (HsvShift - 1))) >> HsvShift;
        int h = (vr & (g - b)) + (~vr & ((vg & (b - r + (2 * diff))) + (~vg & (r - g + (4 * diff)))));
        h = ((h * HueDivide[diff]) + (1 << (HsvShift - 1))) >> HsvShift;
        h += h < 0 ? 180 : 0;
        return (h, s, v);
    }

    /// <summary>calcHist's uniform 8-bit bin: floor(j · bins/range), clamped into the histogram.</summary>
    private static int[] BinTable(int bins, double range)
    {
        double a = bins / range;
        var table = new int[256];
        for (int j = 0; j < 256; j++)
        {
            int index = (int)Math.Floor((j * a) + -0.0);
            table[j] = Math.Max(Math.Min(index, bins - 1), 0);
        }
        return table;
    }

    private static readonly int[] HueBins = BinTable(30, 180.0);
    private static readonly int[] SaturationBins = BinTable(32, 256.0);
    private static readonly int[] ColourBins = BinTable(8, 256.0);

    /// <summary>The 30×32 hue/saturation histogram, min-max normalised to 0..1 in float as cv2.normalize leaves it.</summary>
    public static float[] HueSaturation(BgrFrame frame)
    {
        var counts = new int[30 * 32];
        byte[] p = frame.Pixels;
        for (int i = 0, n = frame.PixelCount; i < n; i++)
        {
            var (h, s, _) = Hsv(p[3 * i], p[(3 * i) + 1], p[(3 * i) + 2]);
            // Hue tops out at 179, inside the [0, 180) range, so every pixel lands in a bin.
            counts[(HueBins[h] * 32) + SaturationBins[s]]++;
        }
        int min = counts.Min(), max = counts.Max();
        // normalize(NORM_MINMAX, 0, 1) on a float histogram: scale and shift rounded to float.
        float scale = (float)(max - min > double.Epsilon ? 1.0 / (max - min) : 0.0);
        float shift = 0f - (float)(min * (double)scale);
        var result = new float[counts.Length];
        for (int i = 0; i < counts.Length; i++)
        {
            result[i] = ((float)counts[i] * scale) + shift;
        }
        return result;
    }

    /// <summary>cv2.compareHist(HISTCMP_CORREL).</summary>
    public static double Correlation(float[] first, float[] second)
    {
        double s1 = 0, s2 = 0, s11 = 0, s12 = 0, s22 = 0;
        for (int j = 0; j < first.Length; j++)
        {
            double a = first[j], b = second[j];
            s12 += a * b;
            s1 += a;
            s11 += a * a;
            s2 += b;
            s22 += b * b;
        }
        double scale = 1.0 / first.Length;
        double num = s12 - (s1 * s2 * scale);
        double denom2 = (s11 - (s1 * s1 * scale)) * (s22 - (s2 * s2 * scale));
        return Math.Abs(denom2) > double.Epsilon ? num / Math.Sqrt(denom2) : 1.0;
    }

    /// <summary>_hist_distance: 0 for the same picture, towards 1 the less alike; 1 when either is missing.</summary>
    public static double Distance(BgrFrame? first, BgrFrame? second)
    {
        if (first is null || second is null)
        {
            return 1.0;
        }
        return Py.Max(0.0, 1.0 - Correlation(HueSaturation(first), HueSaturation(second)));
    }

    /// <summary>frames.sample_features' histogram: 8×8×8 BGR bins divided by the pixel count, in float32.</summary>
    public static float[] Colour(BgrFrame frame)
    {
        var counts = new int[512];
        byte[] p = frame.Pixels;
        for (int i = 0, n = frame.PixelCount; i < n; i++)
        {
            counts[(ColourBins[p[3 * i]] * 64) + (ColourBins[p[(3 * i) + 1]] * 8) + ColourBins[p[(3 * i) + 2]]]++;
        }
        // h / (h.sum() + 1e-9): the float32 sum is the exact pixel count, and adding 1e-9 rounds back to it.
        float total = (float)((double)frame.PixelCount + 1e-9);
        var result = new float[512];
        for (int i = 0; i < 512; i++)
        {
            result[i] = counts[i] / total;
        }
        return result;
    }

    /// <summary>numpy's pairwise float32 sum (eight accumulators per block of up to 128).</summary>
    private static float PairwiseSum(ReadOnlySpan<float> values)
    {
        int n = values.Length;
        if (n < 8)
        {
            float res = 0f;
            for (int i = 0; i < n; i++)
            {
                res += values[i];
            }
            return res;
        }
        if (n <= 128)
        {
            Span<float> r = stackalloc float[8];
            for (int j = 0; j < 8; j++)
            {
                r[j] = values[j];
            }
            int i = 8;
            for (; i < n - (n % 8); i += 8)
            {
                for (int j = 0; j < 8; j++)
                {
                    r[j] += values[i + j];
                }
            }
            float res = ((r[0] + r[1]) + (r[2] + r[3])) + ((r[4] + r[5]) + (r[6] + r[7]));
            for (; i < n; i++)
            {
                res += values[i];
            }
            return res;
        }
        int n2 = n / 2;
        n2 -= n2 % 8;
        return PairwiseSum(values[..n2]) + PairwiseSum(values[n2..]);
    }

    /// <summary>
    /// frames.shot_boundaries: the times where the half-L1 change between neighbouring
    /// histograms reaches <paramref name="threshold"/> and is a local maximum, at least
    /// <paramref name="minGap"/> seconds apart. Computed in float32 like the numpy original.
    /// </summary>
    public static List<double> ShotBoundaries(IReadOnlyList<double> times, IReadOnlyList<float[]> histograms, double threshold = 0.45, double minGap = 0.8)
    {
        var cuts = new List<double>();
        if (histograms.Count < 3)
        {
            return cuts;
        }
        var d = new float[histograms.Count - 1];
        var row = new float[512];
        for (int i = 0; i < d.Length; i++)
        {
            float[] a = histograms[i + 1], b = histograms[i];
            for (int j = 0; j < row.Length; j++)
            {
                row[j] = Math.Abs(a[j] - b[j]);
            }
            d[i] = 0.5f * (0f + PairwiseSum(row));
        }
        float limit = (float)threshold;
        foreach (int i in Enumerable.Range(1, Math.Max(0, d.Length - 2)))
        {
            if (d[i] >= limit && d[i] >= d[i - 1] && d[i] >= d[i + 1])
            {
                double t = times[i + 1];
                if (cuts.Count == 0 || t - cuts[^1] >= minGap)
                {
                    cuts.Add(t);
                }
            }
        }
        return cuts;
    }
}
