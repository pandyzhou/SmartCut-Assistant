using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SmartCut.Analyze;
using SmartCut.Core;
using SmartCut.Core.Render;
using SmartCut.Core.Asr;
using SmartCut.Core.Editing;
using SmartCut.Core.Premiere;
using SmartCut.Core.Settings;
using SmartCut.Core.Subtitles;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>What one run of the C# workflow should do.</summary>
public sealed record CutOptions
{
    public required string Source { get; init; }

    /// <summary>The SmartCut folder (conf\, 工作目录\).</summary>
    public required string Home { get; init; }

    /// <summary>The index folder; default &lt;output&gt;\&lt;stem&gt;_索引, as autopilot's command line.</summary>
    public string? IndexDir { get; init; }

    /// <summary>Where the video goes; default the 导出 (or 成片) folder beside the source.</summary>
    public string? OutputDir { get; init; }

    /// <summary>Content kept, 0.15–1.00; default conf\settings.json (keep_ratio or cut_level), else 75%.</summary>
    public double? KeepRatio { get; init; }

    /// <summary>gameplay / general; default conf\settings.json edit_mode, else gameplay.</summary>
    public string? Mode { get; init; }

    /// <summary>
    /// Audio tracks, 0-based; null: conf\settings.json autocut_tracks (numbered from 1), and when
    /// that is empty every track for the analysis and render.tracks (else all) for the video.
    /// </summary>
    public IReadOnlyList<int>? Tracks { get; init; }

    /// <summary>Mix the chosen tracks into one (true) or keep them apart; null: settings.json mix_mode when set, else autocut.json.</summary>
    public bool? MixTracks { get; init; }

    public string? Ffmpeg { get; init; }

    /// <summary>
    /// llm_gateway.backend_signature() of the model settings: written into a new index as
    /// ai_backend_signature and required of a reused one (index_freshness). Null: computed from
    /// conf\settings.json and the SMARTCUT_AI_* variables.
    /// </summary>
    public string? BackendSignature { get; init; }

    /// <summary>Who makes the first cut: the model when available (default), always the rules, or always the model.</summary>
    public EditorChoice Editor { get; init; } = EditorChoice.Auto;

    /// <summary>A ready model for the model editor (tests); null: the API or local model the settings choose.</summary>
    public SmartCut.Llm.IChatModel? ChatModel { get; init; }

    public bool ForceReindex { get; init; }

    /// <summary>Mix BGM from the library (conf\bgm.json) under the video; null: conf\settings.json bgm (default on).</summary>
    public bool? UseBgm { get; init; }

    /// <summary>Burn the captions into the picture (null: settings.json burn_subs).</summary>
    public bool? BurnSubs { get; init; }

    public string? TaskId { get; init; }
}

/// <summary>The frozen edit: the timeline, the plan it was written into, and what led to it.</summary>
public sealed record EditOutcome(
    string Source,
    string IndexDir,
    IndexData Index,
    Dictionary<string, object?> Conf,
    double KeepRatio,
    string Level,
    string Mode,
    IReadOnlyList<int> SelectedTracks,
    IReadOnlyList<Interval> SemanticSpans,
    IReadOnlyList<Interval> RefinedSpans,
    IReadOnlyList<Interval> Spans,
    Dictionary<string, object?> Plan,
    string PlanPath,
    Dictionary<string, object?> CutFinal,
    IReadOnlyList<string> Logs,
    IReadOnlyList<(string Stage, double Seconds)> Stages)
{
    /// <summary>The transition the role chose at every seam (hard cut, short video fade or crossfade).</summary>
    public IReadOnlyList<Seam> Seams { get; init; } = [];

    /// <summary>The task id the plans, the issue ledger and the long-term memory record.</summary>
    public string TaskId { get; init; } = "";
}

/// <summary>A rendered edit: the video, its subtitles and the task report.</summary>
public sealed record RenderOutcome(string Video, double Minutes, string? Subtitles, int SubtitleCount, string Report, IReadOnlyDictionary<string, string> Stems)
{
    /// <summary>The ASS file written beside the SRT (same captions, for post-production).</summary>
    public string? Ass { get; init; }
}

