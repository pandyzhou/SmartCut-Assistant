using System.Globalization;
using SmartCut.Core;

namespace SmartCut.Media;

/// <summary>
/// 16 kHz mono PCM out of any media file, decoded the way index.py asks ffmpeg for it.
/// Samples are int16 / 32768 as float, like read_wav_mono. Where Python goes through a
/// temporary WAV file, this reads the same samples straight from ffmpeg's stdout.
/// </summary>
public static class AudioDecoder
{
    public const int SampleRate = 16000;

    private const string Loudnorm = "loudnorm=I=-16:TP=-1.5:LRA=11";
    private static readonly TimeSpan DecodeTimeout = TimeSpan.FromSeconds(1800);
    private static readonly TimeSpan WindowTimeout = TimeSpan.FromSeconds(180);

    /// <summary>
    /// index.extract_audio_wav's ffmpeg arguments: the zero-based audio ordinals (track 0 when
    /// none), several tracks mixed with amix, optional loudness normalisation (for recognition
    /// only — it lifts the noise floor and would hide silences) and an optional length limit.
    /// The output goes to <paramref name="output"/> as raw s16le unless it names a .wav file.
    /// </summary>
    public static List<string> DecodeArguments(string path, IReadOnlyList<int>? tracks = null, double? maxSeconds = null,
        int sampleRate = SampleRate, bool normalize = false, string output = "pipe:1")
    {
        IReadOnlyList<int> chosen = tracks is { Count: > 0 } ? tracks : [0];
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", path };
        if (maxSeconds is double limit && limit != 0)
        {
            args.Add("-t");
            args.Add(Py.FormatG(limit));
        }
        if (chosen.Count == 1)
        {
            args.Add("-map");
            args.Add(Map(chosen[0]));
            if (normalize)
            {
                args.Add("-af");
                args.Add(Loudnorm);
            }
        }
        else
        {
            // Several tracks need filter_complex: -af only works on a single stream.
            string chain = Mix(chosen);
            if (normalize)
            {
                chain += "," + Loudnorm;
            }
            args.Add("-filter_complex");
            args.Add(chain + "[a]");
            args.Add("-map");
            args.Add("[a]");
        }
        args.AddRange(["-vn", "-ac", "1", "-ar", sampleRate.ToString(CultureInfo.InvariantCulture), "-c:a", "pcm_s16le"]);
        if (!output.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["-f", "s16le"]);
        }
        args.Add(output);
        return args;
    }

    /// <summary>
    /// index.load_audio_mono16k (and extract_audio_wav's length limit and normalisation):
    /// the whole track or mix as 16 kHz mono samples; empty when ffmpeg fails.
    /// </summary>
    public static float[] Decode(string path, IReadOnlyList<int>? tracks = null, double? maxSeconds = null, bool normalize = false,
        string? ffmpeg = null, CancellationToken cancel = default)
    {
        using var pcm = new PcmSink();
        int exitCode = Ffmpeg.RunInto(ffmpeg ?? Ffmpeg.Find(), DecodeArguments(path, tracks, maxSeconds, SampleRate, normalize),
            pcm, out _, DecodeTimeout, cancel);
        return exitCode == 0 ? pcm.ToArray() : [];
    }

    /// <summary>index.load_audio_window_mono16k's ffmpeg arguments.</summary>
    public static List<string> WindowArguments(string path, IReadOnlyList<int>? tracks, double start, double end)
    {
        IReadOnlyList<int> chosen = tracks is { Count: > 0 } ? tracks : [0];
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-ss", Py.FormatFixed(start, 6), "-t", Py.FormatFixed(end - start, 6), "-i", path,
        };
        if (chosen.Count == 1)
        {
            args.Add("-map");
            args.Add(Map(chosen[0]));
        }
        else
        {
            args.Add("-filter_complex");
            args.Add(Mix(chosen) + "[a]");
            args.Add("-map");
            args.Add("[a]");
        }
        args.AddRange(["-vn", "-ac", "1", "-ar", "16000", "-f", "s16le", "pipe:1"]);
        return args;
    }

    /// <summary>
    /// index.load_audio_window_mono16k: one bounded source-time window, starting at
    /// <paramref name="start"/>. Shorter than 50 ms gives nothing; a failed decode throws.
    /// </summary>
    public static float[] DecodeWindow(string path, IReadOnlyList<int>? tracks, double start, double end, string? ffmpeg = null,
        CancellationToken cancel = default)
    {
        List<string>? args = WindowCommand(path, tracks, start, end);
        if (args is null)
        {
            return [];
        }
        using var pcm = new PcmSink();
        int exitCode = Ffmpeg.RunInto(ffmpeg ?? Ffmpeg.Find(), args, pcm, out byte[] stderr, WindowTimeout, cancel);
        if (exitCode != 0 || pcm.ByteCount == 0)
        {
            string message = PyText.Slice(System.Text.Encoding.UTF8.GetString(stderr), -800);
            throw new MediaException("局部音轨读取失败：" + message);
        }
        return pcm.ToArray();
    }

    /// <summary>The window clamped as Python clamps it (start ≥ 0, end ≥ start); null when under 50 ms.</summary>
    internal static List<string>? WindowCommand(string path, IReadOnlyList<int>? tracks, double start, double end)
    {
        start = Py.Max(0.0, start);
        end = Py.Max(start, end);
        return end - start < 0.05 ? null : WindowArguments(path, tracks, start, end);
    }

    /// <summary>Raw little-endian int16 samples as int16 / 32768.</summary>
    public static float[] FromS16le(ReadOnlySpan<byte> pcm)
    {
        var samples = new float[pcm.Length / 2];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)(pcm[2 * i] | (pcm[(2 * i) + 1] << 8)) / 32768f;
        }
        return samples;
    }

    internal static string Map(int track) => "0:a:" + track.ToString(CultureInfo.InvariantCulture);

    private static string Mix(IReadOnlyList<int> tracks) =>
        string.Concat(tracks.Select(t => "[" + Map(t) + "]"))
        + "amix=inputs=" + tracks.Count.ToString(CultureInfo.InvariantCulture) + ":duration=longest:normalize=0";
}

/// <summary>A write-only stream that turns s16le bytes into float samples as they arrive.</summary>
internal sealed class PcmSink : Stream
{
    private float[] _samples = new float[16000 * 8];
    private int _count;
    private int _pending = -1;

    public long ByteCount { get; private set; }

    public float[] ToArray() => _samples[.._count];

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ByteCount += buffer.Length;
        int i = 0;
        if (_pending >= 0 && buffer.Length > 0)
        {
            Add((short)(_pending | (buffer[0] << 8)));
            _pending = -1;
            i = 1;
        }
        for (; i + 1 < buffer.Length; i += 2)
        {
            Add((short)(buffer[i] | (buffer[i + 1] << 8)));
        }
        if (i < buffer.Length)
        {
            _pending = buffer[i];
        }
    }

    private void Add(short sample)
    {
        if (_count == _samples.Length)
        {
            Array.Resize(ref _samples, _samples.Length * 2);
        }
        _samples[_count++] = sample / 32768f;
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => ByteCount;

    public override long Position
    {
        get => ByteCount;
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
