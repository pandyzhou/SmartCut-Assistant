using System.Text;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Core.Render;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>
/// rendered_output_qc.review_rendered_output and seam_continuity.score_seams on the actual
/// output file: ffprobe for the container, the output's PCM (decoded once per audio stream)
/// for the listening windows and seams, and the rendered key frames for the visual check.
/// </summary>
public static class RenderedReview
{
    private static string Ffprobe(string ffmpeg)
    {
        string sibling = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        return File.Exists(sibling) ? sibling : "ffprobe";
    }

    private static double Finite(JsonElement row, string key)
    {
        if (!row.TryGetProperty(key, out JsonElement e))
        {
            return 0.0;
        }
        double value = e.ValueKind switch
        {
            JsonValueKind.Number => e.GetDouble(),
            JsonValueKind.String when double.TryParse(e.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) => v,
            _ => 0.0,
        };
        return double.IsFinite(value) ? value : 0.0;
    }

    /// <summary>probe_media: the streams and durations ffprobe reports, in Python's compact shape.</summary>
    public static Dictionary<string, object?> ProbeMedia(string path, string ffmpeg, CancellationToken cancel = default)
    {
        FfmpegRun run = Ffmpeg.Run(Ffprobe(ffmpeg),
        [
            "-v", "error", "-show_entries",
            "format=duration,size:stream=index,codec_type,codec_name,duration,sample_rate,channels,width,height,avg_frame_rate",
            "-of", "json", path,
        ], TimeSpan.FromSeconds(60), cancel);
        if (run.ExitCode != 0)
        {
            string message = Encoding.UTF8.GetString(run.Stderr);
            throw new InvalidOperationException("ffprobe 读取成片失败：" + (message.Length > 1000 ? message[^1000..] : message));
        }
        using JsonDocument doc = JsonDocument.Parse(run.Stdout.Length > 0 ? run.Stdout : "{}"u8.ToArray());
        var streams = new List<Dictionary<string, object?>>();
        if (doc.RootElement.TryGetProperty("streams", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement row in list.EnumerateArray())
            {
                var item = new Dictionary<string, object?>
                {
                    ["index"] = row.TryGetProperty("index", out JsonElement i) && i.TryGetInt64(out long index) ? index : (long)streams.Count,
                    ["type"] = row.TryGetProperty("codec_type", out JsonElement t) ? t.GetString() ?? "" : "",
                    ["codec"] = row.TryGetProperty("codec_name", out JsonElement c) ? c.GetString() ?? "" : "",
                    ["duration"] = Finite(row, "duration"),
                };
                foreach (string key in new[] { "sample_rate", "channels", "width", "height" })
                {
                    item[key] = (long)Finite(row, key);
                }
                if (row.TryGetProperty("avg_frame_rate", out JsonElement rate) && rate.GetString() is { Length: > 0 } fps)
                {
                    item["avg_frame_rate"] = fps;
                }
                streams.Add(item);
            }
        }
        JsonElement format = doc.RootElement.TryGetProperty("format", out JsonElement f) ? f : default;
        return new Dictionary<string, object?>
        {
            ["duration"] = format.ValueKind == JsonValueKind.Object ? Finite(format, "duration") : 0.0,
            ["size"] = format.ValueKind == JsonValueKind.Object ? (long)Finite(format, "size") : 0L,
            ["streams"] = streams.Select(s => (object?)s).ToList(),
            ["video_streams"] = streams.Where(s => s["type"] as string == "video").Select(s => (object?)s).ToList(),
            ["audio_streams"] = streams.Where(s => s["type"] as string == "audio").Select(s => (object?)s).ToList(),
        };
    }

    private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;