/// <summary>
/// The C# workflow: analyse (or reuse a fresh index), the script (the writer, when a model is
/// configured and the mode edits along a story), the first cut (the model editor when a model
/// is configured, else the rule editor), boundary refinement, cut-point finalisation, then
/// render and subtitles. Every stage writes the same content-addressed plan artifacts
/// as autopilot (index\plans\).
/// </summary>
public sealed class CutPipeline(
    CutOptions options,
    Func<ISpeechRecognizer>? recognizer = null,
    Action<string>? log = null,
    Action<double>? progress = null,
    CancellationToken cancel = default)
{
    private readonly List<(string, double)> _stages = [];
    private readonly AppSettings _settings = AppSettings.Load(options.Home);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Lazy<SmartCut.Llm.ApiSettings> _api = new(() => SmartCut.Llm.ApiSettings.Load(options.Home));
    private string _engine = "SmartCut C# 规则流水线（不使用大模型）";

    /// <summary>The backend signature the index must carry: the option, else that of the model settings.</summary>
    public string BackendSignature => options.BackendSignature is { Length: > 0 } given ? given : _api.Value.BackendSignature();

    public string Source { get; } = Path.GetFullPath(options.Source);

    public string Stem => Path.GetFileNameWithoutExtension(Source);

    /// <summary>The tracks asked for, 0-based: the option, else the settings page's choice; null for automatic.</summary>
    public IReadOnlyList<int>? Tracks => options.Tracks ?? _settings.Tracks?.Select(t => t - 1).ToList();

    /// <summary>autopilot._out_dir: 导出 beside the source (成片 if only that exists), else one level up.</summary>
    public string OutputDir => options.OutputDir is { Length: > 0 } dir ? Path.GetFullPath(dir) : DefaultOutputDir(Source);

    public string IndexDir => options.IndexDir is { Length: > 0 } dir ? Path.GetFullPath(dir) : Path.Combine(OutputDir, Stem + "_索引");

    public static string DefaultOutputDir(string source)
    {
        string? parent = Path.GetDirectoryName(source);
        foreach (string? folder in new[] { parent, parent is null ? null : Path.GetDirectoryName(parent) })
        {
            if (folder is not null && Directory.Exists(folder))
            {
                string export = Path.Combine(folder, "导出");
                if (!Directory.Exists(export) && Directory.Exists(Path.Combine(folder, "成片")))
                {
                    export = Path.Combine(folder, "成片");
                }
                return export;
            }
        }
        return Path.Combine(parent ?? "", "导出");
    }

    /// <summary>pr_workflow._settings: keep ratio (keep_ratio or the legacy cut_level), its level and the edit mode.</summary>
    public static (double KeepRatio, string Level, string Mode) Settings(string home)
    {
        string path = Path.Combine(home, "conf", "settings.json");
        JsonElement settings = default;
        try
        {
            if (File.Exists(path))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
                settings = doc.RootElement.Clone();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        double ratio = CutStrength.RatioFromSettings(settings, null);
        string mode = settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("edit_mode", out JsonElement m) && PyJson.Truthy(m)
            ? PyJson.ToStr(m)
            : EditConfig.DefaultMode;
        return (ratio, CutStrength.LevelForRatio(ratio), mode);
    }

    private void Log(string message) => log?.Invoke(message);

    private void Done(string name, Stopwatch started)
    {
        double seconds = Py.Round(started.Elapsed.TotalSeconds, 1);
        _stages.Add((name, seconds));
        Log($"耗时 {name}：{Py.FormatFixed(seconds, 1)} 秒");
    }

    /// <summary>
    /// autopilot's writer stage: the script of chapters the model editor follows. Only for a
    /// mode that edits along a story, a complete index and a configured model; a script that
    /// was written for this timeline, strength, mode and backend is kept. The script goes into
    /// index.json, and 剧本.md beside it is the copy a person can read.
    /// </summary>
    private void Writer(IndexData data, string indexDir, string level, double keepRatio, string mode, SmartCut.Llm.IChatModel? model)
    {
        Stopwatch stage = Stopwatch.StartNew();
        if (!EditConfig.StoryStructure(mode))
        {
            Log("② 编剧：通用模式不强制生成剧情剧本");
        }
        else if (!PyObj.Truthy(data["analysis"]) || !PyObj.Truthy(data["segments"]))
        {
            Log("② 编剧：索引不完整，后续使用兜底剧情策略");
        }
        else if (model is null)
        {
            Log("② 编剧：没有大模型，这次不写剧本（规则剪辑不看剧本）");
        }
        else
        {
            var script = data["script"] as Dictionary<string, object?> ?? new Dictionary<string, object?>();
            string backend = BackendSignature;
            object? cutLevel = script.GetValueOrDefault("cut_level");
            object? scriptMode = script.GetValueOrDefault("mode");
            bool mismatch = (PyObj.Truthy(cutLevel) ? PyObj.Str(cutLevel) : "") != level
                || !EditPlan.PyEquals(script.GetValueOrDefault("keep_ratio"), keepRatio)
                || (PyObj.Truthy(scriptMode) ? PyObj.Str(scriptMode) : "") != mode
                || script.GetValueOrDefault("timeline_schema") as string != SourceTimeline.Schema
                || script.GetValueOrDefault("decision_space") as string != "source_timeline_event_ids"
                || (script.TryGetValue("backend_signature", out object? written) ? written as string : "local") != backend
                || script.GetValueOrDefault("timeline_revision") as string != SourceTimeline.Revision(SmartCut.Llm.ScriptWriter.SourceEvents(data.Data));
            if (!PyObj.Truthy(script.GetValueOrDefault("sections")) || mismatch)
            {
                Log($"② 编剧：按{level}力度整理全片剧本…");
                // An API answers each role under that role's own instructions; the local model is shared with the editor.
                SmartCut.Llm.IChatModel writer = model is SmartCut.Llm.ApiClient
                    ? new SmartCut.Llm.ApiClient(_api.Value, Path.Combine(options.Home, "logs", "ai-api.log"), "writer")
                    : model;
                void Readable(string text)
                {
                    string path = Path.Combine(indexDir, "剧本.md");
                    try
                    {
                        File.WriteAllText(path, TextFile.PythonNewlines(text), new UTF8Encoding(false));
                        Log("   剧本文件：" + path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log("   剧本文件没写成：" + PyText.Slice(ex.Message, 0, 60));
                    }
                }
                SmartCut.Llm.ScriptResult result = SmartCut.Llm.ScriptWriter.Build(
                    data.Data, () => writer, backend, message => Log("   " + message), level, mode, keepRatio: keepRatio,
                    markdown: Readable, cancel: cancel);
                if (result.IndexChanged)
                {
                    Analyzer.WriteIndex(Path.Combine(indexDir, "index.json"), data.Data);
                }
            }
            else
            {
                Log($"② 编剧：现有剧本已匹配{level}力度");
            }
        }
        Done("编剧", stage);
    }

    /// <summary>Analysis, the script and the edit, up to the frozen timeline (autopilot's stages ① to ⑥; the director reviews text and audio so far).</summary>
    public EditOutcome Edit()
    {
        if (!File.Exists(Source))
        {
            throw new FileNotFoundException("素材不存在", Source);
        }
        string ffmpeg = options.Ffmpeg ?? Ffmpeg.Find(options.Home);
        var (settingsRatio, _, settingsMode) = Settings(options.Home);
        double keepRatio = CutStrength.NormalizeRatio(options.KeepRatio ?? settingsRatio, null);
        string level = CutStrength.LevelForRatio(keepRatio);
        string mode = EditConfig.NormalizeMode(options.Mode ?? settingsMode);
        string indexDir = IndexDir;
        Directory.CreateDirectory(OutputDir);

        Stopwatch stage = Stopwatch.StartNew();
        Analyze(indexDir, ffmpeg);
        IndexData data = IndexData.Load(indexDir);
        Log($"   素材 {Py.FormatFixed(data.Duration / 60.0, 1)} 分钟 / {data.Segments().Count} 句台词");
        Done("分析", stage);
        cancel.ThrowIfCancellationRequested();

        SmartCut.Llm.IChatModel? model = options.Editor == EditorChoice.Rule ? null : options.ChatModel;
        bool ownsModel = false;
        if (model is null && options.Editor != EditorChoice.Rule && data.Segments().Any(s => s.End > s.Start))
        {
            model = ModelEditStage.Open(options.Home, options.Editor, _api.Value, Log);
            ownsModel = model is not null;
        }
        else if (model is null && options.Editor == EditorChoice.Model)
        {
            throw new InvalidOperationException("索引里没有逐句台词，模型剪辑师无从判断（先跑分析）");
        }
        try
        {
            Writer(data, indexDir, level, keepRatio, mode, model);
        }
        catch
        {
            if (ownsModel)
            {
                (model as IDisposable)?.Dispose();
            }
            throw;
        }
        cancel.ThrowIfCancellationRequested();

        stage = Stopwatch.StartNew();
        var logs = new List<string>();
        void AddLog(string message)
        {
            logs.Add(message);
            Log("   " + message);
        }
        Dictionary<string, object?> conf = EditConfig.ForEditor(options.Home, mode, Log);
        bool? mix = options.MixTracks ?? (_settings.InFile("mix_mode") ? _settings.MixTracks : null);
        if (mix is { } mixTracks && conf.GetValueOrDefault("render") is Dictionary<string, object?> renderConf)
        {
            renderConf["mix_tracks"] = mixTracks;
        }
        List<int> selected = data.SelectedTracks(Tracks, () => AllTracks(ffmpeg));
        object? schema = data["schema"];
        var evidence = new Dictionary<string, object?>
        {
            ["index_schema"] = PyObj.Truthy(schema) ? schema : new Dictionary<string, object?>(),
        };
        List<Interval> semantic;
        if (model is not null)
        {
            try
            {
                (semantic, evidence["model_editor"]) = ModelEditStage.Run(
                    data, indexDir, Source, ffmpeg, model, level, keepRatio, selected, BackendSignature, Log, cancel);
            }
            finally
            {
                if (ownsModel)
                {
                    (model as IDisposable)?.Dispose();
                }
            }
            _engine = $"SmartCut C# 流水线 + 模型剪辑（{model.Describe}）";
        }
        else
        {
            Log($"③ 剪辑师：{EditConfig.ModeLabel(mode)} / 保留 {Py.FormatFixed(keepRatio * 100.0, 0)}% 规则初剪（保留全部台词，删掉无对白长段）");
            semantic = CutSteps.RuleEditorSpans(data, keepRatio, AddLog);
            if (semantic.Count == 0)
            {
                throw new InvalidOperationException("规则剪辑没有留下任何片段（素材时长为 0？）");
            }
            evidence["editor"] = new Dictionary<string, object?>
            {
                ["candidate_count"] = (long)semantic.Count,
                ["rule"] = "keep_speech_drop_no_dialogue",
                ["no_dialogue_gap_seconds"] = CutStrength.NoDialogueGapSeconds(keepRatio),
            };
        }
        Log("   计划：计算素材 SHA-256（首次较慢，后续复用）…");
        Dictionary<string, object?> source = EditPlan.SourceFingerprint(Source, Path.Combine(indexDir, "plans"));
        Dictionary<string, object?> plan = EditPlan.Build(
            source, mode, level, conf, semanticSpans: semantic, versions: CutSteps.Versions(), evidence: evidence);
        string taskId = options.TaskId ?? $"DOTNET-{Guid.NewGuid():N}"[..23];
        EditPlan.WriteArtifact(indexDir, "editor", plan, taskId);
        Done(model is not null ? "初剪（模型）" : "初剪", stage);
        cancel.ThrowIfCancellationRequested();

        using AudioEvidence? audio = selected.Count > 0 ? new AudioEvidence(Source, selected, ffmpeg, cancel: cancel) : null;

        stage = Stopwatch.StartNew();
        Log("④ 边界精修器：逐词时间 + 真实多音轨 + 画面变化保守定切口…");
        var (refined, _, summary) = CutSteps.RefineBoundaries(data, semantic, (string)plan["task_seed"]!, audio, selected, Log);
        plan = EditPlan.Extend(plan, new Dictionary<string, object?>
        {
            ["refined_spans"] = refined,
            ["evidence"] = WithEvidence(plan, "boundary", summary),
        });
        EditPlan.WriteArtifact(indexDir, "boundary", plan, taskId);
        Log($"   边界：{refined.Count} 段，词证据 {summary["words"]}，主音轨活动 {summary["primary_activity"]}，其他音轨活动 {summary["secondary_activity"]}");
        Done("边界精修", stage);
        cancel.ThrowIfCancellationRequested();

        DirectorRun? director = null;
        List<Interval> reviewed = refined;
        if (EditConfig.StoryStructure(mode) && refined.Count > 0
            && PyObj.Truthy(data["analysis"]) && (data.HasSegments || data.ConfirmedNoDialogue))
        {
            stage = Stopwatch.StartNew();
            director = new DirectorRun(data, level, _api.Value.Enabled, model is not null, (string)plan["task_seed"]!, audio, selected,
                indexDir, taskId, options.Home, Log, AddLog,
                (config, cut) => VisualReview.Run(ffmpeg, data.Source.Length > 0 && File.Exists(data.Source) ? data.Source : Source, data, cut,
                    Path.Combine(indexDir, "director_visual", VisualFolder(plan, taskId)),
                    (int)(long)config["visual_max_nodes"]!, config["visual_use_vlm"] is true, (string)config["visual_vlm_tier"]!,
                    _api.Value.Enabled, m => Log("   " + m), cancel),
                mode, Source);
            reviewed = director.ReviewBeforeFinalise(refined);
            Done("导演审片", stage);
            cancel.ThrowIfCancellationRequested();
        }

        stage = Stopwatch.StartNew();
        Log("⑥ 切点定稿：长停顿、无对白遮罩、词/句/波形/帧收边…");
        using var seamModel = new SeamModel(options.Home, _api.Value, null, Log, cancel);
        var (final, cutFinal) = CutSteps.FinalizeCutPoints(data, reviewed, keepRatio, audio, selected, logs, Log,
            seamModel.SilenceTrim, seamModel.Options());
        if (director is not null)
        {
            (final, cutFinal) = director.ReviewAfterFinalise(final, cutFinal,
                spans => CutSteps.FinalizeCutPoints(data, spans, keepRatio, audio, selected, logs, Log, seamModel.SilenceTrim, seamModel.Options()));
            plan = EditPlan.Extend(plan, new Dictionary<string, object?>
            {
                ["refined_spans"] = final,
                ["director_modifications"] = director.Modifications,
                ["evidence"] = WithEvidence(plan, "director", director.Evidence()),
            });
            director.Learn(plan);
            EditPlan.WriteArtifact(indexDir, "director", plan, taskId);
            director.SaveAudit(Path.Combine(indexDir, "index.json"));
            director.RequireApproval();
        }
        if (final.Count == 0)
        {
            throw new InvalidOperationException("切点定稿后没有可交付的片段");
        }
        Log($"   定稿：{final.Count} 段，成片 {Py.FormatFixed(CutSteps.Total(final) / 60.0, 1)} 分钟（原片 {Py.FormatFixed(data.Duration / 60.0, 1)} 分钟）");
        Done("切点定稿", stage);
        cancel.ThrowIfCancellationRequested();

        stage = Stopwatch.StartNew();
        List<object?> directives = director?.TransitionDirectives ?? [];
        var (seams, kinds) = JudgeTransitions(data, indexDir, final, conf, ffmpeg, directives);
        var counts = new Dictionary<string, object?>();
        foreach (var (kind, count) in kinds)
        {
            counts[kind] = count;
        }
        plan = EditPlan.Extend(plan, new Dictionary<string, object?>
        {
            ["final_render_spans"] = final,
            ["evidence"] = WithEvidence(plan, "transition", new Dictionary<string, object?>
            {
                ["counts"] = counts,
                ["seam_count"] = (long)seams.Count,
                ["director_directed"] = (long)seams.Count(seam => seam.DirectorDirected),
            }),
        });
        string planPath = EditPlan.WriteArtifact(indexDir, "transition", plan, taskId);
        Done("转场", stage);
        return new EditOutcome(Source, indexDir, data, conf, keepRatio, level, mode, selected, semantic, refined, final, plan, planPath, cutFinal, logs, _stages.ToList())
        {
            Seams = seams,
            TaskId = taskId,
        };
    }

    /// <summary>The visual review's folder name: the plan hash (or task id) cut to 16 characters.</summary>
    private static string VisualFolder(Dictionary<string, object?> plan, string taskId)
    {
        object? sha = plan.GetValueOrDefault("plan_sha256");
        string key = PyObj.Truthy(sha) ? PyObj.Str(sha) : taskId;
        return key[..Math.Min(16, key.Length)];
    }

    /// <summary>
    /// The transition stage: judge every seam from the pictures either side, the source's shot
    /// cuts and speech nearby, mark the seams the director's visual review flagged, then let the
    /// word guard turn fades that would swallow a word back into cuts.
    /// </summary>
    private (List<Seam> Seams, List<KeyValuePair<string, long>> Kinds) JudgeTransitions(
        IndexData data, string indexDir, IReadOnlyList<Interval> spans, Dictionary<string, object?> conf, string ffmpeg,
        IEnumerable<object?> directives)
    {
        var transition = conf.GetValueOrDefault("transition") as Dictionary<string, object?> ?? new Dictionary<string, object?>();
        if (!transition.ContainsKey("audio_gap_max"))
        {
            transition = new Dictionary<string, object?>(transition) { ["audio_gap_max"] = 2.0 };
        }
        var seams = new List<Seam>();
        if (spans.Count > 1)
        {
            // data["source"], as shot_cuts_of keys its cache (the model editor reads the same file).
            string source = data.Source.Length > 0 && File.Exists(data.Source) ? data.Source : Source;
            MediaInfo media = MediaProbe.Probe(source, ffmpeg);
            List<double> shots = FrameGrabber.ShotCuts(ffmpeg, source, media, indexDir, Log, cancel);
            seams = Transitions.Judge(
                spans,
                times => FrameGrabber.Grab(ffmpeg, source, media, times, cancel: cancel),
                shots,
                data.SpeechRuns(),
                transition);
        }
        List<Interval> words = data.Words().Select(w => w.Span).ToList();
        var kinds = Transitions.Direct(seams, spans, directives, words, transition, Log);
        return (seams, kinds);
    }

    /// <summary>Renders the frozen timeline (stage ⑦) and writes its subtitles and task report (stage ⑧).</summary>
    public RenderOutcome Render(EditOutcome edit)
    {
        string ffmpeg = options.Ffmpeg ?? Ffmpeg.Find(options.Home);
        var planned = EditPlan.SpanRows(edit.Plan["final_render_spans"]);
        if (planned.Count != edit.Spans.Count)
        {
            throw new InvalidOperationException($"Q2 冻结：段数不一致（已审计划 {planned.Count} 段 / 渲染 {edit.Spans.Count} 段）");
        }
        Stopwatch stage = Stopwatch.StartNew();
        string video = Path.Combine(OutputDir, Stem + "_自动剪辑.mp4");
        Log("⑦ 渲染器：输出成片、字幕时间线和音频混合…");
        var delivery = new DeliveryReview(options.Home, ffmpeg, edit, edit.TaskId.Length > 0 ? edit.TaskId : Stem, Log, cancel);
        delivery.AuditTracks(edit.Spans);
        string renderSource = Source;
        Dictionary<string, object?> memoryConfig = DirectorMemoryConfig.Load(options.Home);
        if (PyObj.Truthy(memoryConfig.GetValueOrDefault("game_audio_enabled", false)))
        {
            try
            {
                string original = edit.Index.Source.Length > 0 && File.Exists(edit.Index.Source) ? edit.Index.Source : Source;
                string cached = GameAudio.CachePath(edit.IndexDir, original);
                if (!File.Exists(cached) || new FileInfo(cached).Length <= 0)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                    Log("   游戏轨处理：在原始音轨上压音效（混音前）…");
                    object? trackValue = memoryConfig.GetValueOrDefault("game_audio_track");
                    int track = PyObj.Truthy(trackValue) ? (int)(PyObj.Float(trackValue) ?? 1) : 1;
                    var spans = GameAudio.Suppress(original, cached, ffmpeg, track, cancel);
                    Log($"   游戏轨处理：{spans.Count} 段音效已压，人声轨未动");
                }
                else
                {
                    Log("   游戏轨处理：复用已处理源片");
                }
                renderSource = cached;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                (edit.Logs as List<string>)?.Add("   游戏轨处理跳过：" + CutSteps.Cut(ex.Message, 80));
                Log("      游戏轨处理跳过：" + CutSteps.Cut(ex.Message, 80));
                renderSource = Source;
            }
        }
        var render = (Dictionary<string, object?>)edit.Conf["render"]!;
        MediaInfo media = MediaProbe.Probe(Source, ffmpeg);
        var transition = edit.Conf.GetValueOrDefault("transition") as Dictionary<string, object?> ?? new Dictionary<string, object?>();
        bool burn = options.BurnSubs ?? PyObj.Str(_settings["burn_subs"] ?? "0") is "1" or "true" or "True";
        List<Caption>? burnCaptions = null;
        if (burn)
        {
            burnCaptions = [];
            foreach (object? item in PyObj.Items(edit.Index.Data.GetValueOrDefault("segments")))
            {
                IReadOnlyList<object?> seg = PyObj.Items(item);
                if (seg.Count >= 2 && PyObj.Float(seg[0]) is double a && PyObj.Float(seg[1]) is double b)
                {
                    burnCaptions.Add(new Caption(a, b, seg.Count > 2 && PyObj.Truthy(seg[2]) ? PyObj.Str(seg[2]) : ""));
                }
            }
        }
        RenderResult result = Renderer.Render(renderSource, edit.Spans, video, render, ffmpeg, Tracks, edit.Index.TrackKinds, media, Log, progress, cancel,
            edit.Seams, transition, edit.Index.EvidenceWordTimes(), burnCaptions, burn ? SubtitleFiles.LoadStyle(options.Home) : null);
        if (!File.Exists(result.Output) || new FileInfo(result.Output).Length <= 0)
        {
            throw new InvalidOperationException("出片流程返回成功，但没有生成有效文件：" + result.Output);
        }
        delivery.Review(result);
        Done("渲染", stage);

        // BGM goes in after the delivery review, as a track mixed under the video's sound; then the final file is reviewed again.
        bool useBgm = options.UseBgm ?? PyObj.Str(_settings["bgm"] ?? "1") is "1" or "true" or "True";
        if (useBgm)
        {
            stage = Stopwatch.StartNew();
            try
            {
                Dictionary<string, string> bgmConf = BgmAttach.LoadConf(options.Home);
                bgmConf["sections"] = "1";
                if (string.IsNullOrEmpty(bgmConf.GetValueOrDefault("seed")))
                {
                    // Without a seed of the user's, the frozen plan fixes which track is picked.
                    bgmConf["seed"] = PyObj.Str(edit.Plan.GetValueOrDefault("plan_sha256") ?? edit.Plan.GetValueOrDefault("task_seed") ?? Stem);
                }
                Log("   加 BGM：新增一条音轨并混入成片…");
                BgmResult? bgm = BgmAttach.Attach(ffmpeg, result.Output, bgmConf, line => Log("     " + line), cancel: cancel);
                if (bgm is not null)
                {
                    string track = bgm.Track.Length > 40 ? bgm.Track[^40..] : bgm.Track;
                    Log($"      BGM：{track}（{Py.FormatFixed(bgm.Start, 0)} 秒起）");
                    delivery.ReviewAfterBgm(result, bgm);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not DirectorReviewFailed)
            {
                Log("   加 BGM 跳过：" + CutSteps.Cut(ex.Message, 80));
            }
            Done("BGM", stage);
        }
        delivery.Finish();

        stage = Stopwatch.StartNew();
        string? subtitles = null;
        string? ass = null;
        int count = 0;
        try
        {
            var size = RenderCommand.OutResolution(render, edit.Index.Width > 0 ? edit.Index.Width : (int)media.Width,
                edit.Index.Height > 0 ? edit.Index.Height : (int)media.Height);
            var written = SubtitleFiles.WriteRenderSubtitles(edit.Index, result.Output, result.SequenceTimeline, options.Home, size);
            if (written is { } files)
            {
                subtitles = files.Srt;
                ass = files.Ass;
                count = files.Count;
                Log($"字幕：已生成 2 个旁挂文件（{files.Count} 条）");
            }
            else if (edit.Index.HasSegments)
            {
                Log("字幕：成片时间轴里没有可导出的台词");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log("字幕没导出（不影响成片）：" + CutSteps.Cut(ex.Message, 120));
        }
        string report = Path.Combine(OutputDir, Stem + "_自动任务.md");
        WriteReport(report, edit, result, new[] { subtitles, ass }.OfType<string>().ToList(), useBgm, delivery);
        Done("字幕与收尾", stage);
        Log($"⑧ 完成：{result.Output}（{Py.FormatFixed(result.Minutes, 1)} 分钟）");
        return new RenderOutcome(result.Output, result.Minutes, subtitles, count, report, result.Stems) { Ass = ass };
    }

    /// <summary>The kept timeline as an FCP7 XML sequence beside the video (&lt;stem&gt;_SmartCut.xml).</summary>
    public string ExportXml(EditOutcome edit)
    {
        string ffmpeg = options.Ffmpeg ?? Ffmpeg.Find(options.Home);
        MediaInfo media = MediaProbe.Probe(Source, ffmpeg);
        string path = Path.Combine(OutputDir, Stem + "_SmartCut.xml");
        var format = new FcpXml.Format(
            media.Fps > 0 ? media.Fps : 60,
            media.Width > 0 ? (int)media.Width : 1920,
            media.Height > 0 ? (int)media.Height : 1080);
        FcpXml.Write(path, Source, edit.Spans, media.Duration > 0 ? media.Duration : edit.Index.Duration,
            Math.Max(1, media.AudioStreams.Count), "SmartCut 剪辑", format);
        Log("PR 时间轴（FCP7 XML）：" + path);
        return path;
    }

    private void Analyze(string indexDir, string ffmpeg)
    {
        string indexJson = Path.Combine(indexDir, "index.json");
        bool rebuild = options.ForceReindex || !File.Exists(indexJson);
        if (!rebuild)
        {
            Freshness fresh = IndexFreshness.Check(indexJson, Source, options.Home, BackendSignature);
            rebuild = !fresh.Reusable;
            if (rebuild)
            {
                Log($"① 素材分析员：旧索引已失效（{fresh.Reason}），自动重建…");
            }
            else
            {
                Log($"① 素材分析员：已有中立索引且素材身份匹配{(fresh.Legacy ? "（旧版身份规则）" : "")}，跳过分析：{indexDir}");
                return;
            }
        }
        if (recognizer is null)
        {
            throw new InvalidOperationException("需要重新分析素材，但没有可用的语音识别引擎");
        }
        Log("① 素材分析员：语音识别、音量和画面分析…");
        ISpeechRecognizer engine = recognizer();
        try
        {
            Analyzer.Run(new AnalyzeOptions(Source, indexDir, options.Home, BackendSignature: BackendSignature, Ffmpeg: ffmpeg), engine, Log, cancel);
        }
        finally
        {
            (engine as IDisposable)?.Dispose();
        }
    }

    private IReadOnlyList<int> AllTracks(string ffmpeg)
    {
        try
        {
            int count = MediaProbe.Probe(Source, ffmpeg).AudioStreams.Count;
            return count > 0 ? Enumerable.Range(0, count).ToList() : [0];
        }
        catch (Exception ex) when (ex is MediaException or IOException)
        {
            return [0];
        }
    }

    private static Dictionary<string, object?> WithEvidence(Dictionary<string, object?> plan, string key, object? value)
    {
        var evidence = plan.GetValueOrDefault("evidence") is Dictionary<string, object?> current
            ? new Dictionary<string, object?>(current)
            : new Dictionary<string, object?>();
        evidence[key] = value;
        return evidence;
    }

    private void WriteReport(string path, EditOutcome edit, RenderResult result, IReadOnlyList<string> subtitles, bool bgm, DeliveryReview delivery)
    {
        double duration = edit.Index.Duration;
        var spans = edit.Spans;
        var lengths = spans.Select(s => s.End - s.Start).Order().ToList();
        double median = lengths.Count == 0 ? 0.0
            : lengths.Count % 2 == 1 ? lengths[lengths.Count / 2]
            : (lengths[(lengths.Count / 2) - 1] + lengths[lengths.Count / 2]) / 2.0;
        var render = (Dictionary<string, object?>)edit.Conf["render"]!;
        var sb = new StringBuilder();
        sb.Append($"# 自动任务报告：{Stem}\n\n");
        sb.Append($"- 引擎：{_engine}\n");
        sb.Append($"- 原片：{Py.FormatFixed(duration / 60.0, 1)} 分钟\n");
        sb.Append($"- 成片：{Py.FormatFixed(result.Minutes, 1)} 分钟（保留 {Py.FormatFixed(result.Minutes * 60.0 / Math.Max(1.0, duration) * 100.0, 0)}%）\n");
        sb.Append($"- 剪辑模式：{EditConfig.ModeLabel(edit.Mode)}（{edit.Mode}），保留比例 {Py.FormatFixed(edit.KeepRatio * 100.0, 0)}%\n");
        sb.Append($"- 段数：{spans.Count} / 单段中位 {Py.FormatFixed(median, 1)} 秒\n");
        sb.Append($"- 转场：{Transitions.KindsRepr(Transitions.Counts(edit.Seams))}\n- 编码：{PyObj.Str(render.GetValueOrDefault("encoder") ?? "auto")}\n");
        sb.Append($"- BGM：{(bgm ? "开（分段换曲）" : "关")}\n");
        sb.Append($"- 字幕：{subtitles.Count} 个{(subtitles.Count > 0 ? $"（{string.Join("、", subtitles.Select(f => Path.GetFileName(f)))}）" : "")}\n");
        Dictionary<string, object?> qc = delivery.Qc;
        string qcText = qc.GetValueOrDefault("status") as string == "disabled" ? "未启用" : qc.GetValueOrDefault("passed") is true ? "通过" : "未通过";
        string qcScore = PyObj.Float(qc.GetValueOrDefault("score")) is double qcValue ? $"（{Py.FormatFixed(qcValue, 1)} 分）" : "";
        sb.Append($"- 实际成片复审：{qcText}{qcScore}\n");
        var review = edit.Index.Data.GetValueOrDefault("director_multimodal_audit") as Dictionary<string, object?> ?? [];
        var debrief = review.GetValueOrDefault("debrief") as Dictionary<string, object?> ?? [];
        long Int(Dictionary<string, object?> map, string key) => (long)(PyObj.Float(map.GetValueOrDefault(key)) ?? 0);
        if (debrief.Count > 0)
        {
            sb.Append($"- 导演复盘：发现 {Int(debrief, "issues_discovered")} / 已解决 {Int(debrief, "issues_resolved")} / 剩余 {Int(debrief, "remaining_serious")}\n");
            sb.Append($"- 学习结果：候选 {PyObj.Items(review.GetValueOrDefault("learning_candidate_ids")).Count} 条 / 奖励 {Int(delivery.Learning, "rewarded")} 条 / 负反馈 {Int(delivery.Learning, "penalized")} 条\n");
        }
        sb.Append($"- 剪辑计划：{edit.PlanPath}\n");
        sb.Append($"- 总耗时：{Py.FormatFixed(_clock.Elapsed.TotalSeconds, 0)} 秒\n\n## 阶段耗时\n");
        foreach (var (name, seconds) in _stages)
        {
            sb.Append($"- {name}：{Py.FormatFixed(seconds, 1)} 秒\n");
        }
        if (debrief.Count > 0)
        {
            sb.Append("\n## 导演教导与学习\n");
            foreach (Dictionary<string, object?> lesson in PyObj.Items(debrief.GetValueOrDefault("lessons")).OfType<Dictionary<string, object?>>())
            {
                string result2 = PyObj.Str(lesson.GetValueOrDefault("result") ?? "");
                string label = result2 switch
                {
                    "candidate" => "候选经验（等待成片/后续任务强化）",
                    "validated" => "已验证经验",
                    "task_only" => "仅当前任务",
                    "" => "未知",
                    _ => result2,
                };
                string role = PyObj.Truthy(lesson.GetValueOrDefault("role")) ? PyObj.Str(lesson["role"]) : "导演";
                sb.Append($"- {role}：{PyObj.Str(lesson.GetValueOrDefault("rule") ?? "")}；{label}；证据：{PyObj.Str(lesson.GetValueOrDefault("evidence") ?? "")}\n");
            }
            sb.Append($"\n{PyObj.Str(debrief.GetValueOrDefault("promotion_policy") ?? "")}\n");
        }
        sb.Append("\n## 决策日志\n```\n");
        sb.Append(string.Join("\n", edit.Logs.TakeLast(60)));
        sb.Append("\n```\n");
        File.WriteAllText(path, sb.ToString().Replace("\n", "\r\n"), new UTF8Encoding(false));
    }
}
