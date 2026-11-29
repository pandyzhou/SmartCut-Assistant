using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SmartCut.Core;

namespace SmartCut.Media;

/// <summary>One audio stream ffmpeg listed; <see cref="Ordinal"/> is what -map 0:a:N takes.</summary>
public sealed record AudioStreamInfo(long Index, int Ordinal, string Codec, long Channels, long SampleRate, string Label)
{
    public Dictionary<string, object?> ToPython() => new()
    {
        ["index"] = Index,
        ["ordinal"] = (long)Ordinal,
        ["codec"] = Codec,
        ["channels"] = Channels,
        ["sample_rate"] = SampleRate,
        ["label"] = Label,
    };
}

/// <summary>One video stream ffmpeg listed.</summary>
public sealed record VideoStreamInfo(long Index, string Codec)
{
    public Dictionary<string, object?> ToPython() => new() { ["index"] = Index, ["codec"] = Codec };
}

/// <summary>What index.probe_streams reports about a media file.</summary>
public sealed record MediaInfo(
    double Duration,
    long Width,
    long Height,
    double Fps,
    string VideoCodec,
    IReadOnlyList<AudioStreamInfo> AudioStreams,
    IReadOnlyList<VideoStreamInfo> VideoStreams)
{
    public bool HasVideo => VideoStreams.Count > 0;

    public bool HasAudio => AudioStreams.Count > 0;

    /// <summary>The dict probe_streams returns, keys in its order.</summary>
    public Dictionary<string, object?> ToPython() => new()
    {
        ["duration"] = Duration,
        ["has_video"] = HasVideo,
        ["has_audio"] = HasAudio,
        ["width"] = Width,
        ["height"] = Height,
        ["fps"] = Fps,
        ["video_codec"] = VideoCodec,
        ["audio_streams"] = AudioStreams.Select(s => (object?)s.ToPython()).ToList(),
        ["video_streams"] = VideoStreams.Select(s => (object?)s.ToPython()).ToList(),
    };
}

/// <summary>
/// index.probe_streams: lists every audio and video stream by reading what
/// <c>ffmpeg -hide_banner -i file</c> prints. OBS recordings often carry game sound on
/// track 1 and the microphone on track 2, so all tracks are listed for the user to pick.
/// </summary>
public static partial class MediaProbe
{
    // Python's \s also matches the separators U+001C..U+001F; .NET's does not.
    private const string S = @"[\s\x1C-\x1F]";

    [GeneratedRegex(@"Duration:" + S + @"*(\d+):(\d+):(\d+(?:\.\d+)?)")]
    private static partial Regex DurationText();

    [GeneratedRegex(@"Video:.*?," + S + @"*(\d+)x(\d+)")]
    private static partial Regex SizeText();

    [GeneratedRegex(@"([\d.]+)" + S + @"+fps")]
    private static partial Regex FpsText();

    [GeneratedRegex(@"Stream #\d+:(\d+)(?:\[[^\]]*\])?(?:\([^)]*\))?:" + S + @"*(Video|Audio|Subtitle|Data):" + S + @"*([^,\s\x1C-\x1F]+)")]
    private static partial Regex StreamText();

    [GeneratedRegex(@"(\d+) channels|," + S + @"*(mono|stereo|quad|5\.1|7\.1)")]
    private static partial Regex ChannelsText();

