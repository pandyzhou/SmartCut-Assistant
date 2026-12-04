using System.Globalization;
using System.Text;

namespace SmartCut.Core.Render;

/// <summary>
/// The compatibility renderer that crossfades need (autocut._piece_cmd and _concat_piece_cmd):
/// every piece is encoded on its own from a seek into the source, and the pieces are joined by
/// stream copy. A bridge reads both sides and crossfades picture and sound, an audio bridge cuts
/// the picture and crossfades the sound, a chapter card is generated black and silence.
/// Free-running tracks (per_track_timeline) are not supported, as in the C# renderer generally.
/// </summary>
public static class SegmentCommand
{
    private const string AudioFormat = "aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo";

    private static string F3(double value) => Py.FormatFixed(value, 3);

    private static string F1(double value) => Py.FormatFixed(value, 1);

    /// <summary>
    /// The FFmpeg arguments (FFmpeg first) for one piece and the length it adds to the output.
    /// <paramref name="hwaccel"/> goes right after the global options (index.hwaccel_args);
    /// <paramref name="assName"/> burns a subtitle file relative to the working folder.
    /// </summary>
    public static (List<string> Command, double Duration) Piece(
        string ffmpeg,
        string source,
        RenderPiece piece,
        string output,
        IReadOnlyDictionary<string, object?> render,
        int fps,
        string? scale,
        IReadOnlyList<int>? tracks,
        Func<bool> nvencWorks,
        IReadOnlyList<string>? hwaccel = null,
        string? assName = null,
        IReadOnlyDictionary<string, object?>? trackKinds = null)
    {
        string fpsText = fps.ToString(CultureInfo.InvariantCulture);
        string videoTail = $",fps={fpsText},settb=AVTB,format=yuv420p,setsar=1";
        if (!string.IsNullOrEmpty(scale))
        {
            videoTail += ",scale=" + scale;
        }
        if (!string.IsNullOrEmpty(assName))
        {
            videoTail += ",ass=" + assName;
        }
        const string audioTail = ",asetpts=PTS-STARTPTS," + AudioFormat;
        List<string> encoder = RenderCommand.VideoEncoderArgs(render, render["crf"], nvencWorks);
        encoder.AddRange(["-c:a", "aac", "-b:a", PyObj.Str(render["audio_bitrate"]), "-ar", "48000", "-ac", "2"]);
        List<int> lanes = tracks is { Count: > 0 } ? tracks.ToList() : [0];
        bool mix = PyObj.Truthy(RenderCommand.Get(render, "mix_tracks", true)) && lanes.Count > 1;
        var command = new List<string> { ffmpeg, "-hide_banner", "-loglevel", "error", "-y" };
        command.AddRange(hwaccel ?? []);

        switch (piece)
        {
            case ChapterPiece chapter:
            {
                double duration = Py.Max(0.1, chapter.Duration);
                var (width, height) = ChapterSize(scale);
                command.AddRange(["-f", "lavfi", "-i", $"color=c=black:s={width}x{height}:r={fpsText}:d={F3(duration)}",
                    "-f", "lavfi", "-t", F3(duration), "-i", "anullsrc=r=48000:cl=stereo", "-map", "0:v:0"]);
                if (mix)
                {
                    command.AddRange(["-map", "1:a:0"]);
                }
                else
                {
                    // Concat needs matching stream layouts: one silent stream per kept track.
                    string graph = lanes.Count == 1
                        ? "[1:a:0]anull[silent0]"
                        : $"[1:a:0]asplit={lanes.Count}{string.Concat(Enumerable.Range(0, lanes.Count).Select(i => $"[silent{i}]"))}";
                    command.AddRange(["-filter_complex", graph]);
                    for (int i = 0; i < lanes.Count; i++)
                    {
                        command.AddRange(["-map", $"[silent{i}]"]);
                    }
                }
                command.AddRange(encoder);
                command.Add(output);
                return (command, duration);
            }
            case TrimPiece trim:
                return Trim(command, source, trim, output, render, videoTail, audioTail, encoder, lanes, mix, trackKinds);
            case AudioBridgePiece audioBridge:
            {
                var (left, right) = (audioBridge.Left, audioBridge.Right);
                double d1 = left.End - left.Start, d2 = right.End - right.Start;
                double d = Py.Min(d1, d2);
                double fade = Py.Min(audioBridge.AudioDuration is double a && a != 0 ? a : d, d);
                var graph = new StringBuilder("[1:v]setpts=PTS-STARTPTS[v]");
                var maps = new List<string> { "-map", "[v]" };
                for (int k = 0; k < lanes.Count; k++)
                {
                    int t = lanes[k];
                    graph.Append($";[0:a:{t}]asetpts=PTS-STARTPTS[x{k}];[1:a:{t}]asetpts=PTS-STARTPTS[y{k}];"
                                 + $"[x{k}][y{k}]acrossfade=d={F3(fade)}:c1=qsin:c2=qsin,apad,atrim=0:{F3(d)},{AudioFormat}[{(mix ? "m" : "a")}{k}]");
                }
                AppendOutputs(graph, maps, lanes.Count, mix, "alimiter=limit=0.9");
                command.AddRange(["-ss", F3(left.Start), "-t", F3(d1), "-i", source, "-ss", F3(right.Start), "-t", F3(d2), "-i", source,
                    "-filter_complex", graph.ToString()]);
                command.AddRange(maps);
                command.AddRange(encoder);
                command.Add(output);
                return (command, d);
            }
            case BridgePiece bridge:
            {
                var (left, right) = (bridge.Left, bridge.Right);
                double d1 = left.End - left.Start, d2 = right.End - right.Start;
                double d = Py.Min(d1, d2);
                double fade = bridge.AudioDuration is double a && a != 0 ? Py.Min(a, d) : d;
                var graph = new StringBuilder(
                    $"[0:v]setpts=PTS-STARTPTS{videoTail}[v0];[1:v]setpts=PTS-STARTPTS{videoTail}[v1];"
                    + $"[v0][v1]xfade=transition=fade:duration={F3(d)}:offset=0[vo]");
                var maps = new List<string> { "-map", "[vo]" };
                for (int k = 0; k < lanes.Count; k++)
                {
                    int t = lanes[k];
                    graph.Append($";[0:a:{t}]asetpts=PTS-STARTPTS{audioTail}[x{k}];[1:a:{t}]asetpts=PTS-STARTPTS{audioTail}[y{k}];"
                                 + $"[x{k}][y{k}]acrossfade=d={F3(fade)}:c1=qsin:c2=qsin,apad,atrim=0:{F3(d)}[{(mix ? "m" : "a")}{k}]");
                }
                AppendOutputs(graph, maps, lanes.Count, mix, "alimiter=limit=0.9");
                command.AddRange(["-ss", F3(left.Start), "-t", F3(d1), "-i", source, "-ss", F3(right.Start), "-t", F3(d2), "-i", source,
                    "-filter_complex", graph.ToString()]);
                command.AddRange(maps);
                command.AddRange(encoder);
                command.Add(output);
                return (command, d1 + d2 - d);
            }
            default:
                throw new ArgumentException($"unknown render piece: {piece}", nameof(piece));
        }
    }

