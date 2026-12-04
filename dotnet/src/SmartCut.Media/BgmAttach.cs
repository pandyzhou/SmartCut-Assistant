using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmartCut.Core;
using SmartCut.Core.Analysis;

namespace SmartCut.Media;

/// <summary>What bgm.attach used: the track, where its stretch starts, how long it is, and the level.</summary>
public sealed record BgmResult(string Track, double Start, double Length, double LevelDb);

/// <summary>
/// bgm.attach: pick a track from the library folder, take its steadiest stretch, loop it with
/// crossfades to the video's length at the configured level, and mix it under the video's
/// sound with the picture copied. The video file is replaced in place.
/// </summary>
public static partial class BgmAttach
{
    /// <summary>bgm.EXTS.</summary>
    public static readonly string[] Extensions = [".mp3", ".wav", ".flac", ".m4a", ".ogg", ".aac", ".wma"];

    /// <summary>bgm.DEFAULT_CONF.</summary>
    public static Dictionary<string, string> DefaultConf() => new()
    {
        ["folder"] = "",
        ["enabled"] = "1",
        ["level_db"] = "-22",
        ["duck_db"] = "0",
        ["dip_db"] = "4.0",
        ["sections"] = "1",
        ["section_min_min"] = "1.0",
        ["section_max_min"] = "3.0",
        ["dip_sec"] = "1.2",
        ["loudness_norm"] = "1",
        ["attack_ms"] = "30",
        ["release_ms"] = "600",
        ["seg_len"] = "150",
        ["xfade"] = "2.0",
        ["fade_in"] = "1.5",
        ["fade_out"] = "4.0",
        ["seed"] = "",
    };

