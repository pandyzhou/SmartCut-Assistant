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
}

/// <summary>
/// autocut.render for hard cuts: the kept spans in one FFmpeg process that decodes the source
/// once (the single-input timeline), with the selected audio tracks mixed (or kept apart) and,
/// when export_stems is on, one WAV per track from the same decode. Transitions, chapter cards,
/// burnt-in subtitles, the background bed and BGM are not ported yet.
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
        CancellationToken cancel = default)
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

        List<RenderPiece> pieces = HardCutPieces(spans);
        var (eligible, reason) = RenderCommand.SingleDecodeEligibility(pieces);
        if (!eligible)
        {
            throw new InvalidOperationException("单输入时间轴不能渲染这些片段：" + reason);
        }
        log?.Invoke($"开始渲染：{pieces.Count} 个片段（其中 0 处叠化）");
        log?.Invoke("渲染引擎：单输入时间轴（原素材只打开、顺序解码一次）");
        List<Remap.TimelineRow> timeline = LegacyTimeline(pieces);
        SequenceTimeline sequence = SequenceTimeline.Build(pieces, lanes, lanes, [], PieceOffsets(pieces), source);

        string outputFull = Path.GetFullPath(output);
        string folder = Path.GetDirectoryName(outputFull)!;
        Directory.CreateDirectory(folder);
        string work = Path.Combine(folder, ".smartcut-render-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(work);
        var stems = new Dictionary<string, string>();
        try
        {
            var stemTemps = new List<string>();
            var stemTargets = new List<(int Track, string Path)>();
            if (PyObj.Truthy(render.GetValueOrDefault("export_stems", false)))
            {
                string stemDir = Path.Combine(folder, Path.GetFileNameWithoutExtension(outputFull) + "_分轨");
                Directory.CreateDirectory(stemDir);
                foreach (int track in lanes)
                {
                    stemTemps.Add(Path.Combine(work, $"stem_track_{track}.wav"));
                    stemTargets.Add((track, Path.Combine(stemDir, $"第{track + 1}条.wav")));
                }
            }
            var size = RenderCommand.OutResolution(render, (int)media.Width, (int)media.Height);
            string temporary = Path.Combine(work, "p00000.mp4");
            string progressPath = Path.Combine(work, "single_progress.txt");
            var (command, duration) = RenderCommand.SingleSelectTimeline(
                ffmpeg, source, pieces, temporary, render, fps, scale, size, () => NvencWorks(ffmpeg),
                lanes, null, trackKinds, stemTemps, progressPath);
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
            progress?.Invoke(1.0);
            return new RenderResult(outputFull, duration, timeline, sequence, lanes, stems);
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
