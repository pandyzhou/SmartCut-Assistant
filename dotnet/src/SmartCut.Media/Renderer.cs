using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using SmartCut.Core;
using SmartCut.Core.Render;
using SmartCut.Core.Subtitles;

namespace SmartCut.Media;

/// <summary>What a render produced: the video, its length, both timelines (for subtitles) and any track stems.</summary>
public sealed record RenderResult(
    string Output,
    double Duration,
    IReadOnlyList<Remap.TimelineRow> Timeline,
    SequenceTimeline SequenceTimeline,
    IReadOnlyList<int> Tracks,
    IReadOnlyDictionary<string, string> Stems)
{
    public double Minutes => Duration / 60.0;

    /// <summary>After every source piece: its output end and whether that seam is "smooth" (crossfaded) or "hard".</summary>
    public IReadOnlyList<(double At, string Kind)> SeamKinds { get; init; } = [];

    /// <summary>The output ranges of chapter cards (black, so delivery checks skip them).</summary>
    public IReadOnlyList<(double Start, double End)> ChapterRanges { get; init; } = [];

    /// <summary>"single_source_timeline" or "legacy_segmented_compatibility".</summary>
    public string DecodeMode { get; init; } = "single_source_timeline";

    public int Pieces { get; init; }
}

/// <summary>
/// autocut.render: hard cuts and chapter cards in one FFmpeg process that decodes the source
/// once (the single-input timeline), crossfades through the segmented compatibility renderer,
/// with the selected audio tracks mixed (or kept apart) and, when export_stems is on, one WAV
/// per track. Burnt-in subtitles, the background bed and BGM are not ported yet.
/// </summary>
public static class Renderer
{
    private static readonly ConcurrentDictionary<string, (bool Works, string Why)> NvencCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>_nvenc_ok: whether this FFmpeg can really encode with NVENC (one second of black, tried once per FFmpeg).</summary>
    public static bool NvencWorks(string ffmpeg) => NvencCache.GetOrAdd(ffmpeg, ff =>
    {
        try
        {
            FfmpegRun run = Ffmpeg.Run(ff,
                ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=256x256:d=1", "-c:v", "h264_nvenc", "-f", "null", "-"],
                TimeSpan.FromSeconds(60));
            if (run.ExitCode == 0)
            {
                return (true, "");
            }
            string[] lines = Encoding.UTF8.GetString(run.Stderr).Trim().Split('\n');
            string last = lines.Length > 0 ? lines[^1].Trim() : "";
            return (false, last.Length > 0 ? last[..Math.Min(120, last.Length)] : $"ffmpeg 返回 {run.ExitCode}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message.Length > 120 ? ex.Message[..120] : ex.Message);
        }
    }).Works;

    /// <summary>nvenc_reason: why the last NVENC probe of this FFmpeg failed (empty if it worked or never ran).</summary>
    public static string NvencReason(string ffmpeg) => NvencCache.TryGetValue(ffmpeg, out var row) ? row.Why : "";

    /// <summary>The render frame rate: the source's, as 60, 30 or its own rounded value between 20 and 70; else 60.</summary>
    public static int FrameRate(double sourceFps)
    {
        if (sourceFps >= 20 && sourceFps <= 70)
        {
            return sourceFps >= 50 ? 60 : sourceFps >= 25 ? 30 : (int)Py.RoundToInteger(sourceFps);
        }
        return 60;
    }

    /// <summary>The render pieces for hard cuts: one plain trim per span.</summary>
    public static List<RenderPiece> HardCutPieces(IEnumerable<Interval> spans) =>
        spans.Select(s => (RenderPiece)new TrimPiece(s.Start, s.End, "", 0.30, 0.16, 0.0, 0.0)).ToList();

    /// <summary>The legacy timeline rows render() records: (output start, source start, duration), each rounded to 1 ms.</summary>
    public static List<Remap.TimelineRow> LegacyTimeline(IEnumerable<RenderPiece> pieces)
    {
        var rows = new List<Remap.TimelineRow>();
        double cursor = 0.0;
        foreach (RenderPiece piece in pieces)
        {
            if (piece is ChapterPiece chapter)
            {
                cursor += chapter.Duration;
                continue;
            }
            if (piece is TrimPiece trim)
            {
                double duration = Py.Max(0.0, trim.End - trim.Start);
                rows.Add(new Remap.TimelineRow(Py.Round(cursor, 3), Py.Round(trim.Start, 3), Py.Round(duration, 3)));
                cursor += duration;
            }
        }
        return rows;
    }

    /// <summary>The source offset each piece starts from (render()'s _piece_offsets, used by free-running tracks).</summary>
    public static List<double> PieceOffsets(IReadOnlyList<RenderPiece> pieces)
    {
        var offsets = new List<double>();
        double? cursor = null;
        foreach (RenderPiece piece in pieces)
        {
            double start = cursor ?? (piece is TrimPiece first ? first.Start : 0.0);
            offsets.Add(Py.Round(start, 3));
            if (piece is TrimPiece trim)
            {
                cursor = trim.End;
            }
            else if (piece is BridgePiece bridge)
            {
                cursor = bridge.Right.End;
            }
            else if (piece is AudioBridgePiece audioBridge)
            {
                cursor = audioBridge.Right.End;
            }
        }
        return offsets;
    }

    /// <summary>
    /// The tracks render() uses: the ones asked for, else render.tracks, else every stream;
    /// tracks that do not exist are dropped (with a log line), leaving [0] at worst.
    /// </summary>
    public static List<int> RenderTracks(IReadOnlyList<int>? requested, IReadOnlyDictionary<string, object?> render, int streamCount, Action<string>? log = null)
    {
        List<int> tracks = requested?.ToList() ?? [];
        if (requested is null && render.TryGetValue("tracks", out object? configured) && configured is List<object?> list)
        {
            tracks = list.Select(v => PyObj.Float(v)).Where(v => v is not null).Select(v => (int)Math.Truncate(v!.Value)).ToList();
        }
        if (tracks.Count == 0)
        {
            tracks = streamCount > 0 ? Enumerable.Range(0, streamCount).ToList() : [0];
        }
        if (streamCount > 0)
        {
            List<int> valid = tracks.Where(t => t >= 0 && t < streamCount).ToList();
            if (!valid.SequenceEqual(tracks))
            {
                List<int> fixedTracks = valid.Count > 0 ? valid : [0];
                log?.Invoke($"音轨序号越界，已修正：[{string.Join(", ", tracks)}] → [{string.Join(", ", fixedTracks)}]");
                tracks = fixedTracks;
            }
        }
        return tracks;
    }

    /// <summary>
    /// Renders the kept source spans to <paramref name="output"/>. <paramref name="render"/> is
    /// conf["render"]; <paramref name="tracks"/> are 0-based (null: render.tracks, else all).
    /// With <paramref name="transition"/> (conf["transition"]) the seams are listened to first
    /// (sound glue, chapter cards, tone EQ) and the judged <paramref name="seams"/> become
    /// crossfades; a timeline with any crossfade goes through the segmented renderer, as in
    /// Python. Without it every seam is a plain hard cut.
    /// </summary>
    public static RenderResult Render(
        string source,
        IReadOnlyList<Interval> spans,
        string output,
        IReadOnlyDictionary<string, object?> render,
        string ffmpeg,
        IReadOnlyList<int>? tracks = null,
        IReadOnlyDictionary<string, object?>? trackKinds = null,
        MediaInfo? media = null,
        Action<string>? log = null,
        Action<double>? progress = null,
        CancellationToken cancel = default,
        IReadOnlyList<Seam>? seams = null,
        IReadOnlyDictionary<string, object?>? transition = null,
        IReadOnlyList<Interval>? words = null,
        IReadOnlyList<Caption>? burnCaptions = null,
        IReadOnlyDictionary<string, object?>? burnStyle = null)
    {
        if (spans.Count == 0)
        {
            throw new ArgumentException("没有可输出的片段");
        }
        media ??= MediaProbe.Probe(source, ffmpeg);
        int fps = FrameRate(media.Fps);
        object? scaleValue = render.GetValueOrDefault("scale");
        string scale = PyObj.Truthy(scaleValue) ? PyObj.Str(scaleValue) : "";
        List<int> lanes = RenderTracks(tracks, render, media.AudioStreams.Count, log);
        string names = string.Join("、", lanes.Select(t => $"第 {t + 1} 条"));
        log?.Invoke(lanes.Count > 1 && PyObj.Truthy(render.GetValueOrDefault("mix_tracks", true)) ? $"音轨：{names} → 混音成一条" : $"音轨：{names}");

        var seamKinds = (seams ?? []).ToDictionary(s => s.Index, s => s.Kind);
        RenderLayout layout;
        if (transition is null)
        {
            layout = new RenderLayout(HardCutPieces(spans), 0);
        }
        else
        {
            SeamPrecheckResult prechecks = Prechecks(source, spans, seamKinds, transition, render, lanes[0], ffmpeg, words ?? [], log, cancel);
            layout = RenderLayout.Build(spans, seamKinds, transition, prechecks);
        }
        IReadOnlyList<RenderPiece> pieces = layout.Pieces;
        var (single, _, engineLog) = layout.Engine(render);
        foreach (string line in engineLog)
        {
            log?.Invoke(line);
        }
        var (timeline, chapterRanges, seamRows) = RenderLayout.Timeline(pieces);
        SequenceTimeline sequence = SequenceTimeline.Build(pieces, lanes, lanes, [], PieceOffsets(pieces), source);

        string outputFull = Path.GetFullPath(output);
        string folder = Path.GetDirectoryName(outputFull)!;
        Directory.CreateDirectory(folder);
        string work = Path.Combine(folder, ".smartcut-render-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(work);
        var stems = new Dictionary<string, string>();
        var size = RenderCommand.OutResolution(render, (int)media.Width, (int)media.Height);
        bool exportStems = PyObj.Truthy(render.GetValueOrDefault("export_stems", false));
        string stemDir = Path.Combine(folder, Path.GetFileNameWithoutExtension(outputFull) + "_分轨");
        double duration;
        try
        {
            if (single)
            {
                var stemTemps = new List<string>();
                var stemTargets = new List<(int Track, string Path)>();
                if (exportStems)
                {
                    Directory.CreateDirectory(stemDir);
                    foreach (int track in lanes)
                    {
                        stemTemps.Add(Path.Combine(work, $"stem_track_{track}.wav"));
                        stemTargets.Add((track, Path.Combine(stemDir, $"第{track + 1}条.wav")));
                    }
                }
                string temporary = Path.Combine(work, "p00000.mp4");
                string progressPath = Path.Combine(work, "single_progress.txt");
                string? timelineAss = null;
                if (burnCaptions is not null)
                {
                    try
                    {
                        Dictionary<string, object?> style = BurnStyle(burnStyle, size, null);
                        var (mapped, _) = Remap.RemapSegments(burnCaptions, timeline);
                        if (mapped.Count > 0)
                        {
                            string assPath = Path.Combine(work, "timeline.ass");
                            AssFile.Write(assPath, mapped, style, size.Width, size.Height);
                            timelineAss = AssArgument(assPath);
                            log?.Invoke($"字幕：{mapped.Count} 条按完整成片时间轴一次烧入");
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log?.Invoke("单输入字幕没烧进去（不影响出片）：" + (ex.Message.Length > 100 ? ex.Message[..100] : ex.Message));
                        timelineAss = null;
                    }
                }
                (List<string> command, duration) = RenderCommand.SingleSelectTimeline(
                    ffmpeg, source, pieces, temporary, render, fps, scale, size, () => NvencWorks(ffmpeg),
                    lanes, timelineAss, trackKinds, stemTemps, progressPath);
                var (scripted, graph) = RenderCommand.WithFilterScript(command, Path.Combine(work, "timeline_filter.txt"));
                File.WriteAllText(Path.Combine(work, "timeline_filter.txt"), graph, new UTF8Encoding(false));
                string encoder = scripted.Contains("h264_nvenc") ? "NVENC" : "libx264";
                log?.Invoke($"编码：{encoder}，{size.Width}x{size.Height}，{fps} 帧，成片 {Py.FormatFixed(duration / 60.0, 1)} 分钟");

                var (exitCode, stderr) = RunWithProgress(scripted, progressPath, duration, progress, cancel);
                if (exitCode != 0 || !File.Exists(temporary))
                {
                    string text = stderr.Trim();
                    throw new MediaException("单输入时间轴编码失败（未退回重复解码）：\n" + (text.Length > 0 ? (text.Length > 800 ? text[^800..] : text) : "（没有错误输出）"));
                }
                File.Move(temporary, outputFull, overwrite: true);
                for (int i = 0; i < stemTemps.Count; i++)
                {
                    if (File.Exists(stemTemps[i]) && new FileInfo(stemTemps[i]).Length > 44)
                    {
                        File.Move(stemTemps[i], stemTargets[i].Path, overwrite: true);
                        stems[$"第{stemTargets[i].Track + 1}条"] = stemTargets[i].Path;
                    }
                }
                if (stems.Count > 0)
                {
                    log?.Invoke($"  分轨导出：{stems.Count} 条已在同一次源解码中完成 → {Path.GetDirectoryName(stems.Values.First())}");
                }
            }
            else
            {
                Dictionary<int, string> pieceAss = [];
                if (burnCaptions is not null)
                {
                    try
                    {
                        Dictionary<string, object?> style = BurnStyle(burnStyle, size, log);
                        var mediaPieces = Enumerable.Range(0, pieces.Count).Where(i => pieces[i] is not ChapterPiece).ToList();
                        if (mediaPieces.Count != timeline.Count)
                        {
                            throw new InvalidOperationException($"subtitle timeline/piece mismatch: {timeline.Count} source rows for {mediaPieces.Count} media pieces");
                        }
                        for (int k = 0; k < mediaPieces.Count; k++)
                        {
                            int pieceIndex = mediaPieces[k];
                            if (pieces[pieceIndex] is not TrimPiece)
                            {
                                continue; // crossfade bridges are not burned: half a second is not worth it
                            }
                            var (local, _) = Remap.RemapSegments(burnCaptions, [new Remap.TimelineRow(0.0, timeline[k].SourceStart, timeline[k].Duration)]);
                            if (local.Count == 0)
                            {
                                continue;
                            }
                            string assPath = Path.Combine(work, $"s{pieceIndex:00000}.ass");
                            AssFile.Write(assPath, local, style, size.Width, size.Height);
                            pieceAss[pieceIndex] = AssArgument(assPath);
                        }
                        log?.Invoke($"字幕：{pieceAss.Count} 段里有台词，按成片时间轴烧进画面");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log?.Invoke("字幕没烧进去（不影响出片）：" + (ex.Message.Length > 100 ? ex.Message[..100] : ex.Message));
                        pieceAss = [];
                    }
                }
                duration = RenderSegmented(ffmpeg, source, pieces, work, outputFull, render, fps, scale, lanes, trackKinds, log, progress, cancel, pieceAss);
                if (exportStems && timeline.Count > 0)
                {
                    ExportStems(ffmpeg, source, timeline, lanes, stemDir, stems, log, cancel);
                }
            }
            MixBackgroundBed(ffmpeg, source, outputFull, render, lanes,
                timeline.Sum(r => r.Duration) + chapterRanges.Sum(c => c.End - c.Start), log, cancel);
            progress?.Invoke(1.0);
            return new RenderResult(outputFull, duration, timeline, sequence, lanes, stems)
            {
                SeamKinds = seamRows,
                ChapterRanges = chapterRanges,
                DecodeMode = single ? "single_source_timeline" : "legacy_segmented_compatibility",
                Pieces = pieces.Count,
            };
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// render()'s background bed: render.background_track (0-based, one of the kept tracks; -1 off)
    /// looped from the source under the whole video at background_gain_db, so the background
    /// does not come and go with the cuts. The first output track gets it, the others pass through.
    /// </summary>
    private static void MixBackgroundBed(string ffmpeg, string source, string output, IReadOnlyDictionary<string, object?> render,
        IReadOnlyList<int> lanes, double total, Action<string>? log, CancellationToken cancel)
    {
        object? configured = render.GetValueOrDefault("background_track");
        int track;
        try
        {
            track = configured is null ? -1 : (int)ToInt(configured);
        }
        catch (FormatException)
        {
            track = -1;
        }
        if (track >= 0 && !lanes.Contains(track))
        {
            log?.Invoke($"  贯穿底噪：第 {track + 1} 条不在勾选范围内，跳过");
            track = -1;
        }
        double gain = Transitions.NumberOr(render, "background_gain_db", -10.0, -10.0);
        if (track < 0 || total <= 1.0)
        {
            return;
        }
        string bedOut = output + ".bed.mp4";
        try
        {
            log?.Invoke($"  贯穿底噪：从源片第 {track + 1} 条音轨铺 {Py.FormatFixed(gain, 0)} dB 背景，覆盖全片 {Py.FormatFixed(total, 0)} 秒 …");
            int streams;
            try
            {
                streams = MediaProbe.Probe(output, ffmpeg).AudioStreams.Count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                streams = 1;
            }
            string bed = $"[1:a:{track}]volume={Py.FormatFixed(gain, 1)}dB,atrim=0:{Py.FormatFixed(total, 3)},asetpts=PTS-STARTPTS[bed];";
            string graph;
            var maps = new List<string> { "-map", "0:v" };
            if (streams > 1)
            {
                graph = bed + "[0:a:0][bed]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.95[a0]"
                        + string.Concat(Enumerable.Range(1, streams - 1).Select(k => $";[0:a:{k}]anull[keep{k}]"));
                maps.AddRange(["-map", "[a0]"]);
                for (int k = 1; k < streams; k++)
                {
                    maps.AddRange(["-map", $"[keep{k}]"]);
                }
            }
            else
            {
                graph = bed + "[0:a][bed]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.95[a]";
                maps.AddRange(["-map", "[a]"]);
            }
            var command = new List<string>
            {
                "-hide_banner", "-loglevel", "error", "-y", "-i", output,
                "-stream_loop", "-1", "-t", Py.FormatFixed(total, 3), "-i", source, "-filter_complex", graph,
            };
            command.AddRange(maps);
            command.AddRange(["-c:v", "copy", "-c:a", "aac", "-b:a", PyObj.Str(render["audio_bitrate"]), "-ar", "48000", "-ac", "2",
                "-movflags", "+faststart", bedOut]);
            FfmpegRun run = Ffmpeg.Run(ffmpeg, command, null, cancel);
            if (run.ExitCode == 0 && File.Exists(bedOut))
            {
                File.Move(bedOut, output, overwrite: true);
                log?.Invoke("  贯穿底噪：已混入（背景不会再随剪切忽断忽续）");
            }
            else
            {
                File.Delete(bedOut);
                string text = Encoding.UTF8.GetString(run.Stderr);
                log?.Invoke("  贯穿底噪混入失败：" + (text.Length > 200 ? text[^200..] : text));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke("  贯穿底噪跳过：" + (ex.Message.Length > 100 ? ex.Message[..100] : ex.Message));
        }
    }

    /// <summary>
    /// _SeamAudioWindows plus _render_seam_prechecks: the first selected track decoded once to
    /// 16 kHz PCM and read in windows; when that fails, each window is decoded on its own.
    /// </summary>
    private static SeamPrecheckResult Prechecks(
        string source, IReadOnlyList<Interval> spans, IReadOnlyDictionary<int, string> seamKinds,
        IReadOnlyDictionary<string, object?> transition, IReadOnlyDictionary<string, object?> render,
        int track, string ffmpeg, IReadOnlyList<Interval> words, Action<string>? log, CancellationToken cancel)
    {
        bool checkBand = Transitions.NumberOr(transition, "audio_glue", 0.15, 0.0) > 0.02
                         || Transitions.NumberOr(transition, "chapter_card", 0.0, 0.0) > 0.05;
        bool checkTone = PyObj.Truthy(render.TryGetValue("seam_tone_align", out object? align) ? align : true);
        if (spans.Count <= 1 || !(checkBand || checkTone))
        {
            return SeamPrecheckResult.Empty;
        }
        AudioEvidence? cache = null;
        try
        {
            cache = new AudioEvidence(source, [track], ffmpeg, cancel: cancel);
            cache.Prepare();
            log?.Invoke($"接缝音频：第 {track + 1} 条已建立共享 PCM，后续边界只读缓存窗口");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cache?.Dispose();
            cache = null;
            log?.Invoke("接缝共享 PCM 不可用，改用音频窗口：" + (ex.Message.Length > 100 ? ex.Message[..100] : ex.Message));
        }
        try
        {
            float[] Read(double start, double length)
            {
                cancel.ThrowIfCancellationRequested();
                start = Py.Max(0.0, start);
                length = Py.Max(0.0, length);
                if (length <= 0.0)
                {
                    return [];
                }
                if (cache is not null)
                {
                    return cache.ReviewSamples(track, start, start + length);
                }
                FfmpegRun run = Ffmpeg.Run(ffmpeg,
                [
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-ss", Py.FormatFixed(start, 3), "-t", Py.FormatFixed(length, 3),
                    "-i", source, "-map", $"0:a:{track}", "-ac", "1", "-ar", "16000", "-f", "s16le", "-",
                ], TimeSpan.FromMinutes(2), cancel);
                if (run.ExitCode != 0)
                {
                    string text = Encoding.UTF8.GetString(run.Stderr);
                    throw new MediaException(text.Length > 0 ? (text.Length > 400 ? text[^400..] : text) : "接缝音频窗口读取失败");
                }
                var samples = new float[run.Stdout.Length / 2];
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] = BitConverter.ToInt16(run.Stdout, 2 * i) / 32768f;
                }
                return samples;
            }
            return SeamPrechecks.Run(spans, seamKinds, transition, render, Read, words, log ?? (_ => { }));
        }
        finally
        {
            cache?.Dispose();
        }
    }

    /// <summary>
    /// The compatibility renderer: every piece encoded on its own (a few at a time, each retried
    /// after a pause, and at once without GPU decoding if that is what failed), then joined by
    /// stream copy. Returns the output length.
    /// </summary>
    /// <summary>The ass filter's argument for an absolute file: forward slashes, escaped colons, quoted.</summary>
    private static string AssArgument(string path) => "'" + path.Replace('\\', '/').Replace(":", "\\:") + "'";

    /// <summary>
    /// The caption style for burning at the output size: sizes scaled from 1080p, and a CJK font
    /// of this machine when the style's font is not installed (libass would draw boxes).
    /// </summary>
    private static Dictionary<string, object?> BurnStyle(IReadOnlyDictionary<string, object?>? style, (int Width, int Height) size, Action<string>? log)
    {
        var result = new Dictionary<string, object?>(style ?? new Dictionary<string, object?>());
        double ratio = size.Height / 1080.0;
        if (Math.Abs(ratio - 1.0) > 0.01)
        {
            foreach (string key in new[] { "size", "margin_v", "outline", "shadow" })
            {
                if (result.GetValueOrDefault(key) is (long or double) and var value && value is not bool)
                {
                    result[key] = (long)Math.Max(1, (int)Math.Round(PyObj.Float(value)!.Value * ratio, MidpointRounding.ToEven));
                }
            }
        }
        try
        {
            string font = PyObj.Truthy(result.GetValueOrDefault("font")) ? PyObj.Str(result["font"]) : "";
            if (!SystemFonts.Exists(font))
            {
                string fallback = SystemFonts.Default();
                result["font"] = fallback.Length > 0 ? fallback : result.GetValueOrDefault("font");
                log?.Invoke("字幕字体本机没有，改用 " + PyObj.Str(result["font"]));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return result;
    }

    private static double RenderSegmented(
        string ffmpeg, string source, IReadOnlyList<RenderPiece> pieces, string work, string output,
        IReadOnlyDictionary<string, object?> render, int fps, string scale, IReadOnlyList<int> lanes,
        IReadOnlyDictionary<string, object?>? trackKinds, Action<string>? log, Action<double>? progress, CancellationToken cancel,
        IReadOnlyDictionary<int, string>? pieceAss = null)
    {
        IReadOnlyList<string> hw = FrameGrabber.HwaccelArgs(ffmpeg);
        object? retriesValue = render.GetValueOrDefault("retries");
        int retries = PyObj.Truthy(retriesValue) ? (int)ToInt(retriesValue) : 2;
        object? workersValue = render.GetValueOrDefault("workers");
        int workers = PyObj.Truthy(workersValue) ? (int)ToInt(workersValue) : 3;
        var files = Enumerable.Range(0, pieces.Count).Select(i => Path.Combine(work, $"p{i:00000}.mp4")).ToList();
        double total = 0.0;
        int finished = 0;
        object gate = new();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(workers, pieces.Count)), CancellationToken = cancel };
        try
        {
            Parallel.ForEach(Enumerable.Range(0, pieces.Count), options, index =>
            {
                RenderPiece piece = pieces[index];
                var (command, length) = SegmentCommand.Piece(ffmpeg, source, piece, files[index], render, fps, scale, lanes,
                    () => NvencWorks(ffmpeg), hw, pieceAss?.GetValueOrDefault(index), trackKinds);
                string lastError = "";
                bool done = false;
                for (int attempt = 0; attempt <= retries && !done; attempt++)
                {
                    cancel.ThrowIfCancellationRequested();
                    FfmpegRun run = Ffmpeg.Run(command[0], command.Skip(1), null, cancel);
                    if (run.ExitCode != 0 && command.Contains("-hwaccel"))
                    {
                        // GPU decoding cannot read this material: try once more without it, straight away.
                        var soft = new List<string>();
                        for (int i = 0; i < command.Count; i++)
                        {
                            if (command[i] == "-hwaccel")
                            {
                                i++;
                                continue;
                            }
                            soft.Add(command[i]);
                        }
                        run = Ffmpeg.Run(soft[0], soft.Skip(1), null, cancel);
                    }
                    if (run.ExitCode == 0)
                    {
                        done = true;
                        break;
                    }
                    lastError = Encoding.UTF8.GetString(run.Stderr).Trim();
                    if (attempt < retries)
                    {
                        Task.Delay(TimeSpan.FromSeconds(1.5 * (attempt + 1)), cancel).Wait(cancel);
                    }
                }
                if (!done)
                {
                    string where = piece switch
                    {
                        TrimPiece trim => $"{Py.FormatFixed(trim.Start, 1)}–{Py.FormatFixed(trim.End, 1)}s",
                        BridgePiece bridge => $"叠化过渡 {Py.FormatFixed(bridge.Left.Start, 1)}–{Py.FormatFixed(bridge.Left.End, 1)}s",
                        AudioBridgePiece audio => $"叠化过渡 {Py.FormatFixed(audio.Left.Start, 1)}–{Py.FormatFixed(audio.Left.End, 1)}s",
                        _ => "章节卡",
                    };
                    throw new MediaException($"第 {index + 1}/{pieces.Count} 段编码失败（{where}，重试 {retries} 次仍不行）：\n"
                                             + (lastError.Length > 0 ? (lastError.Length > 500 ? lastError[^500..] : lastError) : "（没有错误输出）"));
                }
                lock (gate)
                {
                    total += length;
                    finished++;
                    progress?.Invoke(Math.Min(0.98, finished / (double)pieces.Count));
                }
            });
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(
                ex.InnerExceptions.FirstOrDefault(e => e is OperationCanceledException) ?? ex.InnerExceptions[0]).Throw();
            throw;
        }
        cancel.ThrowIfCancellationRequested();
        string listFile = Path.Combine(work, "concat.txt");
        File.WriteAllText(listFile, SegmentCommand.ConcatList(files), new UTF8Encoding(false));
        log?.Invoke("片段编码完成，正在拼接 …");
        List<string> concat = SegmentCommand.Concat(ffmpeg, listFile, output);
        FfmpegRun joined = Ffmpeg.Run(concat[0], concat.Skip(1), null, cancel);
        if (joined.ExitCode != 0)
        {
            string text = Encoding.UTF8.GetString(joined.Stderr);
            throw new MediaException("拼接失败：" + (text.Length > 800 ? text[^800..] : text));
        }
        return total;
    }

    /// <summary>The segmented renderer's stems: each track cut row by row from the source to WAV and joined.</summary>
    private static void ExportStems(string ffmpeg, string source, IReadOnlyList<Remap.TimelineRow> timeline, IReadOnlyList<int> lanes,
        string stemDir, Dictionary<string, string> stems, Action<string>? log, CancellationToken cancel)
    {
        try
        {
            Directory.CreateDirectory(stemDir);
            foreach (int track in lanes)
            {
                string target = Path.Combine(stemDir, $"第{track + 1}条.wav");
                var parts = new List<string>();
                for (int k = 0; k < timeline.Count; k++)
                {
                    string part = Path.Combine(stemDir, $"_p{k:000}_{track}.wav");
                    FfmpegRun run = Ffmpeg.Run(ffmpeg,
                    [
                        "-hide_banner", "-loglevel", "error", "-y", "-ss", Py.FormatFixed(timeline[k].SourceStart, 3),
                        "-t", Py.FormatFixed(timeline[k].Duration, 3), "-i", source, "-map", $"0:a:{track}",
                        "-vn", "-ac", "2", "-ar", "48000", "-c:a", "pcm_s16le", part,
                    ], null, cancel);
                    if (run.ExitCode == 0)
                    {
                        parts.Add(part);
                    }
                }
                if (parts.Count > 0)
                {
                    string list = Path.Combine(stemDir, $"_list_{track}.txt");
                    File.WriteAllText(list, SegmentCommand.ConcatList(parts), new UTF8Encoding(false));
                    FfmpegRun joined = Ffmpeg.Run(ffmpeg,
                        ["-hide_banner", "-loglevel", "error", "-y", "-f", "concat", "-safe", "0", "-i", list, "-c", "copy", target], null, cancel);
                    if (joined.ExitCode == 0)
                    {
                        stems[$"第{track + 1}条"] = target;
                    }
                    foreach (string part in parts)
                    {
                        File.Delete(part);
                    }
                    File.Delete(list);
                }
            }
            if (stems.Count > 0)
            {
                log?.Invoke($"  分轨导出：{stems.Count} 条 → {stemDir}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MediaException)
        {
            log?.Invoke("  分轨导出跳过：" + (ex.Message.Length > 80 ? ex.Message[..80] : ex.Message));
        }
    }

    private static long ToInt(object? value) => value switch
    {
        long l => l,
        int i => i,
        bool b => b ? 1 : 0,
        double d => (long)Math.Truncate(d),
        string s when Py.TryParseInt(s, out long parsed) => parsed,
        _ => throw new FormatException($"invalid literal for int(): {PyObj.Str(value)}"),
    };

    /// <summary>Runs FFmpeg, reporting its -progress out_time as a fraction (at most 0.98) until it ends.</summary>
    private static (int ExitCode, string Stderr) RunWithProgress(
        IReadOnlyList<string> command, string progressPath, double duration, Action<double>? progress, CancellationToken cancel)
    {
        var info = new ProcessStartInfo(command[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string argument in command.Skip(1))
        {
            info.ArgumentList.Add(argument);
        }
        using var process = new Process { StartInfo = info };
        process.Start();
        process.StandardInput.Close();
        Task<string> errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        Task drain = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
        double last = -1.0;
        while (!process.WaitForExit(150))
        {
            if (cancel.IsCancellationRequested)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
                process.WaitForExit(3000);
                cancel.ThrowIfCancellationRequested();
            }
            double? fraction = ReadProgress(progressPath, duration);
            if (fraction is double f && progress is not null && f >= last + 0.01)
            {
                progress(f);
                last = f;
            }
        }
        process.WaitForExit();
        drain.Wait(TimeSpan.FromSeconds(5));
        return (process.ExitCode, errors.Result);
    }

    private static double? ReadProgress(string path, double duration)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            string text;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                text = reader.ReadToEnd();
            }
            var values = new Dictionary<string, string>();
            foreach (string line in text.Split('\n'))
            {
                int eq = line.IndexOf('=');
                if (eq > 0)
                {
                    values[line[..eq]] = line[(eq + 1)..].TrimEnd('\r');
                }
            }
            string? raw = values.GetValueOrDefault("out_time_us") ?? values.GetValueOrDefault("out_time_ms");
            if (raw is null || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double micros))
            {
                return null;
            }
            return Math.Min(0.98, Math.Max(0.0, micros / 1000000.0 / Math.Max(0.001, duration)));
        }
        catch (IOException)
        {
            return null;
        }
    }
}
