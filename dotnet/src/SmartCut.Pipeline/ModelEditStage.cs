using System.Globalization;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Llm;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>Which editor decides the first cut.</summary>
public enum EditorChoice
{
    /// <summary>The model when one is configured (an API, or the local llama-server with its model downloaded), else the rules.</summary>
    Auto,

    /// <summary>Always the rule editor (keep all speech, drop long no-dialogue stretches).</summary>
    Rule,

    /// <summary>Always the model; an error when none is available.</summary>
    Model,
}

/// <summary>
/// model_editor.editor_by_model for the C# workflow: chapters from pauses (and cached picture
/// cuts), the absolute event timeline in batches, the model's authorised decisions, then the
/// kept timeline with a voiced opening. Not yet ported: OCR of key frames and the per-track
/// listening tags (the prompt says so for every event: 未取得逐轨标签).
/// </summary>
internal static class ModelEditStage
{
    /// <summary>
    /// The model to use, or null for the rule editor (with the reason logged). An API the user
    /// chose always wins over the local model; the two are never mixed.
    /// </summary>
    public static IChatModel? Open(string home, EditorChoice choice, ApiSettings api, Action<string> log)
    {
        if (choice == EditorChoice.Rule)
        {
            return null;
        }
        if (api.Enabled)
        {
            return new ApiClient(api, Path.Combine(home, "logs", "ai-api.log"), "editor");
        }
        string? missing = LlamaServer.Unavailable(home);
        if (missing is null)
        {
            return new LlamaServer(home);
        }
        if (choice == EditorChoice.Model)
        {
            throw new InvalidOperationException("模型剪辑需要大模型，但" + missing + "（设置 → 本地模型档位里下载，或配置 AI API）");
        }
        log($"   没有可用的大模型（{missing}），这次用规则剪辑");
        return null;
    }

    public static (List<Interval> Keep, Dictionary<string, object?> Evidence) Run(
        IndexData data, string indexDir, string source, string ffmpeg, IChatModel llm, string level, double keepRatio,
        IReadOnlyList<int> selectedTracks, string backendSignature, Action<string> log, CancellationToken cancel)
    {
        double duration = data.Duration;
        var segments = data.Segments();
        List<EditorUnit> units = ModelEditor.Units(segments);
        if (units.Count == 0)
        {
            throw new InvalidOperationException("索引里没有逐句台词，模型剪辑师无从判断（先跑分析）");
        }
        log("③ 剪辑师（模型）：先看画面、听声音，再自己出剪辑单…");
        List<double> shots = CachedShotCuts(data, indexDir);
        if (shots.Count == 0)
        {
            log("   没有画面跳变缓存（shot_cuts.json），只用停顿分章");
        }
        List<Interval> chapters = ModelEditor.Chapters(units, shots, duration);
        if (chapters.Count == 0)
        {
            chapters = [new Interval(0.0, duration)];
        }
        log($"   章节：{chapters.Count} 章（长停顿 + 画面跳变）");
        log("   画面：C# 版暂不抽关键帧做文字识别，模型只看时间轴、台词和停顿");

        IReadOnlyList<object?> annotated = PyObj.Items((data["neutral"] as Dictionary<string, object?>)?.GetValueOrDefault("segments"));
        List<ChapterRow> rows = ModelEditor.ChapterLines(units, chapters);
        string wholeBody = ModelEditor.Body(rows, annotated: annotated);
        List<EditorBatch> batches = ModelEditor.BatchRows(rows, annotated: annotated, maxChars: Math.Max(400, ModelEditor.MaxBodyChars - 240));
        log($"   时间轴：{PyText.Length(wholeBody)} 字（章 + 事件），分 {batches.Count} 批完整判断");
        double target = Math.Max(0.15, Math.Min(1.0, keepRatio));
        log($"   力度：{level} / 目标保留 {Py.FormatFixed(target * 100.0, 0)}%（模型按内容价值分配）");
        if (PyText.Length(wholeBody) > ModelEditor.MaxBodyChars)
        {
            log($"   时间轴超过 {ModelEditor.MaxBodyChars} 字，已按章拆成 {batches.Count} 批（没有截掉事件）");
        }
        if (annotated.Count > 0)
        {
            object? lowProb = (data["neutral"] as Dictionary<string, object?>)?.GetValueOrDefault("low_prob");
            double low = PyObj.Truthy(lowProb) && PyObj.Float(lowProb) is double v ? v : 0.70;
            log($"   中立转写：{annotated.Count} 句台词带同音候选（把握 < {Py.FormatFixed(low, 2)}）");
        }
        log("   " + llm.Describe);

        var script = data["script"] as Dictionary<string, object?>;
        EditorPlan plan = ModelEditor.AskBatches(llm, batches, level, duration, log, script is { Count: > 0 } ? script : new Dictionary<string, object?>(),
            units, target, cancel);

        List<Interval> delete = ModelEditor.CleanDelete(plan.Delete, duration);
        List<Interval> keep = ModelEditor.KeepSpans(delete, duration);
        if (keep.Count > 0)
        {
            int track = data.SpeechTracks(selectedTracks).Concat(selectedTracks).DefaultIfEmpty(0).First();
            double firstVoice = FirstVoicedNear(source, keep[0].Start, track, ffmpeg, cancel);
            keep = ModelEditor.EnforceOpening(keep, firstVoice, log);
        }
        if (keep.Count == 0)
        {
            throw new InvalidOperationException("模型把片子删光了（keep 为空），拒绝出片");
        }
        ModelEditor.CoverageReport(keep, units, duration, log);
        double actual = ModelEditor.UnitsIn(keep, units) / (double)units.Count;
        double timeline = duration > 0 ? Py.Sum(keep.Select(s => s.End - s.Start)) / duration : 0.0;
        log("   模型理由：" + PyText.Slice(plan.Reason, 0, 120));
        var evidence = new Dictionary<string, object?>
        {
            ["delete"] = delete.Select(s => (object?)new List<object?> { s.Start, s.End }).ToList(),
            ["backend_signature"] = backendSignature,
            ["chapters"] = (long)chapters.Count,
            ["batch_count"] = (long)plan.Batches.Count,
            ["batches"] = plan.Batches.Cast<object?>().ToList(),
            ["reason"] = plan.Reason,
            ["target_keep_ratio"] = target,
            ["actual_keep_ratio"] = actual,
            ["timeline_keep_ratio"] = timeline,
            ["keep_ratio_delta"] = actual - target,
            ["audio_tracks"] = selectedTracks.Select(t => (object?)(long)t).ToList(),
            ["audio_evidence"] = new List<object?>(),
            ["visual_evidence"] = new List<object?>(),
            ["reviewed_by"] = llm.ReviewedBy,
        };
        return (keep, evidence);
    }