    private static (List<string> Command, double Duration) Trim(
        List<string> command, string source, TrimPiece piece, string output, IReadOnlyDictionary<string, object?> render,
        string videoTail, string audioTail, List<string> encoder, List<int> lanes, bool mix,
        IReadOnlyDictionary<string, object?>? trackKinds)
    {
        double a = piece.Start, b = piece.End;
        double duration = Py.Max(0.05, b - a);
        // Anti-click ramps: 15 ms in, 50 ms out so a trailing final lets go instead of clicking.
        double fadeIn = Py.Min(0.015, duration * 0.25);
        double fadeOut = Py.Min(0.050, duration * 0.25);
        var fade = new StringBuilder($",afade=t=in:st=0:d={F3(fadeIn)},afade=t=out:st={F3(Py.Max(0.0, duration - fadeOut))}:d={F3(fadeOut)}");
        double tailDb = piece.EqTail != 0.0 ? piece.EqTail : RenderCommand.FloatOr(render, "seam_tone_tail_db", -10.0, -10.0);
        if (duration > 0.40 && Math.Abs(tailDb) > 0.1)
        {
            fade.Append($",highshelf=f=3000:g={F1(tailDb)}:enable='between(t,{F3(Py.Max(0.0, duration - 0.25))},{F3(duration)})'");
        }
        if (duration > 0.40 && Math.Abs(piece.EqHead) > 0.1)
        {
            fade.Append($",highshelf=f=3000:g={F1(piece.EqHead)}:enable='between(t,0,{F3(Py.Min(0.25, duration * 0.5))})'");
        }
        string videoExtra = "", audioExtra = "";
        if (piece.Tag.Contains("out", StringComparison.Ordinal) && duration > piece.VideoFade + 0.05)
        {
            videoExtra += $",fade=t=out:st={F3(duration - piece.VideoFade)}:d={F3(piece.VideoFade)}";
            audioExtra += $",afade=t=out:st={F3(duration - piece.AudioFade)}:d={F3(piece.AudioFade)}";
        }
        if (piece.Tag.Contains("in", StringComparison.Ordinal) && duration > piece.VideoFade + 0.05)
        {
            videoExtra += $",fade=t=in:st=0:d={F3(piece.VideoFade)}";
            audioExtra += $",afade=t=in:st=0:d={F3(piece.AudioFade)}";
        }
        var graph = new StringBuilder($"[0:v]setpts=PTS-STARTPTS{videoTail}{videoExtra}[v]");
        var maps = new List<string> { "-map", "[v]" };
        // A chapter fade replaces the anti-click pair: two afades over the same span fade too fast.
        string audioFade = audioExtra.Length > 0 ? audioExtra : fade.ToString();
        if (mix)
        {
            for (int k = 0; k < lanes.Count; k++)
            {
                int t = lanes[k];
                string extra = "";
                if (RenderCommand.TrackKind(trackKinds, t) is "other" or "dense")
                {
                    double gain = RenderCommand.FloatOr(render, "game_track_gain_db", -3.0, 0.0);
                    if (Math.Abs(gain) > 0.1)
                    {
                        extra = ",highshelf=f=3000:g=" + F1(gain);
                    }
                }
                graph.Append($";[0:a:{t}]asetpts=PTS-STARTPTS{audioTail}{extra}[m{k}]");
            }
            string inputs = string.Concat(Enumerable.Range(0, lanes.Count).Select(k => $"[m{k}]"));
            graph.Append($";{inputs}amix=inputs={lanes.Count}:duration=longest:normalize=1,alimiter=limit=0.9:level=false{audioFade}[a]");
            maps.AddRange(["-map", "[a]"]);
        }
        else
        {
            for (int k = 0; k < lanes.Count; k++)
            {
                graph.Append($";[0:a:{lanes[k]}]asetpts=PTS-STARTPTS{audioTail}{audioFade}[a{k}]");
                maps.AddRange(["-map", $"[a{k}]"]);
            }
        }
        command.AddRange(["-ss", F3(a), "-t", F3(duration), "-i", source, "-filter_complex", graph.ToString()]);
        command.AddRange(maps);
        command.AddRange(encoder);
        command.Add(output);
        return (command, b - a);
    }