    [GeneratedRegex(@"(\d+)" + S + @"*Hz")]
    private static partial Regex SampleRateText();

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    private static readonly Lazy<Encoding> Gbk = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    });

    /// <summary>Runs ffmpeg on the file and reads its stream list.</summary>
    public static MediaInfo Probe(string path, string? ffmpeg = null)
    {
        FfmpegRun run = Ffmpeg.Run(ffmpeg ?? Ffmpeg.Find(), ["-hide_banner", "-i", path]);
        return Parse(run.Stderr);
    }

    public static MediaInfo Parse(byte[] stderr) => Parse(DecodeText(stderr));

    /// <summary>Reads the stream list out of ffmpeg's banner text.</summary>
    public static MediaInfo Parse(string text)
    {
        double duration = 0.0;
        Match m = DurationText().Match(text);
        if (m.Success)
        {
            duration = (double)((Int(m.Groups[1].Value) * 3600) + (Int(m.Groups[2].Value) * 60)) + Float(m.Groups[3].Value);
        }

        var audio = new List<AudioStreamInfo>();
        var video = new List<VideoStreamInfo>();
        string videoCodec = "";
        foreach (string line in Py.SplitLines(text))
        {
            string s = Py.Strip(line);
            Match stream = StreamText().Match(s);
            if (!stream.Success)
            {
                continue;
            }
            long index = Int(stream.Groups[1].Value);
            string kind = stream.Groups[2].Value;
            string codec = Py.Strip(stream.Groups[3].Value);
            if (kind == "Audio")
            {
                Match ch = ChannelsText().Match(s);
                Match sr = SampleRateText().Match(s);
                long channels = 0;
                if (ch.Success)
                {
                    channels = ch.Groups[1].Success
                        ? Int(ch.Groups[1].Value)
                        : ch.Groups[2].Value switch
                        {
                            "mono" => 1,
                            "stereo" => 2,
                            "quad" => 4,
                            "5.1" => 6,
                            "7.1" => 8,
                            _ => 0,
                        };
                }
                long sampleRate = sr.Success ? Int(sr.Groups[1].Value) : 0;
                int ordinal = audio.Count;
                audio.Add(new AudioStreamInfo(index, ordinal, codec, channels, sampleRate, TrackLabel(ordinal, codec, channels, sampleRate)));
            }
            else if (kind == "Video")
            {
                if (videoCodec.Length == 0)
                {
                    videoCodec = codec;
                }
                video.Add(new VideoStreamInfo(index, codec));
            }
        }

        long width = 0;
        long height = 0;
        m = SizeText().Match(text);
        if (m.Success)
        {
            width = Int(m.Groups[1].Value);
            height = Int(m.Groups[2].Value);
        }
        double fps = 0.0;
        m = FpsText().Match(text);
        if (m.Success && Py.TryParseFloat(m.Groups[1].Value, out double parsed))
        {
            fps = parsed;
        }
        return new MediaInfo(duration, width, height, fps, videoCodec, audio, video);
    }

    /// <summary>index._track_label: "音轨 2 · aac 立体声 48kHz".</summary>
    public static string TrackLabel(int ordinal, string codec, long channels, long sampleRate)
    {
        string ch = channels switch
        {
            1 => "单声道",
            2 => "立体声",
            6 => "5.1",
            8 => "7.1",
            0 => "未知声道",
            _ => string.Create(CultureInfo.InvariantCulture, $"{channels}声道"),
        };
        // The regex only reads non-negative rates, so integer division is Python's //.
        string rate = sampleRate != 0 ? string.Create(CultureInfo.InvariantCulture, $"{sampleRate / 1000}kHz") : "";
        return Py.Strip(string.Create(CultureInfo.InvariantCulture, $"音轨 {ordinal + 1} · {codec} {ch} {rate}"));
    }

    /// <summary>index._text: UTF-8, else GBK (old files with Chinese metadata), else UTF-8 with replacement characters.</summary>
    public static string DecodeText(byte[] data)
    {
        if (data.Length == 0)
        {
            return "";
        }
        try
        {
            return StrictUtf8.GetString(data);
        }
        catch (DecoderFallbackException)
        {
        }
        try
        {
            return Gbk.Value.GetString(data);
        }
        catch (DecoderFallbackException)
        {
        }
        return Encoding.UTF8.GetString(data);
    }

    // The regexes only hand over decimal digits; Python's int() reads them from any script.
    private static long Int(string digits) => Py.TryParseInt(digits, out long value) ? value : 0;

    private static double Float(string text) => Py.TryParseFloat(text, out double value) ? value : 0.0;
}