    /// <summary>bgm.load_conf: the defaults with conf\bgm.json laid over them, every value as str(v).</summary>
    public static Dictionary<string, string> LoadConf(string home)
    {
        Dictionary<string, string> conf = DefaultConf();
        string path = Path.Combine(home, "conf", "bgm.json");
        try
        {
            if (File.Exists(path))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
                if (PyObj.FromJson(doc.RootElement) is Dictionary<string, object?> user)
                {
                    foreach (var (key, value) in user)
                    {
                        conf[key] = PyObj.Str(value);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return conf;
    }

    /// <summary>list_tracks: every audio file under the folder, each folder's files in name order.</summary>
    public static List<string> ListTracks(string? folder)
    {
        var tracks = new List<string>();
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            return tracks;
        }
        void Walk(string directory)
        {
            List<string> files;
            List<string> subfolders;
            try
            {
                files = Directory.GetFiles(directory).Select(f => Path.GetFileName(f)).ToList();
                subfolders = Directory.GetDirectories(directory).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }
            files.Sort(StringComparer.Ordinal);
            tracks.AddRange(files.Where(f => Extensions.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                .Select(f => Path.Combine(directory, f)));
            foreach (string sub in subfolders)
            {
                Walk(sub);
            }
        }
        Walk(folder);
        return tracks;
    }

    /// <summary>_decode: the file (or a stretch of it) as mono float samples (several channels are averaged).</summary>
    public static float[]? Decode(string ffmpeg, string path, double seconds = 0.0, double start = 0.0, int sr = 16000, int channels = 1,
        CancellationToken cancel = default)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        if (start != 0)
        {
            args.AddRange(["-ss", Py.FormatFixed(start, 3)]);
        }
        if (seconds != 0)
        {
            args.AddRange(["-t", Py.FormatFixed(seconds, 3)]);
        }
        args.AddRange(["-i", path, "-vn", "-ac", channels.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-ar", sr.ToString(System.Globalization.CultureInfo.InvariantCulture), "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1"]);
        FfmpegRun run = Ffmpeg.Run(ffmpeg, args, TimeSpan.FromMinutes(10), cancel);
        if (run.ExitCode != 0 || run.Stdout.Length < 2)
        {
            return null;
        }
        var samples = new float[run.Stdout.Length / 2];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(run.Stdout.AsSpan(2 * i)) / 32768f;
        }
        if (channels <= 1)
        {
            return samples;
        }
        // Python averages the channels (reshape(-1, ch).mean(axis=1)): the result is mono either way.
        var mono = new float[samples.Length / channels];
        var frame = new float[channels];
        for (int i = 0; i < mono.Length; i++)
        {
            Array.Copy(samples, i * channels, frame, 0, channels);
            mono[i] = NumpyMath.PairwiseSum(frame) / channels;
        }
        return mono;
    }

    /// <summary>A mono signal on both channels (np.stack([seg, seg], axis=1)).</summary>
    public static float[] DualMono(float[] mono)
    {
        var stereo = new float[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++)
        {
            stereo[2 * i] = mono[i];
            stereo[(2 * i) + 1] = mono[i];
        }
        return stereo;
    }

    [GeneratedRegex("\"input_i\"\\s*:\\s*\"([-\\d.]+)\"")]
    private static partial Regex InputLoudness();

    /// <summary>measure_lufs: FFmpeg loudnorm's integrated loudness of a WAV file; null when it cannot tell.</summary>
    public static double? MeasureLufs(string ffmpeg, string wav, CancellationToken cancel = default)
    {
        try
        {
            FfmpegRun run = Ffmpeg.Run(ffmpeg, ["-hide_banner", "-nostats", "-i", wav, "-af", "loudnorm=print_format=json", "-f", "null", "-"],
                TimeSpan.FromMinutes(10), cancel);
            Match match = InputLoudness().Match(Encoding.UTF8.GetString(run.Stderr));
            return match.Success && Py.TryParseFloat(match.Groups[1].Value, out double value) ? value : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// attach: returns what was used, or null when BGM is off, the library is empty or the track
    /// cannot be read. Failures of the mix itself throw (the caller keeps the video without BGM).
    /// </summary>
    public static BgmResult? Attach(string ffmpeg, string video, IReadOnlyDictionary<string, string> conf, Action<string> log,
        string? pick = null, IReadOnlyList<double>? dipTimes = null, CancellationToken cancel = default)
    {
        if (!BgmMath.ConfOn(conf, "enabled", "1"))
        {
            log("BGM：已关闭");
            return null;
        }
        string folder = conf.GetValueOrDefault("folder") ?? "";
        List<string> tracks = ListTracks(folder);
        if (tracks.Count == 0)
        {
            log(Py.Strip(folder).Length == 0 ? "BGM：还没设曲库目录（设置… → BGM 曲库），这次先不配" : $"BGM：曲库是空的（{folder}）");
            return null;
        }
        double duration;
        try
        {
            duration = MediaProbe.Probe(video, ffmpeg).Duration;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            duration = 0.0;
        }
        if (duration <= 1)
        {
            log("BGM：读不出成片时长");
            return null;
        }
        string track = pick ?? BgmMath.PickTrack(tracks, conf.GetValueOrDefault("seed"))!;
        float[]? whole = Decode(ffmpeg, track, cancel: cancel);
        BgmLevels? info = whole is null ? null : BgmMath.Analyze(whole);
        if (info is null)
        {
            log($"BGM：这首读不出来，跳过：{Path.GetFileName(track)}");
            return null;
        }
        var (start, length, steady) = BgmMath.BestWindow(info, BgmMath.ConfNumber(conf, "seg_len", 150));
        log($"BGM：{Path.GetFileName(track)}（{Py.FormatFixed(info.Duration / 60, 1)} 分钟）→ 取 {Py.FormatFixed(start, 0)}~{Py.FormatFixed(start + length, 0)} 秒这段，波动 {Py.FormatFixed(steady, 2)} dB");
        // The temporary folder sits beside the video: a move across drives would fail.
        string folderOut = Path.GetDirectoryName(Path.GetFullPath(video))!;
        string tmp = Path.Combine(folderOut, "bgm_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tmp);
        try
        {
            bool loudnorm = BgmMath.ConfOn(conf, "loudness_norm", "1");
            double level = BgmMath.ConfNumber(conf, "level_db", -22);
            log($"BGM：音量拉齐 {(loudnorm ? "开（按响度，不同曲子一样响）" : "关（只按 RMS）")}，目标 {Py.FormatFixed(level, 0)} dB");
            const int sr = 48000;
            float[]? decoded = Decode(ffmpeg, track, length, start, sr, 2, cancel);
            if (decoded is null || decoded.Length == 0)
            {
                return null;
            }
            float[] segment = DualMono(decoded);
            string measureWav = Path.Combine(tmp, "measure.wav");
            float[] prepared = BgmMath.PrepareSegment(segment, sr, level, loudnorm, BgmMath.ConfOn(conf, "seam_snap", "0"),
                seg =>
                {
                    File.WriteAllBytes(measureWav, BgmMath.Wav(seg.Select(BgmMath.ToInt16).ToArray(), sr));
                    try
                    {
                        return MeasureLufs(ffmpeg, measureWav, cancel);
                    }
                    finally
                    {
                        File.Delete(measureWav);
                    }
                },
                dipTimes, BgmMath.ConfNumber(conf, "dip_db", 4.0), BgmMath.ConfNumber(conf, "dip_sec", 1.2));
            short[] loop = BgmMath.Loop(prepared, sr, duration, BgmMath.ConfNumber(conf, "xfade", 2.0),
                BgmMath.ConfNumber(conf, "fade_in", 1.5), BgmMath.ConfNumber(conf, "fade_out", 4.0));
            loop = BgmMath.Calibrate(loop, level);
            string loopWav = Path.Combine(tmp, "loop.wav");
            File.WriteAllBytes(loopWav, BgmMath.Wav(loop, sr));
            string mixed = Path.Combine(tmp, "mixed.mp4");
            var (command, lines) = BgmMath.MixCommand(ffmpeg, video, mixed, loopWav, BgmMath.ConfNumber(conf, "duck_db", 0),
                BgmMath.ConfNumber(conf, "attack_ms", 30), BgmMath.ConfNumber(conf, "release_ms", 600));
            foreach (string line in lines)
            {
                log(line);
            }
            FfmpegRun run = Ffmpeg.Run(command[0], command.Skip(1), null, cancel);
            if (run.ExitCode != 0)
            {
                string text = Encoding.UTF8.GetString(run.Stderr);
                throw new MediaException("BGM 混音失败：" + (text.Length > 600 ? text[^600..] : text));
            }
            File.Move(mixed, video, overwrite: true);
            log($"BGM：完成（{Path.GetFileName(video)}）");
            return new BgmResult(track, start, length, level);
        }
        finally
        {
            try
            {
                Directory.Delete(tmp, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