    /// <summary>review_rendered_output: the container, listening windows on every output audio stream, cut words, half sentences and key frames.</summary>
    public static Dictionary<string, object?> Review(string path, object? timeline, Dictionary<string, object?>? sequenceTimeline,
        IEnumerable<object?> words, IEnumerable<object?> segments, IReadOnlyList<(double Start, double End)> skipRanges, double? expectedDuration,
        IReadOnlyList<int> selectedTracks, bool expectAudio, string outputDir, int maxNodes, string ffmpeg, CancellationToken cancel)
    {
        object? sourceTimeline = (object?)sequenceTimeline ?? timeline;
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(outputDir);
        var findings = new List<Dictionary<string, object?>>();
        cancel.ThrowIfCancellationRequested();
        if (!File.Exists(path) || new FileInfo(path).Length <= 0)
        {
            findings.Add(RenderedQc.Finding("render_file_missing", "container", "critical", "找不到有效的实际成片文件", [], null, true, 1.0, "rerender"));
            return RenderedQc.FinishReport(path, [], [], [], findings, expectedDuration, selectedTracks);
        }
        Dictionary<string, object?> probe;
        try
        {
            probe = ProbeMedia(path, ffmpeg, cancel);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            findings.Add(RenderedQc.Finding("render_probe_failed", "container", "critical", ex.Message, [], null, true, 1.0, "rerender_or_repair_container"));
            return RenderedQc.FinishReport(path, [], [], [], findings, expectedDuration, selectedTracks);
        }
        double duration = PyObj.Float(probe["duration"]) ?? 0.0;
        var videoStreams = PyObj.Items(probe["video_streams"]).OfType<Dictionary<string, object?>>().ToList();
        var audioStreams = PyObj.Items(probe["audio_streams"]).OfType<Dictionary<string, object?>>().ToList();
        if (videoStreams.Count == 0)
        {
            findings.Add(RenderedQc.Finding("render_video_missing", "container", "critical", "实际成片没有可解码视频轨", [], null, true, 1.0, "rerender"));
        }
        if (expectAudio && audioStreams.Count == 0)
        {
            findings.Add(RenderedQc.Finding("render_audio_missing", "audio", "critical", "实际成片没有可解码音轨", [], null, true, 1.0, "rerender_audio"));
        }
        if (duration <= 0)
        {
            findings.Add(RenderedQc.Finding("render_duration_invalid", "container", "critical", "实际成片时长无效", [], null, true, 1.0, "rerender"));
        }
        if (expectedDuration is null)
        {
            double expected = sequenceTimeline is not null
                ? PyObj.Float(sequenceTimeline.GetValueOrDefault("duration")) ?? 0.0
                : Py.Sum(RenderedQc.TimelineRows(timeline).Select(r => r.Duration));
            expectedDuration = expected != 0 ? expected : null;
        }
        if (expectedDuration is double want && want != 0 && duration > 0)
        {
            double delta = Math.Abs(duration - want);
            double tolerance = Py.Max(0.35, want * 0.01);
            if (delta > tolerance)
            {
                bool severe = delta > Py.Max(1.0, want * 0.03);
                findings.Add(RenderedQc.Finding("render_duration_mismatch", "container", severe ? "critical" : "major",
                    $"实际成片时长与最终时间线不一致（差 {Py.FormatFixed(delta, 3)} 秒）", [], [0.0, duration], severe, 0.98, "inspect_render_timeline"));
            }
        }
        var videoDurations = videoStreams.Select(s => PyObj.Float(s["duration"]) ?? 0.0).Where(d => d != 0).ToList();
        var audioDurations = audioStreams.Select(s => PyObj.Float(s["duration"]) ?? 0.0).Where(d => d != 0).ToList();
        if (videoDurations.Count > 0 && audioDurations.Count > 0)
        {
            double avDelta = Math.Abs(videoDurations.Max() - audioDurations.Max());
            if (avDelta > Py.Max(0.35, duration * 0.005))
            {
                findings.Add(RenderedQc.Finding("render_av_duration_mismatch", "container", "major",
                    $"实际成片音轨与画面时长不一致（差 {Py.FormatFixed(avDelta, 3)} 秒）", [], [0.0, duration], false, 0.96, "repair_audio_video_sync"));
            }
        }

        List<Dictionary<string, object?>> nodes = RenderedQc.SelectReviewNodes(duration, timeline, maxNodes);
        if (skipRanges.Count > 0)
        {
            nodes = nodes.Where(n => !skipRanges.Any(r => r.Start - 0.15 <= (double)n["time"]! && (double)n["time"]! <= r.End + 0.15)).ToList();
        }
        var audioReports = new List<Dictionary<string, object?>>();
        var cacheReport = new Dictionary<string, object?>
        {
            ["status"] = "not_needed", ["mode"] = "shared_pcm_index", ["sample_rate"] = 16000L, ["tracks"] = new List<object?>(),
        };
        if (expectAudio && audioStreams.Count > 0)
        {
            AudioEvidence? cache = null;
            try
            {
                cache = new AudioEvidence(path, Enumerable.Range(0, audioStreams.Count), ffmpeg, cancel: cancel);
                cache.Prepare();
                cacheReport = new Dictionary<string, object?>
                {
                    ["status"] = "ready", ["mode"] = "shared_pcm_index", ["sample_rate"] = (long)AudioEvidence.SampleRate,
                    ["tracks"] = Enumerable.Range(0, audioStreams.Count).Select(t => (object?)new Dictionary<string, object?>
                    {
                        ["ordinal"] = (long)t, ["duration"] = cache.Duration(t), ["reused"] = false,
                    }).ToList(),
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                cache?.Dispose();
                cache = null;
                cacheReport = new Dictionary<string, object?>
                {
                    ["status"] = "failed", ["mode"] = "shared_pcm_index", ["sample_rate"] = 16000L, ["tracks"] = new List<object?>(), ["error"] = ex.Message,
                };
                findings.Add(RenderedQc.Finding("render_audio_cache_failed", "audio", "major", "实际成片共享音频索引建立失败：" + ex.Message,
                    ["rendered_audio_cache"], [0.0, duration], false, 1.0, "retry_audio_review"));
            }
            if (cache is not null)
            {
                using (cache)
                {
                    for (int ordinal = 0; ordinal < audioStreams.Count; ordinal++)
                    {
                        string trackId = $"rendered_audio_{ordinal}";
                        foreach (Dictionary<string, object?> node in nodes)
                        {
                            cancel.ThrowIfCancellationRequested();
                            double time = (double)node["time"]!;
                            double start = Py.Max(0.0, time - 0.55), end = Py.Min(duration, time + 0.55);
                            if (node["kind"] as string == "output_start")
                            {
                                (start, end) = (0.0, Py.Min(duration, 0.9));
                            }
                            else if (node["kind"] as string == "output_end")
                            {
                                (start, end) = (Py.Max(0.0, duration - 0.9), duration);
                            }
                            Dictionary<string, object?> report;
                            try
                            {
                                report = RenderedQc.AnalyzeRenderedAudioWindow(cache.ReviewSamples(ordinal, start, end), AudioEvidence.SampleRate, node, start, trackId);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                report = new Dictionary<string, object?>
                                {
                                    ["node_id"] = node["id"], ["kind"] = node["kind"], ["track_id"] = trackId, ["actual_audio_inspected"] = false, ["rms_db"] = -120.0,
                                    ["findings"] = new List<object?>
                                    {
                                        RenderedQc.Finding("render_audio_window_failed", "audio", "major", ex.Message, [PyObj.Str(node["id"]), "audio:" + trackId],
                                            [start, end], false, 1.0, "retry_audio_review"),
                                    },
                                };
                            }
                            report["audio_stream_ordinal"] = (long)ordinal;
                            report["container_stream_index"] = audioStreams[ordinal].GetValueOrDefault("index");
                            report["cache_key"] = null;
                            report["cache_reused"] = false;
                            audioReports.Add(report);
                            findings.AddRange(PyObj.Items(report["findings"]).OfType<Dictionary<string, object?>>());
                        }
                    }
                }
            }
            var inspected = audioReports.Where(r => r.GetValueOrDefault("actual_audio_inspected") is true).ToList();
            if (inspected.Count > 0 && inspected.All(r => (PyObj.Float(r.GetValueOrDefault("rms_db")) ?? -120.0) < -55.0))
            {
                findings.Add(RenderedQc.Finding("render_audio_silent", "audio", "critical", "实际成片抽样音频全部接近静音", [], [0.0, duration], true, 0.98, "rerender_audio"));
            }
        }
        findings.AddRange(RenderedQc.FindWordBoundaryCuts(sourceTimeline, words));
        List<object?> segs = segments.ToList();
        if (segs.Count > 0)
        {
            findings.AddRange(RenderedQc.FindHalfSentences(sourceTimeline, segs));
        }
        List<Dictionary<string, object?>> visualRows;
        try
        {
            MediaInfo media = MediaProbe.Probe(path, ffmpeg);
            (visualRows, _) = VisualReview.AnalyzeNodes(ffmpeg, path, media, duration, nodes.Select(n => new Dictionary<string, object?>(n)).ToList(), null, cancel);
            findings.AddRange(RenderedQc.VisualFindings(visualRows));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            visualRows = [];
            findings.Add(RenderedQc.Finding("render_visual_review_failed", "visual", "major", ex.Message, [], null, false, 1.0, "retry_visual_review"));
        }
        Dictionary<string, object?> result = RenderedQc.FinishReport(path, probe, audioReports, visualRows, findings, expectedDuration, selectedTracks,
            nodes, expectAudio, cacheReport);
        if (sequenceTimeline is not null)
        {
            result["sequence_revision"] = sequenceTimeline.GetValueOrDefault("sequence_revision");
            result["sequence_timeline_schema"] = sequenceTimeline.GetValueOrDefault("schema");
        }
        return result;
    }

    /// <summary>seam_continuity.score_seams: every real cut of the output (crossfaded seams skipped), sound and picture.</summary>
    public static List<Dictionary<string, object?>> ScoreSeams(string path, IReadOnlyList<SmartCut.Core.Subtitles.Remap.TimelineRow> timeline,
        IReadOnlyList<double> smoothAt, string ffmpeg, CancellationToken cancel, double audioWeight = 0.7)
    {
        var stamps = timeline.Where(r => r.Duration > 0).Select(r => (r.OutputStart, r.SourceStart, r.Duration)).ToList();
        var rows = new List<Dictionary<string, object?>>();
        if (stamps.Count < 2)
        {
            return rows;
        }
        using var cache = new AudioEvidence(path, [0], ffmpeg, cancel: cancel);
        cache.Prepare();
        double total = cache.Duration(0);
        float[] audio = cache.ReviewSamples(0, 0.0, total);
        var seams = SeamContinuity.SeamsToScore(stamps, smoothAt, total);
        if (seams.Count == 0)
        {
            return rows;
        }
        MediaInfo media = MediaProbe.Probe(path, ffmpeg);
        var times = seams.SelectMany(s => new[] { s.At - 0.05, s.At + 0.05 }).ToList();
        Dictionary<double, BgrFrame?> frames = FrameGrabber.Grab(ffmpeg, path, media, times, width: 320, cancel: cancel);
        foreach (var (at, index) in seams)
        {
            cancel.ThrowIfCancellationRequested();
            var (audioScore, audioDetail) = SeamContinuity.AudioSeam(audio, (int)(at * SeamContinuity.SampleRate));
            var (visualScore, visualDetail) = SeamContinuity.VisualSeam(frames.GetValueOrDefault(at - 0.05), frames.GetValueOrDefault(at + 0.05));
            rows.Add(new Dictionary<string, object?>
            {
                ["at"] = Py.Round(at, 2), ["index"] = (long)index, ["audio"] = audioScore, ["visual"] = visualScore,
                ["total"] = SeamContinuity.Combine(audioScore, visualScore, audioWeight),
                ["audio_detail"] = audioDetail, ["visual_detail"] = visualDetail,
            });
        }
        return rows;
    }

    /// <summary>coords_report.build on the output's first audio track.</summary>
    public static Dictionary<string, object?> CoordsReceipt(string path, IEnumerable<double> points, string ffmpeg, string home,
        Dictionary<string, object?> extra, CancellationToken cancel)
    {
        using var cache = new AudioEvidence(path, [0], ffmpeg, cancel: cancel);
        cache.Prepare();
        float[] audio = cache.ReviewSamples(0, 0.0, cache.Duration(0));
        return CoordsReport.Build(path, audio, AudioEvidence.SampleRate, points, CoordsReport.MatrixRows(home), extra, cancel);
    }

    /// <summary>coords_report.write: the receipt as indented JSON, written through a temporary file.</summary>
    public static string WriteReceipt(Dictionary<string, object?> report, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, PyJson.DumpsIndented(report, 1), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
        return path;
    }

    internal static string Short(string text, int length) => Cut(text, length);
}
