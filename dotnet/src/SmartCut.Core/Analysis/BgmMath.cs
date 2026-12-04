using System.Buffers.Binary;

namespace SmartCut.Core.Analysis;

/// <summary>A track's level curve: one smoothed dB value per second, and its length.</summary>
public sealed record BgmLevels(double Duration, double[] Db);

/// <summary>
/// The arithmetic of bgm.py: which track (seeded choice), which stretch of it (the steadiest,
/// not silent, away from the ends), evening out its swells, dips at the seams, and the
/// crossfaded loop written as 16-bit stereo. Stereo audio is interleaved left/right floats.
/// The float32 steps follow numpy's types, so the samples agree with Python's to a unit or two.
/// </summary>
public static class BgmMath
{
    /// <summary>LUFS_RMS_OFFSET: loudness target above the RMS level, calibrated by ear.</summary>
    public const double LufsRmsOffset = 2.6;

    /// <summary>pick_track: random.Random(seed or "bgm").choice(tracks); null for no tracks.</summary>
    public static string? PickTrack(IReadOnlyList<string> tracks, string? seed) =>
        tracks.Count == 0 ? null : new PyRandom(string.IsNullOrEmpty(seed) ? "bgm" : seed).Choice(tracks);

    /// <summary>analyze: per-second RMS in dB of 16 kHz mono samples, smoothed over three seconds; null under three seconds.</summary>
    public static BgmLevels? Analyze(float[] samples)
    {
        const int per = 16000;
        if (samples.Length < per)
        {
            return null;
        }
        int n = samples.Length / per;
        if (n < 3)
        {
            return null;
        }
        var db = new double[n];
        for (int i = 0; i < n; i++)
        {
            float rms = (float)NumpyMath.RmsFloat32(samples.AsSpan(i * per, per));
            db[i] = 20f * MathF.Log10(Math.Max(rms, 1e-6f));
        }
        return new BgmLevels(samples.Length / 16000.0, NumpyMath.ConvolveSame(db, NumpyMath.Box(3)));
    }

    /// <summary>best_window: (start s, length s, its dB spread) of the steadiest, least silent, loudest stretch.</summary>
    public static (double Start, double Length, double Steady) BestWindow(BgmLevels info, double segLen = 150.0)
    {
        double[] db = info.Db;
        int n = db.Length;
        int length = (int)Py.Min(segLen, Py.Max(20, n * 0.9));
        if (n <= length + 2)
        {
            return (0.0, n, 0.0);
        }
        int margin = Math.Max(2, (int)(n * 0.06));
        int step = Math.Max(1, (n - length) / 60);
        (double Score, int Start, double Steady)? best = null;
        for (int s = margin; s < Math.Max(margin + 1, n - length - margin + 1); s += step)
        {
            ReadOnlySpan<double> w = db.AsSpan(s, Math.Min(length, n - s));
            double steady = NumpyMath.Std(w);
            int quiet = 0;
            foreach (double v in w)
            {
                quiet += v < -55 ? 1 : 0;
            }
            double silent = quiet / (double)w.Length;
            double loud = -NumpyMath.Median(w);
            double score = -((1.6 * steady) + (6.0 * silent)) - (0.15 * loud);
            if (best is null || score > best.Value.Score)
            {
                best = (score, s, steady);
            }
        }
        if (best is null)
        {
            return (0.0, Py.Min(segLen, n), 0.0);
        }
        // round() of an np.float64 is numpy's: rint(x * 100) / 100.
        return (best.Value.Start, length, Math.Round(best.Value.Steady * 100.0, MidpointRounding.ToEven) / 100.0);
    }

    private static float[] Mono(float[] stereo)
    {
        var mono = new float[stereo.Length / 2];
        for (int i = 0; i < mono.Length; i++)
        {
            mono[i] = (stereo[2 * i] + stereo[(2 * i) + 1]) / 2f;
        }
        return mono;
    }

