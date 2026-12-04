namespace SmartCut.Core.Analysis;

/// <summary>
/// The numpy operations the audio code relies on, done the numpy way where the order of
/// operations shows in the result: pairwise summation (blocks of 128, eight accumulators),
/// convolve(mode="same"), std, the linear 50th percentile, interp and linspace.
/// </summary>
public static class NumpyMath
{
    /// <summary>numpy's pairwise float32 sum.</summary>
    public static float PairwiseSum(ReadOnlySpan<float> values)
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
            float r0 = values[0], r1 = values[1], r2 = values[2], r3 = values[3];
            float r4 = values[4], r5 = values[5], r6 = values[6], r7 = values[7];
            int i = 8;
            for (; i < n - (n % 8); i += 8)
            {
                r0 += values[i];
                r1 += values[i + 1];
                r2 += values[i + 2];
                r3 += values[i + 3];
                r4 += values[i + 4];
                r5 += values[i + 5];
                r6 += values[i + 6];
                r7 += values[i + 7];
            }
            float res = ((r0 + r1) + (r2 + r3)) + ((r4 + r5) + (r6 + r7));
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

    /// <summary>numpy's pairwise float64 sum.</summary>
    public static double PairwiseSum(ReadOnlySpan<double> values)
    {
        int n = values.Length;
        if (n < 8)
        {
            double res = 0.0;
            for (int i = 0; i < n; i++)
            {
                res += values[i];
            }
            return res;
        }
        if (n <= 128)
        {
            double r0 = values[0], r1 = values[1], r2 = values[2], r3 = values[3];
            double r4 = values[4], r5 = values[5], r6 = values[6], r7 = values[7];
            int i = 8;
            for (; i < n - (n % 8); i += 8)
            {
                r0 += values[i];
                r1 += values[i + 1];
                r2 += values[i + 2];
                r3 += values[i + 3];
                r4 += values[i + 4];
                r5 += values[i + 5];
                r6 += values[i + 6];
                r7 += values[i + 7];
            }
            double res = ((r0 + r1) + (r2 + r3)) + ((r4 + r5) + (r6 + r7));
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

    /// <summary>float(np.sqrt(np.mean(x ** 2))) for float32 samples: squares, sum and division in float32.</summary>
    public static double RmsFloat32(ReadOnlySpan<float> values)
    {
        if (values.Length == 0)
        {
            return double.NaN;
        }
        var squares = new float[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            squares[i] = values[i] * values[i];
        }
        float mean = PairwiseSum(squares) / values.Length;
        return MathF.Sqrt(mean);
    }

    /// <summary>float(np.sqrt(np.mean(x ** 2))) for float64 values.</summary>
    public static double Rms(ReadOnlySpan<double> values)
    {
        if (values.Length == 0)
        {
            return double.NaN;
        }
        var squares = new double[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            squares[i] = values[i] * values[i];
        }
        return Math.Sqrt(PairwiseSum(squares) / values.Length);
    }

    /// <summary>np.convolve(a, v, mode="same"): the centred max(len(a), len(v)) values of the full convolution.</summary>
    public static double[] ConvolveSame(IReadOnlyList<double> a, IReadOnlyList<double> v)
    {
        int n = a.Count, k = v.Count;
        int length = Math.Max(n, k);
        int start = (n + k - 1 - length) / 2;
        var result = new double[length];
        for (int i = 0; i < length; i++)
        {
            int at = start + i;
            double sum = 0.0;
            for (int m = Math.Max(0, at - k + 1); m <= Math.Min(n - 1, at); m++)
            {
                sum += a[m] * v[at - m];
            }
            result[i] = sum;
        }
        return result;
    }

    /// <summary>np.ones(k) / k.</summary>
    public static double[] Box(int k) => Enumerable.Repeat(1.0 / k, k).ToArray();

    /// <summary>np.std (population): the root of the mean squared distance from the mean.</summary>
    public static double Std(ReadOnlySpan<double> values)
    {
        int n = values.Length;
        double mean = PairwiseSum(values) / n;
        var squares = new double[n];
        for (int i = 0; i < n; i++)
        {
            double d = values[i] - mean;
            squares[i] = d * d;
        }
        return Math.Sqrt(PairwiseSum(squares) / n);
    }

    /// <summary>np.percentile(values, 50) with linear interpolation (numpy's _lerp).</summary>
    public static double Median(ReadOnlySpan<double> values)
    {
        double[] sorted = values.ToArray();
        Array.Sort(sorted);
        double index = 0.5 * (sorted.Length - 1);
        int lo = (int)Math.Floor(index);
        int hi = Math.Min(lo + 1, sorted.Length - 1);
        double t = index - lo;
        double a = sorted[lo], b = sorted[hi];
        double diff = b - a;
        return t >= 0.5 ? b - (diff * (1 - t)) : a + (diff * t);
    }

    /// <summary>np.interp(x, 0..len(fp)-1, fp): linear between the points, the end values beyond them.</summary>
    public static double InterpIndex(double x, IReadOnlyList<double> fp)
    {
        int last = fp.Count - 1;
        if (x <= 0)
        {
            return fp[0];
        }
        if (x >= last)
        {
            return fp[last];
        }
        int j = (int)Math.Floor(x);
        if (x == j)
        {
            return fp[j];
        }
        double slope = (fp[j + 1] - fp[j]) / 1.0;
        return (slope * (x - j)) + fp[j];
    }

    /// <summary>np.linspace(start, stop, num, dtype=float32): i·step + start in float64, the last point exactly stop.</summary>
    public static float[] LinspaceFloat32(double start, double stop, int num)
    {
        if (num <= 0)
        {
            return [];
        }
        var result = new float[num];
        if (num == 1)
        {
            result[0] = (float)start;
            return result;
        }
        double step = (stop - start) / (num - 1);
        for (int i = 0; i < num; i++)
        {
            result[i] = (float)((i * step) + start);
        }
        result[num - 1] = (float)stop;
        return result;
    }
}
