using System.Globalization;
using System.Text;

namespace SmartCut.Core.Render;

/// <summary>One source piece on the output clock (_single_decode_rows).</summary>
public sealed record DecodeRow(int PieceIndex, TrimPiece Piece, double SourceStart, double SourceEnd, double OutputStart, double OutputEnd, double Duration);

/// <summary>
/// autocut's single-input timeline renderer, as pure functions: the FFmpeg command that decodes
/// the source once, keeps the pieces with select/aselect, closes the cuts with a piecewise PTS
/// expression and encodes the result (_single_select_timeline_cmd and its helpers). The
/// arguments are exactly Python's, so the same FFmpeg makes the same video.
/// </summary>
public static class RenderCommand
{
    /// <summary>_filter_number: "%.6f" without trailing zeros (and never "-0"), for filter expressions.</summary>
    public static string FilterNumber(double value)
    {
        string text = Py.FormatFixed(value, 6).TrimEnd('0').TrimEnd('.');
        return text.Length > 0 && text != "-0" ? text : "0";
    }

    /// <summary>_single_decode_eligibility: whether one sequential decode can make these pieces, and if not why.</summary>
    public static (bool Eligible, string Reason) SingleDecodeEligibility(IReadOnlyList<RenderPiece> pieces, IReadOnlyCollection<int>? freeTracks = null)
    {
        if (freeTracks is { Count: > 0 })
        {
            return (false, "自由音轨使用独立时间钟");
        }
        bool any = false;
        foreach (RenderPiece piece in pieces)
        {
            switch (piece)
            {
                case ChapterPiece:
                    continue;
                case TrimPiece trim:
                    if (trim.End <= trim.Start)
                    {
                        return (false, "存在空片段");
                    }
                    any = true;
                    break;
                case BridgePiece or AudioBridgePiece:
                    return (false, "叠化过渡的单输入音频时间轴未通过可听性验证");
                default:
                    return (false, $"{(string.IsNullOrEmpty(piece.Kind) ? "未知" : piece.Kind)} 不是受支持的时间线片段");
            }
        }
        return any ? (true, "") : (false, "没有源画面片段");
    }

    /// <summary>_single_decode_rows: each trim piece's output interval; chapter cards only move the clock.</summary>
    public static (List<DecodeRow> Rows, double Total) SingleDecodeRows(IReadOnlyList<RenderPiece> pieces)
    {
        var rows = new List<DecodeRow>();
        double outputTime = 0.0;
        for (int index = 0; index < pieces.Count; index++)
        {
            switch (pieces[index])
            {
                case ChapterPiece chapter:
                    outputTime += Py.Max(0.0, chapter.Duration);
                    break;
                case TrimPiece trim:
                {
                    double duration = Py.Max(0.0, trim.End - trim.Start);
                    rows.Add(new DecodeRow(index, trim, trim.Start, trim.End, outputTime, outputTime + duration, duration));
                    outputTime += duration;
                    break;
                }
                default:
                    throw new ArgumentException("single-decode timeline only accepts trim/chapter");
            }
        }
        return (rows, outputTime);
    }

    /// <summary>_select_expr: the kept source intervals for select/aselect (commas escaped for the filter graph).</summary>
    public static string SelectExpr(IEnumerable<DecodeRow> rows) =>
        string.Join("+", rows.Select(r => $"gte(t\\,{FilterNumber(r.SourceStart)})*lt(t\\,{FilterNumber(r.SourceEnd)})"));