    /// <summary>
    /// even_out: a slow automatic gain that pulls 2-second windows towards the target (strength
    /// 0.7, at most ±12 dB), its gain curve smoothed, then scaled back to the original overall level.
    /// </summary>
    public static float[] EvenOut(float[] stereo, int sr, double levelDb, double window = 2.0, double strength = 0.7, double maxDb = 12.0)
    {
        int n = stereo.Length / 2;
        if (n == 0)
        {
            return stereo;
        }
        float[] mono = Mono(stereo);
        int hop = Math.Max(1, (int)(0.25 * sr));
        int frames = Math.Max(1, n / hop);
        var rms = new double[frames];
        for (int i = 0; i < frames; i++)
        {
            int start = Math.Min(i * hop, n);
            int count = Math.Min(hop, n - start);
            rms[i] = count > 0 ? Py.Max(NumpyMath.RmsFloat32(mono.AsSpan(start, count)), 1e-6) : 1e-6;
        }
        int k = Math.Max(1, (int)(window / 0.25));
        double[] kernel = NumpyMath.Box(k);
        double[] smooth = NumpyMath.ConvolveSame(rms, kernel);
        double target = Math.Pow(10, levelDb / 20.0);
        double low = Math.Pow(10, -maxDb / 20.0), high = Math.Pow(10, maxDb / 20.0);
        var gain = new double[smooth.Length];
        for (int i = 0; i < gain.Length; i++)
        {
            gain[i] = Math.Clamp(Math.Pow(target / Py.Max(smooth[i], 1e-6), strength), low, high);
        }
        double[] gs = NumpyMath.ConvolveSame(gain, kernel);
        var y = new double[stereo.Length];
        for (int i = 0; i < n; i++)
        {
            double g = NumpyMath.InterpIndex(i / (double)hop, gs);
            y[2 * i] = stereo[2 * i] * g;
            y[(2 * i) + 1] = stereo[(2 * i) + 1] * g;
        }
        double baseLevel = NumpyMath.RmsFloat32(stereo);
        baseLevel = baseLevel != 0 ? baseLevel : 1e-6;
        double current = NumpyMath.Rms(y);
        current = current != 0 ? current : 1e-6;
        double scale = baseLevel / current;
        var result = new float[stereo.Length];
        for (int i = 0; i < y.Length; i++)
        {
            result[i] = (float)Math.Clamp(y[i] * scale, -1.0, 1.0);
        }
        return result;
    }

