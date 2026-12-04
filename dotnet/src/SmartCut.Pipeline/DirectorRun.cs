using System.Text;
using System.Text.Json;
using SmartCut.Analyze;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Core.Settings;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>Thrown when director_strict is on and the director does not approve the cut.</summary>
public sealed class DirectorReviewFailed(string message) : Exception(message);

/// <summary>
/// autopilot's director stage (gameplay mode with a complete index), text and audio: review the
/// cut as a story and rebuild or locally repair it, relisten to every cut edge on every selected
/// track and move the cuts the audio rejects, keep going while text and audio still change the
/// timeline, then — after cut-point finalisation — review the frozen timeline until text and
/// audio agree on one revision, look at the key pictures of the final cut, and combine the
/// evidence into a verdict. Hard picture jumps become directives for the transition stage.
/// </summary>
public sealed class DirectorRun
{
    private readonly int ReworkRounds;
    private readonly bool _audioRequired;

    private readonly IndexData _index;
    private readonly Dictionary<string, object?> _data;
    private readonly string _level;
    private readonly bool _api;
    private readonly bool _modelEditor;
    private readonly string _taskSeed;
    private readonly AudioEvidence? _audio;
    private readonly IReadOnlyList<int> _selected;
    private readonly Action<string> _log;
    private readonly Action<string> _addLog;
    private readonly string _home;
    private readonly bool _textApplicable;
    private readonly AudioDirector _audioDirector;
    private Dictionary<string, object?> _audit = new() { ["status"] = "skipped", ["reason"] = "mode_or_index_not_eligible" };
    private Dictionary<string, object?> _multimodal = new() { ["status"] = "skipped", ["reason"] = "mode_or_index_not_eligible" };
    private Dictionary<string, object?> _textReport = [];
    private List<Dictionary<string, object?>> _windows = [];
    private List<Dictionary<string, object?>> _audioReports = [];
    private string? _audioError;
    private int _audioRoundsUsed;
    private long _progressTotal;
    private string _revision = "";
    private bool _stable;
    private readonly Func<Dictionary<string, object?>, IReadOnlyList<Interval>, Dictionary<string, object?>>? _visualReview;
    private Dictionary<string, object?>? _visualReport;