    /// <summary>autocut.shot_cuts_of's disk cache (index\shot_cuts.json), when it belongs to this source file as it is now.</summary>
    internal static List<double> CachedShotCuts(IndexData data, string indexDir)
    {
        string source = data.Source;
        string path = Path.Combine(indexDir, "shot_cuts.json");
        try
        {
            if (source.Length == 0 || !File.Exists(source) || !File.Exists(path))
            {
                return [];
            }
            var info = new FileInfo(source);
            long mtime = (long)Math.Truncate((info.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds);
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (PyObj.FromJson(doc.RootElement) is not Dictionary<string, object?> blob
                || !SmartCut.Core.Editing.EditPlan.PyEquals(blob.GetValueOrDefault("size"), info.Length)
                || !SmartCut.Core.Editing.EditPlan.PyEquals(blob.GetValueOrDefault("mtime"), mtime)
                || blob.GetValueOrDefault("source") is not string stored || stored != source)
            {
                return [];
            }
            return PyObj.Items(blob.GetValueOrDefault("cuts")).Select(PyObj.Float).OfType<double>().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>_first_voiced_near: 6 s of one track from <paramref name="start"/> at 16 kHz, then the 20 ms envelope.</summary>
    internal static double FirstVoicedNear(string source, double start, int track, string ffmpeg, CancellationToken cancel, double window = 6.0)
    {
        start = Math.Max(0.0, start);
        string F3(double x) => Py.FormatFixed(x, 3);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-ss", F3(start), "-t", F3(window), "-i", source,
            "-map", "0:a:" + track.ToString(CultureInfo.InvariantCulture), "-ac", "1", "-ar", "16000", "-f", "s16le", "-",
        };
        try
        {
            FfmpegRun run = Ffmpeg.Run(ffmpeg, args, TimeSpan.FromMinutes(2), cancel);
            if (run.Stdout.Length == 0)
            {
                return start;
            }
            float[] audio = AudioDecoder.FromS16le(run.Stdout);
            return ModelEditor.FirstVoiced(audio, start);
        }
        catch (Exception ex) when (ex is MediaException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            return start;
        }
    }
}
