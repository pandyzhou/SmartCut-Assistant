using System.Text;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Asr;
using SmartCut.Core.Premiere;

namespace SmartCut.Pipeline;

/// <summary>
/// The Premiere panel's full smart edit on the C# rule workflow: bridge_worker.smart_edit and
/// pr_workflow.run, with the same messages ("log", "progress", then "result" or "error") and
/// the same result fields (keep spans, PR delete ranges and keystrokes, project paths, the
/// editable subtitle tracks), so the panel and host.jsx stay as they are.
/// </summary>
public static class PremiereSmartEdit
{
    private const double TimeTolerance = 0.04;

    /// <summary>
    /// Runs the edit for the sequence the panel last posted (工作目录\pr_sequence.txt), reporting
    /// through <paramref name="emit"/>. Each log line also goes to 工作目录\sync_server.log.
    /// </summary>
    public static void Run(string home, Func<ISpeechRecognizer>? recognizer, Action<Dictionary<string, object?>> emit, CancellationToken cancel = default)
    {
        home = NtPath.AbsPath(home);
        PrSequence? sequence = LoadSequence(home);
        if (sequence is null)
        {
            emit(new Dictionary<string, object?> { ["error"] = "还没有 PR 序列数据，先读取当前序列" });
            return;
        }
        void JobLog(string message)
        {
            BridgeLog(home, "SMART_EDIT " + message);
            emit(new Dictionary<string, object?> { ["log"] = message });
        }
        try
        {
            string source = sequence.Video.Count > 0 ? sequence.Video[0].Path : "";
            string? indexDir = source.Length > 0 ? FindIndex(home, source) : null;
            Dictionary<string, object?> result = Plan(sequence, home, indexDir, recognizer, JobLog,
                fraction => emit(new Dictionary<string, object?>
                {
                    ["progress"] = new Dictionary<string, object?> { ["fraction"] = fraction },
                }), cancel);
            foreach (var (key, value) in AllocateProjectPaths(home, source))
            {
                result[key] = value;
            }
            Dictionary<string, object?> subtitles;
            try
            {
                subtitles = SubtitleFiles.WriteEditableTracks(
                    IndexData.Load((string)result["index_dir"]!), PrWorkflow.CanonicalKeepSpans(KeepSpans(result)),
                    (string)result["project_path"]!, home, JobLog);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                string warning = "字幕生成失败，已跳过字幕轨但继续生成可编辑 PR 工程：" + CutSteps.Cut(ex.Message, 200);
                JobLog("  " + warning);
                subtitles = new Dictionary<string, object?>
                {
                    ["tracks"] = new List<object?>(),
                    ["count"] = 0L,
                    ["converter"] = "",
                    ["warning"] = warning,
                };
            }
            var tracks = subtitles.GetValueOrDefault("tracks") as List<object?> ?? [];
            result["subtitle_tracks"] = tracks;
            result["subtitle_count"] = PyObj.Float(subtitles.GetValueOrDefault("count")) is double n ? (long)n : 0L;
            result["subtitle_converter"] = PyObj.Str(subtitles.GetValueOrDefault("converter") ?? "");
            if (tracks.Count > 0)
            {
                JobLog($"PR 可编辑字幕：简体中文、繁体中文各 {result["subtitle_count"]} 条");
            }
            if (PyObj.Truthy(subtitles.GetValueOrDefault("warning")))
            {
                JobLog("PR 可编辑字幕：" + PyObj.Str(subtitles["warning"]));
            }
            emit(new Dictionary<string, object?> { ["result"] = result });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            emit(new Dictionary<string, object?> { ["error"] = ex.Message });
        }
    }