    public DirectorRun(IndexData data, string level, bool apiEnabled, bool modelEditor, string taskSeed, AudioEvidence? audio,
        IReadOnlyList<int> selected, string indexDir, string taskId, string home, Action<string> log, Action<string> addLog,
        Func<Dictionary<string, object?>, IReadOnlyList<Interval>, Dictionary<string, object?>>? visualReview = null)
    {
        _visualReview = visualReview;
        Config = DirectorMemoryConfig.Load(home);
        ReworkRounds = (int)(long)Config["director_text_rework_rounds"]!;
        _audioRequired = Config["audio_review_enabled"] is true;
        _index = data;
        _data = data.Data;
        _level = level;
        _api = apiEnabled;
        _modelEditor = modelEditor;
        _taskSeed = taskSeed;
        _audio = audio;
        _selected = selected;
        _log = log;
        _addLog = addLog;
        _home = home;
        _textApplicable = !data.ConfirmedNoDialogue;
        string ledgerPath = Path.Combine(indexDir, "director_issues", taskId + ".json");
        _audioDirector = new AudioDirector(data, selected,
            (track, start, end) => audio is null ? [] : audio.ReviewSamples(track, start, end),
            new DirectorIssueLedger(), log, taskId,
            snapshot =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ledgerPath)!);
                string temp = ledgerPath + ".tmp";
                File.WriteAllText(temp, PyJson.DumpsIndented(snapshot, 2), new UTF8Encoding(false));
                File.Move(temp, ledgerPath, overwrite: true);
            },
            enabled: audio is not null && _audioRequired,
            reworkRounds: (int)(long)Config["director_audio_rework_rounds"]!,
            maxWindows: (int)(long)Config["director_max_review_windows"]!);
    }

    /// <summary>What the director changed, in the plan's director_modifications form.</summary>
    public List<object?> Modifications { get; } = [];

    /// <summary>conf/director_memory.json as memory_config.load_config reads it.</summary>
    public Dictionary<string, object?> Config { get; }

    /// <summary>The visual review's transition directives (choose_safe_transition at hard picture jumps).</summary>
    public List<object?> TransitionDirectives { get; private set; } = [];

    private double? Target => PyObj.Float(_audit.GetValueOrDefault("target_seconds"));

    private static Dictionary<string, object?> NoTextReport() => new()
    {
        ["score"] = 100.0, ["passed"] = true, ["issues"] = new List<object?>(), ["status"] = "not_applicable", ["reason"] = "confirmed_no_dialogue",
    };

    private Dictionary<string, object?> Review(IReadOnlyList<Interval> spans) => DirectorCritic.Review(_data, spans, _api, null, Target, _level);

    private List<Interval> Refine(IReadOnlyList<Interval> spans) => CutSteps.RefineBoundaries(_index, spans, _taskSeed, _audio, _selected, _log).Spans;

    /// <summary>review_text_progress: observe the text issues and log the progress.</summary>
    private void TextProgress(Dictionary<string, object?> report, List<Interval> spans)
    {
        _audioDirector.ObserveTextIssues(report, spans);
        _audioDirector.ReportIssues(_audioDirector.Rounds, "剧情复检；已通过位置不重复派工");
    }

    private (List<Interval> Spans, Dictionary<string, object?> Report, Dictionary<string, object?> Changes, List<object?> History) Rework(
        IReadOnlyList<Interval> spans, Dictionary<string, object?> report) =>
        TextRework.Direct(_data, spans, report, _api, _level, Target, _index.Fps, _index.Limit, ReworkRounds, TextProgress);

    private void AddHistory(IEnumerable<object?> rows)
    {
        if (_audit.GetValueOrDefault("history") is not List<object?> history)
        {
            history = [];
            _audit["history"] = history;
        }
        history.AddRange(rows);
    }

    private void Modified(object round, Dictionary<string, object?> changes)
    {
        var row = new Dictionary<string, object?> { ["source"] = "text_director", ["round"] = round };
        foreach (var (key, value) in changes)
        {
            row[key] = value;
        }
        Modifications.Add(row);
    }

    private static int Count(Dictionary<string, object?> changes, string key) => PyObj.Items(changes.GetValueOrDefault(key)).Count;

    private List<Interval> ListenAndRepair(List<Interval> spans)
    {
        AudioDirector.ReworkResult result = _audioDirector.DirectAudioRework(spans, _progressTotal);
        _windows = result.Windows;
        _audioReports = result.Reports;
        _audioError = result.Error;
        _audioRoundsUsed += result.RoundsUsed;
        Modifications.AddRange(result.Modifications);
        _progressTotal = result.ProgressTotal;
        return result.Spans;
    }

    /// <summary>Everything before finalisation; returns the timeline to finalise.</summary>
    public List<Interval> ReviewBeforeFinalise(IReadOnlyList<Interval> input)
    {
        _log("⑤ 导演：按剧情审稿，并同步复听真实音频、检查关键画面…");
        List<Interval> spans = input.ToList();
        List<Interval> inputSpans = spans.ToList();
        if (_textApplicable)
        {
            if (_modelEditor)
            {
                // The model editor already chose what the video keeps: the director only fixes local problems with evidence.
                double target = Py.Sum(spans.Select(s => s.End - s.Start));
                Dictionary<string, object?> initial = DirectorCritic.Review(_data, spans, _api, null, target, _level);
                _audit = new Dictionary<string, object?>
                {
                    ["status"] = initial["passed"] is true ? "passed" : "needs_rework",
                    ["initial"] = initial, ["final"] = initial, ["history"] = new List<object?>(),
                    ["target_seconds"] = target, ["model_timeline_preserved"] = true,
                };
                _log("   文字审稿：保留模型初剪，只处理有证据的局部问题");
            }
            else
            {
                (spans, _audit) = DirectorCritic.ReviewAndRebuild(_data, spans, _api, _level, null, ReworkRounds, _addLog);
            }
        }
        else
        {
            Dictionary<string, object?> report = NoTextReport();
            _audit = new Dictionary<string, object?>
            {
                ["status"] = "not_applicable", ["initial"] = report, ["final"] = report, ["history"] = new List<object?>(),
            };
            _log("   文字审稿：分析已确认无对白，本任务改由真实声音和画面主审");
        }
        foreach (Dictionary<string, object?> item in PyObj.Items(_audit.GetValueOrDefault("history")).OfType<Dictionary<string, object?>>())
        {
            if (PyObj.Truthy(item.GetValueOrDefault("round")) && item.GetValueOrDefault("accepted") is true)
            {
                Modified(item["round"]!, item.GetValueOrDefault("changes") as Dictionary<string, object?> ?? new Dictionary<string, object?>());
            }
        }
        _textReport = (_audit.GetValueOrDefault("final") ?? _audit.GetValueOrDefault("initial")) as Dictionary<string, object?> ?? new Dictionary<string, object?>();
        _audioDirector.ObserveTextIssues(_audit.GetValueOrDefault("initial") as Dictionary<string, object?>, _textApplicable ? inputSpans : spans);
        _audioDirector.ObserveTextIssues(_textReport, spans);
        _progressTotal = (long)_audioDirector.ReportIssues(_audioDirector.Rounds, "检查剧情和断句")["total"]!;

        // Sentences the director brought back or dropped make new cuts: boundary refinement handles them again.
        spans = Refine(spans);
        if (_textApplicable)
        {
            _textReport = Review(spans);
            _audit["final"] = _textReport;
            var (repaired, repairedReport, changes, history) = Rework(spans, _textReport);
            if (!repaired.SequenceEqual(spans))
            {
                spans = repaired;
                Modified("local", changes);
                _textReport = repairedReport;
                _audit["final"] = _textReport;
                AddHistory(history);
                _addLog($"导演局部执导：补回 {Count(changes, "added")} 句、删除 {Count(changes, "dropped")} 句并重新检查边界");
                spans = Refine(spans);
                _textReport = Review(spans);
                _audit["final"] = _textReport;
                TextProgress(_textReport, spans);
            }
        }
        spans = ListenAndRepair(spans);

        // Audio expansion can bring another sentence back into the kept envelope: re-read, and relisten after text changes.
        for (int cycle = 2; cycle <= 3 && _textApplicable; cycle++)
        {
            var (next, nextReport, nextChanges, nextHistory) = Rework(spans, Review(spans));
            _textReport = nextReport;
            _audit["final"] = _textReport;
            AddHistory(nextHistory);
            if (next.SequenceEqual(spans))
            {
                break;
            }
            spans = next;
            Modified($"auto-{cycle}", nextChanges);
            TextProgress(_textReport, spans);
            _addLog($"导演自动继续返工：补回 {Count(nextChanges, "added")} 句、删除 {Count(nextChanges, "dropped")} 句并重新复听");
            spans = ListenAndRepair(Refine(spans));
        }
        return spans;
    }

    /// <summary>
    /// After finalisation: text, then audio, on the same frozen revision; any change goes back
    /// through boundary refinement and finalisation, at most three times and never twice the
    /// same revision. Then the combined verdict and the approval gate.
    /// </summary>
    public (List<Interval> Spans, Dictionary<string, object?> CutFinal) ReviewAfterFinalise(
        List<Interval> spans, Dictionary<string, object?> cutFinal,
        Func<IReadOnlyList<Interval>, (List<Interval> Spans, Dictionary<string, object?> CutFinal)> finalize)
    {
        var seen = new List<string>();
        for (int cycle = 1; cycle <= 3; cycle++)
        {
            string revision = SpanGuards.TimelineRevision(spans);
            if (seen.Contains(revision))
            {
                _audioError ??= "最终视听返工出现重复时间轴 revision，停止振荡";
                break;
            }
            seen.Add(revision);
            if (_textApplicable)
            {
                var (repaired, report, changes, history) = Rework(spans, Review(spans));
                AddHistory(history);
                _textReport = report;
                if (!repaired.SequenceEqual(spans))
                {
                    Modified($"final-{cycle}", changes);
                    (spans, cutFinal) = finalize(Refine(repaired));
                    continue;
                }
            }
            else
            {
                _textReport = NoTextReport();
            }
            _textReport = new Dictionary<string, object?>(_textReport) { ["timeline_revision"] = revision };
            _audit["final"] = _textReport;
            List<Interval> afterAudio = ListenAndRepair(spans);
            if (SpanGuards.TimelineRevision(afterAudio) != revision)
            {
                (spans, cutFinal) = finalize(Refine(afterAudio));
                continue;
            }
            _audioReports = SmartCut.Core.Editing.AudioRework.SettleAudioReports(_audioReports, _audioRoundsUsed, _audioDirector.Attempts);
            foreach (Dictionary<string, object?> report in _audioReports)
            {
                report["timeline_revision"] = revision;
            }
            _stable = true;
            break;
        }
        _revision = SpanGuards.TimelineRevision(spans);
        if (!_stable)
        {
            _log("   导演：停止重复改切口，对当前定稿做同版复检并保留真实待办");
            _textReport = new Dictionary<string, object?>(_textApplicable ? Review(spans) : NoTextReport()) { ["timeline_revision"] = _revision };
            _audit["final"] = _textReport;
            try
            {
                (_windows, _audioReports) = _audioDirector.AudioReview(spans);
                _audioReports = SmartCut.Core.Editing.AudioRework.SettleAudioReports(_audioReports, _audioRoundsUsed, _audioDirector.Attempts);
                foreach (Dictionary<string, object?> report in _audioReports)
                {
                    report["timeline_revision"] = _revision;
                }
                _audioError = null;
                _stable = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _audioError = $"{ex.GetType().Name}: {(ex.Message.Length > 180 ? ex.Message[..180] : ex.Message)}";
                _audioReports = [];
            }
        }
        _audioDirector.ObserveTextIssues(_textReport, spans);
        _audioDirector.ObserveAudioIssues(_audioReports, spans, _audioError is null);
        _audit["status"] = _textReport.GetValueOrDefault("passed") is true ? "passed" : "needs_rework";
        cutFinal = new Dictionary<string, object?>(cutFinal)
        {
            ["finalized"] = true,
            ["timeline_revision"] = _revision,
            ["timeline_stable"] = _stable,
            ["seen_revisions"] = seen.Order(StringComparer.Ordinal).Select(r => (object?)r).ToList(),
            ["segments"] = (long)spans.Count,
            ["duration"] = Py.Round(Py.Sum(spans.Select(s => s.End - s.Start)), 6),
        };
        Combine(cutFinal, spans);
        return (spans, cutFinal);
    }

    private void Combine(Dictionary<string, object?> cutFinal, List<Interval> spans)
    {
        bool audioRequired = _audioRequired;
        bool visualEnabled = _visualReview is not null && Config["visual_review_enabled"] is true;
        string? visualError = null;
        Dictionary<string, object?>? visual = null;
        if (visualEnabled)
        {
            try
            {
                visual = _visualReview!(Config, spans);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                visualError = $"{ex.GetType().Name}: {(ex.Message.Length > 180 ? ex.Message[..180] : ex.Message)}";
                _log("   导演视觉证据失败：" + visualError);
            }
        }
        (_visualReport, TransitionDirectives) = SmartCut.Core.Editing.AudioRework.PrepareVisualReport(visual);
        if (_visualReport is not null)
        {
            _visualReport["timeline_revision"] = _revision;
        }
        _multimodal = DirectorMultimodal.CombineReview(_textReport, _audioReports, _visualReport, audioRequired, requireVisual: visualEnabled,
            textApplicable: _textApplicable, expectedAudioWindows: _windows, expectedTimelineRevision: _revision);
        bool passed = _multimodal["passed"] is true;
        _multimodal["status"] = passed ? "passed" : "needs_rework";
        _multimodal["review_windows"] = _windows.Select(w => (object?)w).ToList();
        _multimodal["audio_error"] = _audioError;
        _multimodal["visual_error"] = visualError;
        _multimodal["boundary_closure"] = cutFinal.GetValueOrDefault("boundary_closure");
        _multimodal["timeline_revision"] = _revision;
        _multimodal["timeline_frozen"] = _stable;
        _multimodal["long_term_context"] = new List<object?>();
        _multimodal["transition_directives"] = TransitionDirectives;
        _audioDirector.ObserveIssues("visual", DirectorMultimodal.VisualFindings(_visualReport), spans, complete: visualError is null);
        List<Dictionary<string, object?>> gate = PyObj.Items(_multimodal["findings"]).OfType<Dictionary<string, object?>>()
            .Where(row => row.GetValueOrDefault("modality") as string == "container"
                          || row.GetValueOrDefault("type") as string is "text_evidence_missing" or "audio_evidence_missing"
                              or "audio_boundary_coverage_incomplete" or "visual_evidence_missing").ToList();
        _audioDirector.ObserveIssues("review_gate", gate, _audioDirector.ReviewSpans);
        _audioDirector.ReportIssues(_audioDirector.Rounds, "多模态复审" + (passed ? "通过" : "未通过"), force: true);
        _multimodal["issue_ledger"] = _audioDirector.Ledger.Snapshot();
        var scores = (Dictionary<string, object?>)_multimodal["scores"]!;
        _log(passed
            ? $"   多模态导演：通过 {Py.FormatFixed((double)scores["final"]!, 1)} 分（文字 {Py.FormatFixed((double)scores["text"]!, 1)} / 听觉 {Py.FormatFixed((double)scores["audio"]!, 1)}）"
            : $"   多模态导演：仍有 {_multimodal["veto_count"]} 个否决、{_multimodal["major_issues"]} 个重大问题，已记录局部返工单");
        foreach (Dictionary<string, object?> row in PyObj.Items(_multimodal["findings"]).OfType<Dictionary<string, object?>>())
        {
            Modifications.Add(new Dictionary<string, object?>
            {
                ["source"] = "multimodal_director", ["finding_id"] = row.GetValueOrDefault("id"), ["type"] = row.GetValueOrDefault("type"),
                ["action"] = row.GetValueOrDefault("action"), ["interval"] = row.GetValueOrDefault("suggested_interval"),
            });
        }
    }

    /// <summary>The plan's evidence.director.</summary>
    public Dictionary<string, object?> Evidence() => new()
    {
        ["text_score"] = _textReport.GetValueOrDefault("score"),
        ["multimodal_score"] = (_multimodal.GetValueOrDefault("scores") as Dictionary<string, object?>)?.GetValueOrDefault("final"),
        ["passed"] = _multimodal.GetValueOrDefault("passed") is true,
        ["audio_reports"] = (long)_audioReports.Count,
        ["visual_nodes"] = _visualReport?.GetValueOrDefault("node_count") ?? 0L,
        ["auto_learning_eligible"] = _multimodal.GetValueOrDefault("auto_learning_eligible"),
        ["timeline_revision"] = _revision,
        ["timeline_frozen"] = _stable,
    };

    /// <summary>Writes director_audit and director_multimodal_audit into index.json, as autopilot does; a failure is only logged.</summary>
    public void SaveAudit(string indexJson)
    {
        try
        {
            Dictionary<string, object?> saved;
            using (JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(indexJson)))
            {
                saved = PyObj.FromJson(doc.RootElement) as Dictionary<string, object?> ?? throw new InvalidDataException("索引不是 JSON 对象");
            }
            saved["director_audit"] = _audit;
            saved["director_multimodal_audit"] = _multimodal;
            Analyzer.WriteIndex(indexJson, saved);
            _data["director_audit"] = _audit;
            _data["director_multimodal_audit"] = _multimodal;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            _log("   导演审片报告未写回索引：" + (ex.Message.Length > 60 ? ex.Message[..60] : ex.Message));
        }
    }

    /// <summary>
    /// require_director_approval: by default a cut the director did not approve still renders,
    /// with the problems left in the ledger; director_strict (settings or SMARTCUT_DIRECTOR_STRICT) stops it.
    /// </summary>
    public void RequireApproval()
    {
        if (_multimodal.GetValueOrDefault("passed") is true && _stable)
        {
            return;
        }
        var scores = _multimodal.GetValueOrDefault("scores") as Dictionary<string, object?>;
        string detail = _multimodal.GetValueOrDefault("passed") is not true
            ? $"总分 {Py.FormatFixed(PyObj.Float(scores?.GetValueOrDefault("final")) ?? 0.0, 1)}，否决 {_multimodal.GetValueOrDefault("veto_count") ?? 0L}，重大问题 {_multimodal.GetValueOrDefault("major_issues") ?? 0L}"
            : "导演审批缺少冻结时间轴 revision";
        if (Strict())
        {
            throw new DirectorReviewFailed($"多模态导演未通过（{detail}），已停止出片并保留返工单");
        }
        _log($"   导演未通过（{detail}）：按降级继续出片，问题留在返工台账");
    }

    private bool Strict()
    {
        string? env = Environment.GetEnvironmentVariable("SMARTCUT_DIRECTOR_STRICT");
        if (env is not null)
        {
            return env.Trim().ToLowerInvariant() is "1" or "true" or "yes";
        }
        object? value = AppSettings.Load(_home)["director_strict"];
        return (value is null ? "0" : PyObj.Str(value)).Trim().ToLowerInvariant() is "1" or "true" or "yes";
    }
}