    /// <summary>_frame_db: (times, dB) of 60 ms frames every 20 ms, in float32 like numpy.</summary>
    public static (double[] Times, float[] Db) FrameDb(float[] mono, int sr, int hopMs = 20, int winMs = 60)
    {
        int hop = Math.Max(1, sr * hopMs / 1000);
        int win = Math.Max(hop + 1, sr * winMs / 1000);
        int n = Math.Max(0, 1 + (int)Math.Floor((mono.Length - win) / (double)hop));
        var times = new double[n];
        var db = new float[n];
        var squares = new float[win];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < win; j++)
            {
                float v = mono[(i * hop) + j];
                squares[j] = v * v;
            }
            float rms = MathF.Sqrt((NumpyMath.PairwiseSum(squares) / win) + 1e-12f);
            db[i] = 20f * MathF.Log10(Math.Max(rms, 1e-6f));
            times[i] = i * hop / (double)sr;
        }
        return (times, db);
    }

    /// <summary>
    /// snap_segment_to_valleys: move the way in to the quietest point of the first 15% and the
    /// way out to the quietest of the last 25%. Returns the frames kept, the seconds dropped at
    /// the start and at the end.
    /// </summary>
    public static (float[] Segment, double In, double Out) SnapToValleys(float[] stereo, int sr, double headFrac = 0.15, double tailFrac = 0.25, double minKeep = 0.5)
    {
        int n = stereo.Length / 2;
        if (n < sr)
        {
            return (stereo, 0.0, 0.0);
        }
        var (tt, db) = FrameDb(Mono(stereo), sr);
        if (db.Length < 8)
        {
            return (stereo, 0.0, 0.0);
        }
        double[] sm = NumpyMath.ConvolveSame(db.Select(v => (double)v).ToArray(), NumpyMath.Box(3));
        int headEnd = Math.Max(2, (int)(sm.Length * headFrac));
        int tailStart = Math.Min(sm.Length - 2, (int)(sm.Length * (1.0 - tailFrac)));
        int cutIn = ArgMin(sm, 0, headEnd);
        int cutOut = tailStart + ArgMin(sm, tailStart, sm.Length);
        double tIn = cutIn > 0 ? tt[cutIn] : 0.0;
        double tOut = cutOut < tt.Length ? tt[cutOut] : n / (double)sr;
        if (tOut - tIn < minKeep * n / sr)
        {
            return (stereo, 0.0, 0.0);
        }
        int a = (int)(tIn * sr), b = (int)(tOut * sr);
        return (stereo[(2 * a)..(2 * b)], tIn, (n - b) / (double)sr);
    }

    private static int ArgMin(double[] values, int from, int to)
    {
        int best = from;
        for (int i = from + 1; i < to; i++)
        {
            if (values[i] < values[best])
            {
                best = i;
            }
        }
        return best - from;
    }

    /// <summary>apply_dip: a raised-cosine dip of <paramref name="dipDb"/> over <paramref name="dipSec"/> around each time.</summary>
    public static float[] ApplyDip(float[] stereo, int sr, IReadOnlyList<double>? times, double dipDb = 4.0, double dipSec = 1.2)
    {
        if (times is null || times.Count == 0 || dipDb <= 0)
        {
            return stereo;
        }
        int n = stereo.Length / 2;
        var env = new float[n];
        Array.Fill(env, 1f);
        int half = Math.Max(1, (int)(dipSec * sr / 2.0));
        // (1.0 - depth) is a Python float, cast to float32 when it meets the float32 array.
        float shallow = (float)(1.0 - Math.Pow(10, -Math.Abs(dipDb) / 20.0));
        foreach (double t in times)
        {
            int c = (int)(t * sr);
            if (c < 0 || c >= n)
            {
                continue;
            }
            int lo = Math.Max(0, c - half), hi = Math.Min(n, c + half);
            if (hi <= lo)
            {
                continue;
            }
            float[] w = NumpyMath.LinspaceFloat32(0.0, 2.0 * Math.PI, hi - lo);
            for (int i = 0; i < w.Length; i++)
            {
                float dip = 1f - (shallow * (0.5f - (0.5f * MathF.Cos(w[i]))));
                env[lo + i] = Math.Min(env[lo + i], dip);
            }
        }
        var result = new float[stereo.Length];
        for (int i = 0; i < n; i++)
        {
            result[2 * i] = stereo[2 * i] * env[i];
            result[(2 * i) + 1] = stereo[(2 * i) + 1] * env[i];
        }
        return result;
    }

    /// <summary>A float32 sample as the 16-bit value numpy's (clip(x, -1, 1) * 32767).astype("&lt;i2") gives.</summary>
    public static short ToInt16(float value) => (short)(Math.Clamp(value, -1f, 1f) * 32767f);

    /// <summary>Scales every sample by a gain, clipped to ±1, in float32 as seg * gain does.</summary>
    public static float[] Gain(float[] samples, double gain)
    {
        float g = (float)gain;
        var result = new float[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            result[i] = Math.Clamp(samples[i] * g, -1f, 1f);
        }
        return result;
    }

    /// <summary>
    /// build_loop up to the loop: snap (optional), even out and match loudness (or RMS), dips,
    /// then a final RMS correction when more than 0.5 dB off. <paramref name="lufs"/> measures
    /// the integrated loudness of a stereo segment (null when FFmpeg could not).
    /// </summary>
    public static float[] PrepareSegment(float[] stereo, int sr, double levelDb, bool loudnorm, bool seamSnap,
        Func<float[], double?> lufs, IReadOnlyList<double>? dipTimes, double dipDb, double dipSec)
    {
        float[] seg = stereo;
        if (seamSnap)
        {
            seg = SnapToValleys(seg, sr).Segment;
        }
        double target = Math.Pow(10, levelDb / 20.0);
        if (loudnorm)
        {
            seg = EvenOut(seg, sr, levelDb);
            double? current = lufs(seg);
            if (current is double measured)
            {
                seg = Gain(seg, Math.Pow(10, (levelDb + LufsRmsOffset - measured) / 20.0));
            }
            else
            {
                double rms = NumpyMath.RmsFloat32(seg);
                seg = Gain(seg, target / (rms != 0 ? rms : 1e-6));
            }
        }
        else
        {
            double rms = NumpyMath.RmsFloat32(seg);
            seg = Gain(seg, target / (rms != 0 ? rms : 1e-6));
        }
        if (dipTimes is { Count: > 0 })
        {
            seg = ApplyDip(seg, sr, dipTimes, dipDb, dipSec);
        }
        double finalRms = NumpyMath.RmsFloat32(seg);
        double currentDb = 20.0 * Math.Log10(finalRms != 0 ? finalRms : 1e-6);
        if (Math.Abs(currentDb - levelDb) > 0.5)
        {
            seg = Gain(seg, Math.Pow(10, (levelDb - currentDb) / 20.0));
        }
        return seg;
    }

    /// <summary>
    /// build_loop's loop: the segment repeated with crossfades of <paramref name="xfade"/>
    /// seconds until exactly <paramref name="totalSec"/>, faded in and out, as 16-bit stereo.
    /// </summary>
    public static short[] Loop(float[] seg, int sr, double totalSec, double xfade, double fadeIn, double fadeOut)
    {
        int frames = seg.Length / 2;
        int xf = Math.Max(1, (int)(xfade * sr));
        if (xf * 2 > frames)
        {
            xf = Math.Max(1, frames / 4);
        }
        int need = (int)(totalSec * sr);
        float[] ramp = NumpyMath.LinspaceFloat32(0.0, 1.0, xf);
        int nFadeIn = Math.Max(1, (int)(fadeIn * sr));
        int nFadeOut = Math.Max(1, (int)(fadeOut * sr));
        float[] rampIn = NumpyMath.LinspaceFloat32(0, 1, nFadeIn);
        float[] rampOut = NumpyMath.LinspaceFloat32(1, 0, nFadeOut);
        var output = new List<short>(need * 2);
        int written = 0;
        float[]? pending = null;
        bool first = true;
        while (written < need)
        {
            float[] chunk = (float[])seg.Clone();
            if (pending is not null)
            {
                int n = Math.Min(pending.Length, chunk.Length) / 2;
                for (int i = 0; i < n; i++)
                {
                    float r = ramp[i];
                    for (int c = 0; c < 2; c++)
                    {
                        int at = (2 * i) + c;
                        chunk[at] = (pending[at] * (1f - r)) + (chunk[at] * r);
                    }
                }
            }
            int bodyFrames = Math.Max(1, frames - xf);
            bodyFrames = Math.Min(bodyFrames, frames);
            if (written + bodyFrames > need)
            {
                bodyFrames = need - written;
            }
            float[] body = chunk[..(2 * bodyFrames)];
            if (first && bodyFrames > nFadeIn)
            {
                for (int i = 0; i < nFadeIn; i++)
                {
                    body[2 * i] *= rampIn[i];
                    body[(2 * i) + 1] *= rampIn[i];
                }
                first = false;
            }
            if (written + bodyFrames >= need && bodyFrames > nFadeOut)
            {
                int offset = bodyFrames - nFadeOut;
                for (int i = 0; i < nFadeOut; i++)
                {
                    body[2 * (offset + i)] *= rampOut[i];
                    body[(2 * (offset + i)) + 1] *= rampOut[i];
                }
            }
            foreach (float v in body)
            {
                output.Add(ToInt16(v));
            }
            written += bodyFrames;
            pending = frames <= xf ? null : chunk[(2 * (frames - xf))..];
        }
        return output.ToArray();
    }

    /// <summary>
    /// _calibrate_wav_level: bring the written loop's real RMS (fades included) to the level,
    /// unless within 0.3 dB; at most ±12 dB.
    /// </summary>
    public static short[] Calibrate(short[] pcm, double wantDb, double tolerance = 0.3, double maxGainDb = 12.0)
    {
        if (pcm.Length == 0)
        {
            return pcm;
        }
        var data = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i++)
        {
            data[i] = pcm[i] / 32768f;
        }
        double rms = NumpyMath.RmsFloat32(data);
        double current = 20.0 * Math.Log10(rms != 0 ? rms : 1e-9);
        if (Math.Abs(current - wantDb) <= tolerance)
        {
            return pcm;
        }
        double gainDb = Py.Max(-maxGainDb, Py.Min(maxGainDb, wantDb - current));
        float g = (float)Math.Pow(10, gainDb / 20.0);
        var result = new short[pcm.Length];
        for (int i = 0; i < data.Length; i++)
        {
            result[i] = (short)(Math.Clamp(data[i] * g, -1f, 1f) * 32767f);
        }
        return result;
    }

    /// <summary>A 16-bit stereo WAV file of the samples.</summary>
    public static byte[] Wav(short[] pcm, int sr, int channels = 2)
    {
        var bytes = new byte[44 + (pcm.Length * 2)];
        void Text(int at, string value)
        {
            for (int i = 0; i < 4; i++)
            {
                bytes[at + i] = (byte)value[i];
            }
        }
        Text(0, "RIFF");
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 36 + (pcm.Length * 2));
        Text(8, "WAVE");
        Text(12, "fmt ");
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), sr);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), sr * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 16);
        Text(36, "data");
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), pcm.Length * 2);
        for (int i = 0; i < pcm.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(44 + (2 * i)), pcm[i]);
        }
        return bytes;
    }

    /// <summary>mix_into's FFmpeg arguments and log lines: the BGM under the video's sound, video copied.</summary>
    public static (List<string> Command, List<string> Log) MixCommand(string ffmpeg, string video, string output, string bgmWav,
        double duckDb = 0.0, double attackMs = 30, double releaseMs = 600)
    {
        var log = new List<string>();
        string graph;
        if (duckDb > 0.01)
        {
            double ratio = Py.Max(2.0, Py.Min(20.0, duckDb));
            graph = "[0:a]asplit=2[voice][key];[1:a]anull[bg];"
                    + $"[bg][key]sidechaincompress=threshold=0.02:ratio={Py.FormatFixed(ratio, 1)}:"
                    + $"attack={Py.FormatFixed(attackMs, 0)}:release={Py.FormatFixed(releaseMs, 0)}:makeup=1[bgd];"
                    + "[voice][bgd]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.95:level=false[aout]";
            log.Add($"BGM：混音（人声闪避 {Py.FormatFixed(duckDb, 0)} dB）…");
        }
        else
        {
            graph = "[0:a][1:a]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.95:level=false[aout]";
            log.Add("BGM：混音（固定电平，不做闪避）…");
        }
        log.Add("BGM：混音（视频流复制，只重编码音频）…");
        List<string> command =
        [
            ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", video, "-i", bgmWav,
            "-filter_complex", graph, "-map", "0:v:0", "-map", "[aout]",
            "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-movflags", "+faststart", output,
        ];
        return (command, log);
    }

    /// <summary>bgm.load_conf's values are strings; float(cfg.get(key, fallback)).</summary>
    public static double ConfNumber(IReadOnlyDictionary<string, string> conf, string key, double fallback) =>
        conf.TryGetValue(key, out string? text) && Py.TryParseFloat(text, out double value) ? value
        : conf.ContainsKey(key) ? throw new FormatException($"could not convert string to float: '{conf[key]}'")
        : fallback;

    /// <summary>str(cfg.get(key, fallback)) in ("1", "true", "True").</summary>
    public static bool ConfOn(IReadOnlyDictionary<string, string> conf, string key, string fallback) =>
        (conf.TryGetValue(key, out string? text) ? text : fallback) is "1" or "true" or "True";
}
