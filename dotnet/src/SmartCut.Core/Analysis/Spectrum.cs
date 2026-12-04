namespace SmartCut.Core.Analysis;

/// <summary>
/// The few numpy spectrum helpers the seam checks use: np.hanning, np.fft.rfftfreq and the
/// magnitudes of np.fft.rfft for any length (radix-2 for powers of two, Bluestein otherwise).
/// The values agree with numpy's to rounding, not to the last bit.
/// </summary>
public static class Spectrum
{
    /// <summary>np.hanning(m): 0.5 - 0.5·cos(2πn/(m-1)); [1.0] for one point, empty for none.</summary>
    public static double[] Hanning(int m)
    {
        if (m <= 0)
        {
            return [];
        }
        if (m == 1)
        {
            return [1.0];
        }
        var window = new double[m];
        for (int n = 0; n < m; n++)
        {
            window[n] = 0.5 - (0.5 * Math.Cos(2.0 * Math.PI * n / (m - 1)));
        }
        return window;
    }

    /// <summary>np.fft.rfftfreq(n, 1/sampleRate): k·(1/(n·d)) for k = 0..n/2.</summary>
    public static double[] RfftFreq(int n, double sampleRate)
    {
        double step = 1.0 / (n * (1.0 / sampleRate));
        var freq = new double[(n / 2) + 1];
        for (int k = 0; k < freq.Length; k++)
        {
            freq[k] = k * step;
        }
        return freq;
    }

    /// <summary>np.abs(np.fft.rfft(samples · hanning(len))): the magnitude of bins 0..n/2 of the windowed samples.</summary>
    public static double[] WindowedMagnitudes(ReadOnlySpan<float> samples)
    {
        int n = samples.Length;
        double[] window = Hanning(n);
        var re = new double[n];
        for (int i = 0; i < n; i++)
        {
            re[i] = samples[i] * window[i];
        }
        return RfftMagnitudes(re);
    }

    /// <summary>np.abs(np.fft.rfft(values)).</summary>
    public static double[] RfftMagnitudes(double[] values)
    {
        int n = values.Length;
        if (n == 0)
        {
            return [];
        }
        var re = (double[])values.Clone();
        var im = new double[n];
        Transform(re, im);
        var magnitudes = new double[(n / 2) + 1];
        for (int k = 0; k < magnitudes.Length; k++)
        {
            magnitudes[k] = Math.Sqrt((re[k] * re[k]) + (im[k] * im[k]));
        }
        return magnitudes;
    }

    /// <summary>In-place forward DFT of any length.</summary>
    private static void Transform(double[] re, double[] im)
    {
        int n = re.Length;
        if (n <= 1)
        {
            return;
        }
        if ((n & (n - 1)) == 0)
        {
            Radix2(re, im, inverse: false);
        }
        else
        {
            Bluestein(re, im);
        }
    }

    private static void Radix2(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int size = 2; size <= n; size <<= 1)
        {
            double angle = (inverse ? 2.0 : -2.0) * Math.PI / size;
            int half = size / 2;
            for (int k = 0; k < half; k++)
            {
                double wr = Math.Cos(angle * k), wi = Math.Sin(angle * k);
                for (int start = 0; start < n; start += size)
                {
                    int a = start + k, b = a + half;
                    double tr = (re[b] * wr) - (im[b] * wi);
                    double ti = (re[b] * wi) + (im[b] * wr);
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }
        if (inverse)
        {
            for (int i = 0; i < n; i++)
            {
                re[i] /= n;
                im[i] /= n;
            }
        }
    }

    /// <summary>Bluestein's chirp-z: a length-n DFT as a power-of-two convolution.</summary>
    private static void Bluestein(double[] re, double[] im)
    {
        int n = re.Length;
        int m = 1;
        while (m < (2 * n) - 1)
        {
            m <<= 1;
        }
        var cosTable = new double[n];
        var sinTable = new double[n];
        for (int k = 0; k < n; k++)
        {
            // k² mod 2n keeps the angle small, so the chirp stays accurate for long inputs.
            long square = (long)k * k % (2L * n);
            double angle = Math.PI * square / n;
            cosTable[k] = Math.Cos(angle);
            sinTable[k] = Math.Sin(angle);
        }
        var ar = new double[m];
        var ai = new double[m];
        for (int k = 0; k < n; k++)
        {
            ar[k] = (re[k] * cosTable[k]) + (im[k] * sinTable[k]);
            ai[k] = (-re[k] * sinTable[k]) + (im[k] * cosTable[k]);
        }
        var br = new double[m];
        var bi = new double[m];
        br[0] = cosTable[0];
        bi[0] = sinTable[0];
        for (int k = 1; k < n; k++)
        {
            br[k] = br[m - k] = cosTable[k];
            bi[k] = bi[m - k] = sinTable[k];
        }
        Radix2(ar, ai, inverse: false);
        Radix2(br, bi, inverse: false);
        for (int i = 0; i < m; i++)
        {
            double r = (ar[i] * br[i]) - (ai[i] * bi[i]);
            ai[i] = (ar[i] * bi[i]) + (ai[i] * br[i]);
            ar[i] = r;
        }
        Radix2(ar, ai, inverse: true);
        for (int k = 0; k < n; k++)
        {
            re[k] = (ar[k] * cosTable[k]) + (ai[k] * sinTable[k]);
            im[k] = (-ar[k] * sinTable[k]) + (ai[k] * cosTable[k]);
        }
    }
}
