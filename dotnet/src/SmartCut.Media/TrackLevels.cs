using SmartCut.Core;

namespace SmartCut.Media;

/// <summary>How loud one audio track is at its loudest sampled spot.</summary>
/// <param name="Db">The level rounded to 0.1 dB, as shown to the user.</param>
/// <param name="Silent">Below -55 dB (judged before rounding).</param>
/// <param name="RawDb">The level before rounding.</param>
public sealed record TrackLevel(int Ordinal, string Label, double Db, bool Silent, double RawDb)
{
    public Dictionary<string, object?> ToPython() => new()
    {
        ["ordinal"] = (long)Ordinal,
        ["label"] = Label,
        ["db"] = Db,
        ["silent"] = Silent,
    };
}

/// <summary>
/// autocut.probe_track_levels: measures every audio track to tell empty tracks from useful
/// ones. Openings are often quiet, so a file over a minute is sampled at 15%, 45% and 75%
/// and each track is judged by its loudest spot.
/// </summary>
public static class TrackLevels
{
    public const double SilentBelowDb = -55.0;

    public static List<TrackLevel> Probe(string source, double seconds = 12.0, string? ffmpeg = null, MediaInfo? info = null,
        CancellationToken cancel = default)
    {
        string exe = ffmpeg ?? Ffmpeg.Find();
        info ??= MediaProbe.Probe(source, exe);
        double[] spots = Spots(info.Duration);
        double step = Py.Min(seconds, 8.0);
        var levels = new List<TrackLevel>();
        foreach (AudioStreamInfo stream in info.AudioStreams)
        {
            double db = -180.0;
            foreach (double offset in spots)
            {
                using var pcm = new PcmSink();
                Ffmpeg.RunInto(exe, SpotArguments(source, stream.Ordinal, offset, step), pcm, out _, cancel: cancel); // like Python, use whatever was decoded
                float[] samples = pcm.ToArray();
                if (samples.Length > 0)
                {
                    db = Py.Max(db, 20 * Math.Log10(Py.Max(Rms(samples), 1e-9)));
                }
            }
            levels.Add(new TrackLevel(stream.Ordinal, stream.Label, Py.Round(db, 1), db < SilentBelowDb, db));
        }
        return levels;
    }

    /// <summary>Where to listen: 15%, 45% and 75% into a file longer than a minute, else its start.</summary>
    public static double[] Spots(double duration) => duration > 60
        ? [Py.Max(0.0, duration * 0.15), Py.Max(0.0, duration * 0.45), Py.Max(0.0, duration * 0.75)]
        : [0.0];

    /// <summary>
    /// The ffmpeg arguments for one sample: <paramref name="step"/> seconds of one track from
    /// <paramref name="offset"/>, as 16 kHz mono s16le on stdout (Python writes a WAV file).
    /// </summary>
    public static List<string> SpotArguments(string source, int ordinal, double offset, double step)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        if (offset > 0)
        {
            args.Add("-ss");
            args.Add(Py.FormatFixed(offset, 2));
        }
        args.AddRange([
            "-t", Py.Repr(step), "-i", source, "-map", AudioDecoder.Map(ordinal),
            "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1",
        ]);
        return args;
    }

    /// <summary>Root mean square, summed in double precision (Python sums float32).</summary>
    public static double Rms(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (float sample in samples)
        {
            sum += (double)sample * sample;
        }
        return Math.Sqrt(sum / samples.Length);
    }
}
