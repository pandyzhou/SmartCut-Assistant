using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>
/// game_audio: before mixing, turn the sound effects down on the game track only (−18 dB with
/// 35 ms ramps wherever that track rises above −45 dB), leaving the voice track untouched; the
/// result is an intermediate copy of the source with every other stream copied. Off unless
/// conf/director_memory.json sets game_audio_enabled.
/// </summary>
public static class GameAudio
{
    private const double EffectDb = -45.0, Ramp = 0.035, CutDb = -18.0;

    /// <summary>find_game_effects: the loud stretches of the track (20 ms frames), short ones dropped, near ones merged.</summary>
    public static List<(double Start, double End)> FindEffects(float[] audio, int sr = 16000, double win = 0.02)
    {
        float[] db = TrackAudit.Envelope(audio, sr, win);
        var spans = new List<(double, double)>();
        int? start = null;
        for (int k = 0; k < db.Length; k++)
        {
            bool loud = db[k] > (float)EffectDb;
            if (loud && start is null)
            {
                start = k;
            }
            else if (!loud && start is int s)
            {
                spans.Add((s * win, k * win));
                start = null;
            }
        }
        if (start is int open)
        {
            spans.Add((open * win, db.Length * win));
        }
        var merged = new List<(double Start, double End)>();
        foreach (var span in spans.Where(s => s.Item2 - s.Item1 >= 0.02))
        {
            if (merged.Count > 0 && span.Item1 - merged[^1].End <= 0.10)
            {
                merged[^1] = (merged[^1].Start, span.Item2);
            }
            else
            {
                merged.Add(span);
            }
        }
        return merged.Select(s => (Py.Round(s.Start, 3), Py.Round(s.End, 3))).ToList();
    }

    private static string F(double value, int digits) => Py.FormatFixed(value, digits);

    /// <summary>suppress_track: write <paramref name="destination"/> with the effects on <paramref name="track"/> turned down.</summary>
    public static List<(double Start, double End)> Suppress(string source, string destination, string ffmpeg, int track, CancellationToken cancel = default)
    {
        float[] audio = AudioDecoder.Decode(source, [track], ffmpeg: ffmpeg, cancel: cancel);
        if (audio.Length < 16000)
        {
            return [];
        }
        List<(double Start, double End)> spans = FindEffects(audio);
        if (spans.Count == 0)
        {
            Ffmpeg.Run(ffmpeg, ["-hide_banner", "-loglevel", "error", "-y", "-i", source, "-map", "0", "-c", "copy", "-movflags", "+faststart", destination],
                null, cancel);
            return [];
        }
        double gain = Math.Min(1.0, Math.Max(0.05, Math.Pow(10, CutDb / 20.0)));
        string graph = string.Join(",", spans.Select(s =>
            $"volume='if(lt(t,{F(s.Start - Ramp, 3)}),1,if(lt(t,{F(s.Start, 3)}),(1-{F(gain, 4)})*(t-{F(s.Start - Ramp, 3)})/{F(Ramp, 3)}+{F(gain, 4)},"
            + $"if(lt(t,{F(s.End, 3)}),{F(gain, 4)},if(lt(t,{F(s.End + Ramp, 3)}),{F(gain, 4)}+(1-{F(gain, 4)})*(t-{F(s.End, 3)})/{F(Ramp, 3)},1))))':eval=frame"));
        int streams = Math.Max(1, MediaProbe.Probe(source, ffmpeg).AudioStreams.Count);
        var lines = new List<string>();
        var maps = new List<string>();
        for (int i = 0; i < streams; i++)
        {
            if (i == track)
            {
                lines.Add($"[0:a:{i}]{graph}[ga{i}]");
                maps.AddRange(["-map", $"[ga{i}]"]);
            }
            else
            {
                maps.AddRange(["-map", $"0:a:{i}"]);
            }
        }
        string script = Path.Combine(Path.GetTempPath(), $"game_track_suppress_{Environment.ProcessId}.txt");
        File.WriteAllText(script, lines.Count > 0 ? string.Join(";", lines) : "anull", new UTF8Encoding(false));
        try
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-i", source, "-/filter_complex", script };
            args.AddRange(maps);
            args.AddRange(["-map", "0:v", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", destination]);
            FfmpegRun run = Ffmpeg.Run(ffmpeg, args, null, cancel);
            if (run.ExitCode != 0)
            {
                string text = Encoding.UTF8.GetString(run.Stderr);
                throw new InvalidOperationException("游戏轨抑制失败：" + (text.Length > 300 ? text[^300..] : text));
            }
        }
        finally
        {
            try
            {
                File.Delete(script);
            }
            catch (IOException)
            {
            }
        }
        return spans;
    }

    /// <summary>The cached processed copy for a source: 索引/…/game_audio/&lt;sha1(source)[:16]&gt;.mp4.</summary>
    public static string CachePath(string indexDir, string source) =>
        Path.Combine(indexDir, "game_audio", Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(source)))[..16] + ".mp4");
}