    /// <summary>
    /// pr_workflow.run on the C# workflow: validate the sequence, pick its audio tracks, run the
    /// edit up to the frozen timeline, and project the kept spans onto PR delete ranges.
    /// </summary>
    public static Dictionary<string, object?> Plan(
        PrSequence sequence, string home, string? indexDir, Func<ISpeechRecognizer>? recognizer,
        Action<string> log, Action<double>? progress = null, CancellationToken cancel = default)
    {
        var (source, video) = ValidateSequence(sequence);
        List<int> tracks = SelectedAudioTracks(sequence, source, home);
        var (keepRatio, level, mode) = CutPipeline.Settings(home);
        string audioOutputMode = AudioOutputMode(home);
        indexDir ??= Path.Combine(home, "工作目录", "索引", Path.GetFileNameWithoutExtension(source));
        string outputDir = Path.Combine(home, "工作目录", "PR智能剪辑");
        Directory.CreateDirectory(outputDir);
        log($"PR 完整智能剪辑：{EditConfigMode(mode)} / 保留 {Py.FormatFixed(keepRatio * 100.0, 0)}% / 音轨 {string.Join(",", tracks.Select(t => $"A{t + 1}"))}（C# 规则流水线）");
        string fingerprint = PrWorkflow.SequenceFingerprint(sequence);
        string taskId = $"PR-{Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(fingerprint)))[..10]}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        var pipeline = new CutPipeline(new CutOptions
        {
            Source = source,
            Home = home,
            IndexDir = indexDir,
            OutputDir = outputDir,
            KeepRatio = keepRatio,
            Mode = mode,
            Tracks = tracks,
            TaskId = taskId,
        }, recognizer, log, progress, cancel);
        EditOutcome edit = pipeline.Edit();
        List<Interval> keep = PrWorkflow.CanonicalKeepSpans(edit.Spans);
        if (keep.Count == 0)
        {
            throw new InvalidOperationException("完整智能剪辑没有返回可执行的保留时间轴");
        }
        List<PrDeleteRange> ranges = PrWorkflow.DeleteRangesFromKeep(video, keep);
        List<PrOperation> ops = PrWorkflow.OperationsForRanges(ranges, video);
        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["source"] = source,
            ["index_dir"] = indexDir,
            ["level"] = edit.Level,
            ["keep_ratio"] = edit.KeepRatio,
            ["mode"] = edit.Mode,
            ["tracks"] = tracks.Select(t => (object?)(long)t).ToList(),
            ["audio_track_numbers"] = tracks.Select(t => (object?)(long)(t + 1)).ToList(),
            ["audio_output_mode"] = audioOutputMode,
            ["fingerprint"] = fingerprint,
            ["keep_spans"] = keep.Select(s => (object?)new List<object?> { s.Start, s.End }).ToList(),
            ["ranges"] = ranges.Select(r => (object?)new Dictionary<string, object?>
            {
                ["start"] = r.Start, ["end"] = r.End, ["expected"] = r.Expected, ["clip"] = (long)r.Clip,
            }).ToList(),
            ["ops"] = ops.Select(Operation).ToList(),
            ["count"] = (long)ranges.Count,
            ["expected_shorten"] = Py.Round(Py.Sum(ranges.Select(r => r.Expected)), 3),
            ["task_id"] = taskId,
            ["plan_path"] = edit.PlanPath,
            ["director_passed"] = null,
            ["director_debrief"] = null,
            ["engine"] = "smartcut-dotnet-rules",
        };
    }

    /// <summary>pr_workflow._validate_sequence: one source file, no speed changes, no overlaps; the video clips in timeline order.</summary>
    public static (string Source, List<PrClip> Video) ValidateSequence(PrSequence sequence)
    {
        List<PrClip> video = sequence.Video.ToList();
        if (video.Count == 0)
        {
            throw new ArgumentException("当前 PR 序列没有视频片段");
        }
        var sources = video.Where(c => c.Path.Length > 0).Select(c => NtPath.NormCaseAbs(c.Path)).Distinct().ToList();
        if (sources.Count != 1)
        {
            throw new ArgumentException("第一版完整智能剪辑只支持一个原素材；当前序列包含多个素材");
        }
        string source = video.First(c => c.Path.Length > 0 && NtPath.NormCaseAbs(c.Path) == sources[0]).Path;
        if (!File.Exists(source))
        {
            throw new ArgumentException("找不到 PR 序列引用的原素材：" + source);
        }
        List<PrClip> ordered = video.OrderBy(c => c.Start).ThenBy(c => c.End).ToList();
        double? previousEnd = null;
        foreach (PrClip clip in ordered)
        {
            if (clip.End <= clip.Start || clip.Out <= clip.In)
            {
                throw new ArgumentException("PR 时间轴存在无效片段，未执行智能剪辑");
            }
            double timelineLength = clip.End - clip.Start;
            double sourceLength = clip.Out - clip.In;
            if (Math.Abs(timelineLength - sourceLength) > Py.Max(0.08, sourceLength * 0.005))
            {
                throw new ArgumentException("当前序列包含变速/反向片段，第一版暂不自动剪，避免坐标错位");
            }
            if (previousEnd is double end && clip.Start < end - TimeTolerance)
            {
                throw new ArgumentException("当前序列存在重叠画面或多机位，第一版暂不自动剪");
            }
            previousEnd = Py.Max(previousEnd ?? clip.End, clip.End);
        }
        return (source, ordered);
    }

    /// <summary>
    /// pr_workflow.selected_audio_tracks: the saved source-stream choice (autocut_tracks) when
    /// there is one, else the unmuted PR audio tracks that carry this source (0-based).
    /// </summary>
    public static List<int> SelectedAudioTracks(PrSequence sequence, string source, string home)
    {
        string sourceKey = NtPath.NormCaseAbs(source);
        var states = new Dictionary<long, bool?>();
        foreach (PrTrack track in sequence.Tracks)
        {
            if ((track.Kind ?? "").ToUpperInvariant() == "A")
            {
                states[track.Track] = track.Muted;
            }
        }
        var available = new HashSet<int>();
        var active = new SortedSet<int>();
        foreach (PrClip clip in sequence.Audio)
        {
            if (clip.Track <= 0 || NtPath.NormCaseAbs(clip.Path) != sourceKey)
            {
                continue;
            }
            int lane = (int)clip.Track - 1;
            available.Add(lane);
            if (states.TryGetValue(clip.Track, out bool? muted) && muted == true)
            {
                continue;
            }
            active.Add(lane);
        }
        var configured = new List<int>();
        string outputMode = "all";
        try
        {
            JsonElement settings = ReadSettings(home);
            if (settings.ValueKind == JsonValueKind.Object)
            {
                string raw = settings.TryGetProperty("autocut_tracks", out JsonElement t) && PyJson.Truthy(t) ? PyJson.ToStr(t) : "";
                foreach (string part in raw.Replace("，", ",").Split(','))
                {
                    string value = Py.Strip(part);
                    if (value.Length > 0 && value.All(char.IsDigit) && Py.TryParseInt(value, out long number) && number > 0)
                    {
                        configured.Add((int)number - 1);
                    }
                }
                outputMode = (settings.TryGetProperty("pr_output_audio_mode", out JsonElement m) && PyJson.Truthy(m) ? PyJson.ToStr(m) : "all").ToLowerInvariant();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            configured = [];
        }
        if (configured.Count > 0)
        {
            if (outputMode == "selected")
            {
                var missing = configured.Where(t => !available.Contains(t)).ToList();
                if (missing.Count > 0)
                {
                    throw new ArgumentException("只保留所选轨需要源音轨与 PR 目标轨同序；当前序列缺少 " + string.Join(",", missing.Select(t => $"A{t + 1}")));
                }
            }
            return configured;
        }
        if (active.Count == 0)
        {
            throw new ArgumentException("当前 PR 序列没有可用的未静音音轨");
        }
        return active.ToList();
    }

    /// <summary>pr_workflow._audio_output_mode: "all" or "selected".</summary>
    public static string AudioOutputMode(string home)
    {
        try
        {
            JsonElement settings = ReadSettings(home);
            string value = settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("pr_output_audio_mode", out JsonElement m) && PyJson.Truthy(m)
                ? PyJson.ToStr(m).ToLowerInvariant()
                : "all";
            return value is "all" or "selected" ? value : "all";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "all";
        }
    }

    /// <summary>sync_server.find_index: the index folder under 工作目录\索引 whose index.json names this source.</summary>
    public static string? FindIndex(string home, string source)
    {
        string work = Path.Combine(home, "工作目录", "索引");
        if (string.IsNullOrEmpty(source) || !Directory.Exists(work))
        {
            return null;
        }
        string target = NtPath.NormCaseAbs(source);
        foreach (string folder in Directory.EnumerateFileSystemEntries(work).Order(StringComparer.Ordinal))
        {
            string path = Path.Combine(folder, "index.json");
            if (!File.Exists(path))
            {
                continue;
            }
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
                string stored = doc.RootElement.TryGetProperty("source", out JsonElement s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "";
                if (stored.Length > 0 && NtPath.NormCaseAbs(stored) == target)
                {
                    return folder;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }
        return null;
    }

    /// <summary>sync_server.allocate_project_paths: a fresh backup/editable .prproj pair in 导出 beside the source (else 工作目录\PR工程).</summary>
    public static Dictionary<string, object?> AllocateProjectPaths(string home, string source, string? stamp = null)
    {
        source = NtPath.AbsPath(source);
        string stem = Path.GetFileNameWithoutExtension(source);
        if (stem.Length == 0)
        {
            stem = "SmartCut";
        }
        stamp ??= DateTime.Now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        (string Backup, string Output) pair;
        try
        {
            pair = UniqueProjectPair(Path.Combine(Path.GetDirectoryName(source) ?? "", "导出"), stem, stamp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            pair = UniqueProjectPair(Path.Combine(home, "工作目录", "PR工程"), stem, stamp);
        }
        return new Dictionary<string, object?> { ["project_backup_path"] = pair.Backup, ["project_path"] = pair.Output };
    }

    /// <summary>_safe_project_stem: Windows-safe, no trailing spaces or dots, at most 96 characters.</summary>
    public static string SafeProjectStem(string? value)
    {
        string text = Py.Strip(string.IsNullOrEmpty(value) ? "SmartCut" : value);
        foreach (char c in "<>:\"/\\|?*")
        {
            text = text.Replace(c, '_');
        }
        text = PyText.Slice(text.TrimEnd(' ', '.'), 0, 96);
        return text.Length > 0 ? text : "SmartCut";
    }

    private static (string Backup, string Output) UniqueProjectPair(string directory, string stem, string stamp)
    {
        Directory.CreateDirectory(directory);
        string baseName = $"{SafeProjectStem(stem)}_SmartCut_{stamp}";
        string suffix = "";
        int number = 1;
        while (true)
        {
            string backup = Path.Combine(directory, baseName + suffix + "_剪辑前备份.prproj");
            string output = Path.Combine(directory, baseName + suffix + "_可编辑工程.prproj");
            if (!File.Exists(backup) && !File.Exists(output) && !Directory.Exists(backup) && !Directory.Exists(output))
            {
                return (backup, output);
            }
            number++;
            suffix = $"_{number}";
        }
    }

    private static PrSequence? LoadSequence(string home)
    {
        string path = Path.Combine(home, "工作目录", "pr_sequence.txt");
        try
        {
            return File.Exists(path) ? SequenceText.Parse(Encoding.UTF8.GetString(File.ReadAllBytes(path))) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static JsonElement ReadSettings(string home)
    {
        string path = Path.Combine(home, "conf", "settings.json");
        if (!File.Exists(path))
        {
            return default;
        }
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
        return doc.RootElement.Clone();
    }

    private static void BridgeLog(string home, string line)
    {
        try
        {
            string file = Path.Combine(home, "工作目录", "sync_server.log");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss} {line}\r\n", new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static object? Operation(PrOperation op)
    {
        var row = new Dictionary<string, object?> { ["op"] = op.Op };
        if (op.T is double t)
        {
            row["t"] = t;
        }
        if (op.K is not null)
        {
            row["k"] = op.K;
        }
        if (op.Expected is double expected)
        {
            row["expected"] = expected;
        }
        return row;
    }

    private static List<Interval> KeepSpans(Dictionary<string, object?> result) =>
        PyObj.Items(result["keep_spans"]).OfType<List<object?>>()
            .Select(row => new Interval(PyObj.Float(row[0]) ?? 0.0, PyObj.Float(row[1]) ?? 0.0))
            .ToList();

    private static string EditConfigMode(string mode) => SmartCut.Core.Editing.EditConfig.NormalizeMode(mode);
}