    /// <summary>The bridge outputs: one amix of the [m*] lanes, or every [a*] lane mapped on its own.</summary>
    private static void AppendOutputs(StringBuilder graph, List<string> maps, int count, bool mix, string limiter)
    {
        if (mix)
        {
            string inputs = string.Concat(Enumerable.Range(0, count).Select(k => $"[m{k}]"));
            graph.Append($";{inputs}amix=inputs={count}:duration=longest:normalize=1,{limiter}[a]");
            maps.AddRange(["-map", "[a]"]);
        }
        else
        {
            for (int k = 0; k < count; k++)
            {
                maps.AddRange(["-map", $"[a{k}]"]);
            }
        }
    }

    /// <summary>A chapter card's size: "W:H" from the scale when both are whole numbers in 16..4096, else 1920×1080.</summary>
    private static (long Width, long Height) ChapterSize(string? scale)
    {
        if (!string.IsNullOrEmpty(scale) && scale.Contains(':'))
        {
            string[] parts = scale.Split(':');
            if (Py.TryParseInt(parts[0], out long width) && Py.TryParseInt(parts[1], out long height)
                && width is >= 16 and <= 4096 && height is >= 16 and <= 4096)
            {
                return (width, height);
            }
        }
        return (1920, 1080);
    }

    /// <summary>_concat_piece_cmd: join the pieces by stream copy, keeping every audio lane.</summary>
    public static List<string> Concat(string ffmpeg, string listFile, string output) =>
    [
        ffmpeg, "-hide_banner", "-loglevel", "error", "-y",
        "-f", "concat", "-safe", "0", "-i", listFile,
        "-map", "0:v:0", "-map", "0:a?",
        "-c", "copy", "-movflags", "+faststart", output,
    ];

    /// <summary>The concat list render() writes: one "file '…'" line per piece, quotes escaped for the demuxer.</summary>
    public static string ConcatList(IEnumerable<string> paths) =>
        string.Concat(paths.Select(p => $"file '{p.Replace("'", "'\\''", StringComparison.Ordinal)}'\n"));
}