    /// <summary>_remap_pts_expr: piecewise source PTS to output PTS, leaving the chapter-card gaps open.</summary>
    public static string RemapPtsExpr(IReadOnlyList<DecodeRow> rows)
    {
        string? tail = null;
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            DecodeRow row = rows[i];
            string mapped = $"PTS*TB-{FilterNumber(row.SourceStart)}+{FilterNumber(row.OutputStart)}";
            tail = tail is null ? mapped : $"if(lt(PTS*TB\\,{FilterNumber(row.SourceEnd)})\\,{mapped}\\,{tail})";
        }
        return $"({tail ?? "0"})/TB";
    }

    /// <summary>
    /// _single_piece_effects: each piece's fades (and, for sound, its anti-click ramps and seam
    /// shelving) on the continuous output clock, as conditional gains that never leak into the
    /// next piece.
    /// </summary>
    public static List<string> SinglePieceEffects(IReadOnlyList<DecodeRow> rows, IReadOnlyDictionary<string, object?> render, bool audio)
    {
        var filters = new List<string>();
        var gainWindows = new List<(double Start, double End, string Kind)>();
        foreach (DecodeRow row in rows)
        {
            TrimPiece piece = row.Piece;
            double duration = row.Duration;
            double outputStart = row.OutputStart;
            double outputEnd = row.OutputEnd;
            string tag = piece.Tag;
            if (!audio)
            {
                if (tag.Contains("out", StringComparison.Ordinal) && duration > piece.VideoFade + 0.05)
                {
                    gainWindows.Add((outputEnd - piece.VideoFade, outputEnd, "out"));
                }
                if (tag.Contains("in", StringComparison.Ordinal) && duration > piece.VideoFade + 0.05)
                {
                    gainWindows.Add((outputStart, outputStart + piece.VideoFade, "in"));
                }
                continue;
            }

            // The legacy renderer swaps the ordinary 15/50 ms anti-click pair for the chapter fade on tagged pieces.
            if (tag.Contains("out", StringComparison.Ordinal) && duration > piece.AudioFade + 0.05)
            {
                gainWindows.Add((outputEnd - piece.AudioFade, outputEnd, "out"));
            }
            else if (tag.Contains("in", StringComparison.Ordinal) && duration > piece.AudioFade + 0.05)
            {
                gainWindows.Add((outputStart, outputStart + piece.AudioFade, "in"));
            }
            else
            {
                double fadeIn = Py.Min(0.015, duration * 0.25);
                double fadeOut = Py.Min(0.050, duration * 0.25);
                gainWindows.Add((outputStart, outputStart + fadeIn, "in"));
                gainWindows.Add((Py.Max(outputStart, outputEnd - fadeOut), outputEnd, "out"));
            }
            if (duration > 0.40)
            {
                // float(r.get("seam_tone_tail_db", -10.0) or -10.0): a configured 0 still means -10 dB.
                double tailDb = Math.Abs(piece.EqTail) > 0.1 ? piece.EqTail : FloatOr(render, "seam_tone_tail_db", -10.0, -10.0);
                if (Math.Abs(tailDb) > 0.1)
                {
                    filters.Add($"highshelf=f=3000:g={FilterNumber(tailDb)}:enable='between(t,{FilterNumber(Py.Max(outputStart, outputEnd - 0.25))},{FilterNumber(outputEnd)})'");
                }
                if (Math.Abs(piece.EqHead) > 0.1)
                {
                    filters.Add($"highshelf=f=3000:g={FilterNumber(piece.EqHead)}:enable='between(t,{FilterNumber(outputStart)},{FilterNumber(Py.Min(outputEnd, outputStart + 0.25))})'");
                }
            }
        }
        if (gainWindows.Count > 0)
        {
            string variable = audio ? "t" : "T";
            string gain = "1";
            for (int i = gainWindows.Count - 1; i >= 0; i--)
            {
                var (start, end, kind) = gainWindows[i];
                double span = Py.Max(1e-6, end - start);
                string local = kind == "in"
                    ? $"clip(({variable}-{FilterNumber(start)})/{FilterNumber(span)},0,1)"
                    : $"clip(({FilterNumber(end)}-{variable})/{FilterNumber(span)},0,1)";
                gain = $"if(between({variable},{FilterNumber(start)},{FilterNumber(end)}),{local},{gain})";
            }
            if (audio)
            {
                // Unlike afade, a conditional volume returns to gain 1 outside its window.
                filters.Insert(0, $"volume='{gain}':eval=frame");
            }
            else
            {
                // geq sees the frame time as T and applies the same local gain without fade's permanent black.
                filters.InsertRange(0,
                [
                    "format=gbrp",
                    $"geq=r='r(X,Y)*{gain}':g='g(X,Y)*{gain}':b='b(X,Y)*{gain}'",
                    "format=yuv420p",
                ]);
            }
        }
        return filters;
    }

    /// <summary>
    /// _video_enc_args: NVENC when asked (encoder "nvenc", or "auto" with an output width up to
    /// 1280) and the probe says it works, otherwise libx264 at the configured CRF and preset.
    /// </summary>
    public static List<string> VideoEncoderArgs(IReadOnlyDictionary<string, object?> render, object? crf, Func<bool> nvencWorks)
    {
        string want = PyObj.Str(Get(render, "encoder", "auto")).ToLowerInvariant();
        if (want == "auto")
        {
            object? scale = Get(render, "scale", "");
            string head = (PyObj.Truthy(scale) ? PyObj.Str(scale) : "0:-2").Split(':')[0];
            long width = Py.TryParseInt(head, out long parsed) ? parsed : 0;
            want = width is > 0 and <= 1280 ? "nvenc" : "x264";
        }
        if (want == "nvenc" && nvencWorks())
        {
            long cq = render.ContainsKey("nvenc_cq")
                ? ToInt(render["nvenc_cq"])
                : Math.Max(10, Math.Min(35, ToInt(crf) + 6));
            return ["-c:v", "h264_nvenc", "-preset", PyObj.Str(Get(render, "nvenc_preset", "p1")),
                "-rc", "vbr", "-cq", cq.ToString(CultureInfo.InvariantCulture), "-b:v", "0", "-pix_fmt", "yuv420p"];
        }
        return ["-c:v", "libx264", "-crf", PyObj.Str(crf), "-preset", PyObj.Str(Get(render, "x264_preset", "veryfast")), "-pix_fmt", "yuv420p"];
    }

    /// <summary>out_resolution: the configured scale width with the source aspect (height even), or the source size.</summary>
    public static (int Width, int Height) OutResolution(IReadOnlyDictionary<string, object?>? render, int? sourceWidth, int? sourceHeight)
    {
        int w = sourceWidth is > 0 ? sourceWidth.Value : 1920;
        int h = sourceHeight is > 0 ? sourceHeight.Value : 1080;
        object? scale = render is null ? null : Get(render, "scale", null);
        string head = Py.Strip((PyObj.Truthy(scale) ? PyObj.Str(scale) : "").Split(':')[0]);
        if (head.Length > 0 && head.All(char.IsDigit) && Py.TryParseInt(head, out long nw) && nw > 0)
        {
            int height = (int)Math.Max(2, Py.RoundToInteger(nw * (double)h / Math.Max(1, w) / 2.0) * 2);
            return ((int)nw, height);
        }
        return (w, h);
    }

    /// <summary>
    /// _single_select_timeline_cmd: one FFmpeg process with exactly one source input. Returns
    /// the arguments (FFmpeg first) and the output duration. <paramref name="outputSize"/> is the
    /// encoded size (out_resolution); <paramref name="trackKinds"/> are the index's track_kinds.
    /// </summary>
    public static (List<string> Command, double Duration) SingleSelectTimeline(
        string ffmpeg,
        string source,
        IReadOnlyList<RenderPiece> pieces,
        string output,
        IReadOnlyDictionary<string, object?> render,
        int fps,
        string? scale,
        (int Width, int Height) outputSize,
        Func<bool> nvencWorks,
        IReadOnlyList<int>? tracks = null,
        string? assName = null,
        IReadOnlyDictionary<string, object?>? trackKinds = null,
        IReadOnlyList<string>? stemOutputs = null,
        string? progressPath = null)
    {
        if (pieces.Any(p => p is not TrimPiece and not ChapterPiece))
        {
            throw new ArgumentException("select timeline only accepts trim/chapter");
        }
        var (rows, totalDuration) = SingleDecodeRows(pieces);
        if (rows.Count == 0)
        {
            throw new ArgumentException("没有源画面片段");
        }
        List<int> lanes = tracks is { Count: > 0 } ? tracks.ToList() : [0];
        bool mix = PyObj.Truthy(Get(render, "mix_tracks", true)) && lanes.Count > 1;
        int width = Math.Max(16, outputSize.Width);
        int height = Math.Max(16, outputSize.Height);
        width -= width % 2;
        height -= height % 2;
        string selectExpr = SelectExpr(rows);
        string ptsExpr = RemapPtsExpr(rows);
        double maxSourceEnd = rows.Max(r => r.SourceEnd);
        var chapterIntervals = new List<(double Start, double End)>();
        double chapterCursor = 0.0;
        foreach (RenderPiece piece in pieces)
        {
            if (piece is ChapterPiece chapter)
            {
                double length = Py.Max(0.0, chapter.Duration);
                chapterIntervals.Add((chapterCursor, chapterCursor + length));
                chapterCursor += length;
            }
            else if (piece is TrimPiece trim)
            {
                chapterCursor += Py.Max(0.0, trim.End - trim.Start);
            }
        }

        var video = new StringBuilder($"[0:v:0]fps={fps},select='{selectExpr}',settb=AVTB,setpts='{ptsExpr}'");
        if (!string.IsNullOrEmpty(scale))
        {
            video.Append(",scale=").Append(scale);
        }
        video.Append(",format=yuv420p,setsar=1");
        List<string> videoEffects = SinglePieceEffects(rows, render, audio: false);
        if (videoEffects.Count > 0)
        {
            video.Append(',').Append(string.Join(",", videoEffects));
        }
        video.Append("[selected_v]");
        var graph = new List<string> { video.ToString(), "[1:v]settb=AVTB,setpts=PTS-STARTPTS,format=yuv420p[base_v]" };
        var composed = new StringBuilder("[base_v][selected_v]overlay=shortest=0:eof_action=pass:repeatlast=0");
        if (chapterIntervals.Count > 0)
        {
            // framesync would keep the last selected frame across a PTS hole; disabling the overlay shows the black base.
            string disabled = string.Join("+", chapterIntervals.Select(c => $"between(t,{FilterNumber(c.Start)},{FilterNumber(c.End)})"));
            composed.Append(":enable='not(").Append(disabled).Append(")'");
        }
        if (!string.IsNullOrEmpty(assName))
        {
            composed.Append(",ass=").Append(assName);
        }
        composed.Append("[video_out]");
        graph.Add(composed.ToString());

        List<string> audioEffects = SinglePieceEffects(rows, render, audio: true);
        List<string> stems = stemOutputs?.ToList() ?? [];
        if (stems.Count > 0 && stems.Count != lanes.Count)
        {
            throw new ArgumentException("stem_outputs must align with selected tracks");
        }
        var audioLabels = new List<string>();
        var stemLabels = new List<string>();
        for (int position = 0; position < lanes.Count; position++)
        {
            int track = lanes[position];
            var chain = new StringBuilder(
                $"[0:a:{track}]aresample=48000,aselect='{selectExpr}',asetpts='{ptsExpr}',"
                + "aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo");
            string kind = TrackKind(trackKinds, track);
            if (kind is "other" or "dense")
            {
                // float(r.get("game_track_gain_db", -3.0) or 0.0)
                double gain = FloatOr(render, "game_track_gain_db", -3.0, 0.0);
                if (Math.Abs(gain) > 0.1)
                {
                    chain.Append(",highshelf=f=3000:g=").Append(FilterNumber(gain));
                }
            }
            if (audioEffects.Count > 0)
            {
                chain.Append(',').Append(string.Join(",", audioEffects));
            }
            string label = $"selected_a{position}";
            chain.Append('[').Append(label).Append(']');
            graph.Add(chain.ToString());
            audioLabels.Add(label);
        }
        if (stems.Count > 0)
        {
            for (int position = 0; position < audioLabels.Count; position++)
            {
                string main = $"main_a{position}";
                string stem = $"stem_a{position}";
                graph.Add($"[{audioLabels[position]}]asplit=2[{main}][{stem}]");
                audioLabels[position] = main;
                stemLabels.Add(stem);
            }
        }

        int mainSilenceCount = mix || audioLabels.Count == 1 ? 1 : audioLabels.Count;
        int silenceCount = mainSilenceCount + stemLabels.Count;
        List<string> silenceLabels;
        if (silenceCount == 1)
        {
            silenceLabels = ["2:a"];
        }
        else
        {
            silenceLabels = Enumerable.Range(0, silenceCount).Select(p => $"timeline_silence{p}").ToList();
            graph.Add($"[2:a]asplit={silenceCount}{string.Concat(silenceLabels.Select(l => $"[{l}]"))}");
        }
        int silencePosition = 0;
        string total = FilterNumber(totalDuration);
        var maps = new List<string> { "-map", "[video_out]" };
        if (mix)
        {
            string joined = string.Concat(audioLabels.Select(l => $"[{l}]"));
            // normalize=1 averages the inputs: two coherent tracks summed raw would peak 6 dB higher.
            graph.Add($"{joined}amix=inputs={audioLabels.Count}:duration=longest:normalize=1,alimiter=limit=0.9:level=false[selected_mix]");
            graph.Add($"[{silenceLabels[silencePosition]}][selected_mix]amix=inputs=2:duration=first:normalize=0,atrim=0:{total}[audio_out]");
            silencePosition++;
            maps.AddRange(["-map", "[audio_out]"]);
        }
        else if (audioLabels.Count == 1)
        {
            graph.Add($"[{silenceLabels[silencePosition]}][{audioLabels[0]}]amix=inputs=2:duration=first:normalize=0,atrim=0:{total}[audio_out]");
            silencePosition++;
            maps.AddRange(["-map", "[audio_out]"]);
        }
        else
        {
            for (int position = 0; position < audioLabels.Count; position++)
            {
                string outputLabel = $"audio_out{position}";
                graph.Add($"[{silenceLabels[silencePosition]}][{audioLabels[position]}]amix=inputs=2:duration=first:normalize=0,atrim=0:{total}[{outputLabel}]");
                silencePosition++;
                maps.AddRange(["-map", $"[{outputLabel}]"]);
            }
        }
        for (int position = 0; position < stemLabels.Count; position++)
        {
            graph.Add($"[{silenceLabels[silencePosition]}][{stemLabels[position]}]amix=inputs=2:duration=first:normalize=0,atrim=0:{total}[stem_out{position}]");
            silencePosition++;
        }

        List<string> encoder = VideoEncoderArgs(render, render["crf"], nvencWorks);
        encoder.AddRange(["-c:a", "aac", "-b:a", PyObj.Str(render["audio_bitrate"]), "-ar", "48000", "-ac", "2"]);
        var command = new List<string>
        {
            ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-nostdin",
            "-t", FilterNumber(maxSourceEnd), "-i", source,
            "-f", "lavfi", "-i", $"color=c=black:s={width}x{height}:r={fps}:d={total}",
            "-f", "lavfi", "-i", $"anullsrc=r=48000:cl=stereo:d={total}",
            "-filter_complex", string.Join(";", graph),
        };
        if (!string.IsNullOrEmpty(progressPath))
        {
            command.AddRange(["-progress", progressPath, "-nostats"]);
        }
        command.AddRange(maps);
        command.AddRange(encoder);
        command.AddRange(["-t", total, "-movflags", "+faststart", output]);
        for (int position = 0; position < stems.Count; position++)
        {
            command.AddRange(["-map", $"[stem_out{position}]", "-vn", "-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2", "-t", total, stems[position]]);
        }
        return (command, totalDuration);
    }

    /// <summary>
    /// The filter graph moved into a script file (_single_timeline_cmd's filter_script_path), so a
    /// long timeline never meets the Windows command-line limit: "-filter_complex graph" becomes
    /// "-/filter_complex path" (FFmpeg 7.0 and later read an option's value from a file this way).
    /// The pinned FFmpeg build no longer knows the old "-filter_complex_script" ("Unrecognized option").
    /// Python probes each FFmpeg (ffmpeg_filter_script.py) to keep old builds on PATH working; C#
    /// always runs the pinned build, so it uses the new form. The graph text to write there (with a
    /// final newline) comes back too.
    /// </summary>
    public static (List<string> Command, string Script) WithFilterScript(IReadOnlyList<string> command, string scriptPath)
    {
        var result = command.ToList();
        int position = result.IndexOf("-filter_complex");
        if (position < 0)
        {
            return (result, "");
        }
        string graph = result[position + 1];
        result.RemoveRange(position, 2);
        result.InsertRange(position, ["-/filter_complex", scriptPath]);
        return (result, graph + "\n");
    }

    internal static string TrackKind(IReadOnlyDictionary<string, object?>? kinds, int track)
    {
        if (kinds is null)
        {
            return "";
        }
        object? row = kinds.TryGetValue(track.ToString(CultureInfo.InvariantCulture), out object? found) && PyObj.Truthy(found) ? found : null;
        return row is Dictionary<string, object?> map && map.TryGetValue("kind", out object? kind) ? PyObj.Str(kind) : "";
    }

    internal static object? Get(IReadOnlyDictionary<string, object?> map, string key, object? fallback) =>
        map.TryGetValue(key, out object? value) ? value : fallback;

    /// <summary>float(r.get(key, fallback) or orElse).</summary>
    internal static double FloatOr(IReadOnlyDictionary<string, object?> map, string key, double fallback, double orElse)
    {
        object? value = Get(map, key, fallback);
        if (!PyObj.Truthy(value))
        {
            return orElse;
        }
        return value is string s
            ? (Py.TryParseFloat(s, out double parsed) ? parsed : throw new FormatException($"could not convert string to float: '{s}'"))
            : PyObj.Float(value) ?? throw new FormatException($"{key} 不是数字");
    }

    /// <summary>Python int(value) for the numbers and numeric strings a config holds.</summary>
    internal static long ToInt(object? value) => value switch
    {
        long l => l,
        int i => i,
        bool b => b ? 1 : 0,
        double d => (long)Math.Truncate(d),
        string s when Py.TryParseInt(s, out long parsed) => parsed,
        _ => throw new FormatException($"invalid literal for int(): {PyObj.Str(value)}"),
    };
}
