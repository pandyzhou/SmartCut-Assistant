using System.Text.Json;
using SmartCut.Analyze;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>
/// autopilot's director stage, the text part (gameplay mode with a complete index): review
/// the cut as a story, rebuild it from the feedback (or, after the model editor, only fix
/// local problems), hand the new cuts back to boundary refinement, carry out the remaining
/// sentence instructions one by one, and after cut-point finalisation review the frozen
/// timeline again until it stops changing. The audio and visual reviews, the issue ledger and
/// the long-term memory are later steps of the migration.
/// </summary>
public sealed class DirectorRun(
    IndexData data, string level, bool apiEnabled, bool modelEditor, string taskSeed, AudioEvidence? audio, IReadOnlyList<int> selected,
    Action<string> log, Action<string> addLog)
{
    /// <summary>director_text_rework_rounds (conf\director_memory.json default).</summary>
    private const int ReworkRounds = 10;

    private readonly Dictionary<string, object?> _data = data.Data;
    private readonly bool _textApplicable = !data.ConfirmedNoDialogue;
    private Dictionary<string, object?> _audit = new() { ["status"] = "skipped", ["reason"] = "mode_or_index_not_eligible" };
    private Dictionary<string, object?> _textReport = new();
    private string _revision = "";
    private bool _stable;
    private readonly List<string> _seenRevisions = [];

    /// <summary>What the director changed, in the plan's director_modifications form.</summary>
    public List<object?> Modifications { get; } = [];

    private double? Target => PyObj.Float(_audit.GetValueOrDefault("target_seconds"));

    private static Dictionary<string, object?> NoTextReport() => new()
    {
        ["score"] = 100.0,
        ["passed"] = true,
        ["issues"] = new List<object?>(),
        ["status"] = "not_applicable",
        ["reason"] = "confirmed_no_dialogue",
    };

    private Dictionary<string, object?> Review(IReadOnlyList<Interval> spans) =>
        DirectorCritic.Review(_data, spans, apiEnabled, null, Target, level);

    private List<Interval> Refine(IReadOnlyList<Interval> spans) =>
        CutSteps.RefineBoundaries(data, spans, taskSeed, audio, selected, log).Spans;

    private (List<Interval> Spans, Dictionary<string, object?> Report, Dictionary<string, object?> Changes, List<object?> History) Rework(
        IReadOnlyList<Interval> spans, Dictionary<string, object?> report) =>
        TextRework.Direct(_data, spans, report, apiEnabled, level, Target, data.Fps, data.Limit, ReworkRounds);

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

    /// <summary>The text review before finalisation; returns the timeline to finalise.</summary>
    public List<Interval> ReviewText(IReadOnlyList<Interval> input)
    {
        log("⑤ 导演：按剧情审稿（听觉和画面复审还在迁移，这一版只审文字）…");
        List<Interval> spans = input.ToList();
        if (_textApplicable)
        {
            if (modelEditor)
            {
                // The model editor already chose what the video keeps: the director only fixes local problems with evidence.
                double target = Py.Sum(spans.Select(s => s.End - s.Start));
                Dictionary<string, object?> initial = DirectorCritic.Review(_data, spans, apiEnabled, null, target, level);
                _audit = new Dictionary<string, object?>
                {
                    ["status"] = initial["passed"] is true ? "passed" : "needs_rework",
                    ["initial"] = initial,
                    ["final"] = initial,
                    ["history"] = new List<object?>(),
                    ["target_seconds"] = target,
                    ["model_timeline_preserved"] = true,
                };
                log("   文字审稿：保留模型初剪，只处理有证据的局部问题");
            }
            else
            {
                (spans, _audit) = DirectorCritic.ReviewAndRebuild(_data, spans, apiEnabled, level, null, ReworkRounds, addLog);
            }
        }
        else
        {
            Dictionary<string, object?> report = NoTextReport();
            _audit = new Dictionary<string, object?>
            {
                ["status"] = "not_applicable", ["initial"] = report, ["final"] = report, ["history"] = new List<object?>(),
            };
            log("   文字审稿：分析已确认无对白，本任务改由真实声音和画面主审");
        }
        foreach (Dictionary<string, object?> item in PyObj.Items(_audit.GetValueOrDefault("history")).OfType<Dictionary<string, object?>>())
        {
            if (PyObj.Truthy(item.GetValueOrDefault("round")) && item.GetValueOrDefault("accepted") is true)
            {
                Modified(item["round"]!, item.GetValueOrDefault("changes") as Dictionary<string, object?> ?? new Dictionary<string, object?>());
            }
        }
        _textReport = (_audit.GetValueOrDefault("final") ?? _audit.GetValueOrDefault("initial")) as Dictionary<string, object?> ?? new Dictionary<string, object?>();

        // Sentences the director brought back or dropped make new cuts: boundary refinement handles them again.
        spans = Refine(spans);
        if (!_textApplicable)
        {
            return spans;
        }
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
            addLog($"导演局部执导：补回 {Count(changes, "added")} 句、删除 {Count(changes, "dropped")} 句并重新检查边界");
            spans = Refine(spans);
            _textReport = Review(spans);
            _audit["final"] = _textReport;
        }
        return spans;
    }

    /// <summary>
    /// After finalisation: review the frozen timeline, carry out what is left and finalise again,
    /// at most three times and never twice the same revision; then stamp the report with it.
    /// </summary>
    public (List<Interval> Spans, Dictionary<string, object?> CutFinal) FinalReview(
        List<Interval> spans, Dictionary<string, object?> cutFinal,
        Func<IReadOnlyList<Interval>, (List<Interval> Spans, Dictionary<string, object?> CutFinal)> finalize)
    {
        for (int cycle = 1; cycle <= 3; cycle++)
        {
            string revision = SpanGuards.TimelineRevision(spans);
            if (_seenRevisions.Contains(revision))
            {
                break;
            }
            _seenRevisions.Add(revision);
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
            _stable = true;
            break;
        }
        _revision = SpanGuards.TimelineRevision(spans);
        if (!_stable)
        {
            log("   导演：停止重复改切口，对当前定稿做同版复检并保留真实待办");
            _textReport = new Dictionary<string, object?>(_textApplicable ? Review(spans) : NoTextReport()) { ["timeline_revision"] = _revision };
            _audit["final"] = _textReport;
            _stable = true;
        }
        _audit["status"] = _textReport.GetValueOrDefault("passed") is true ? "passed" : "needs_rework";
        cutFinal = new Dictionary<string, object?>(cutFinal)
        {
            ["finalized"] = true,
            ["timeline_revision"] = _revision,
            ["timeline_stable"] = _stable,
            ["seen_revisions"] = _seenRevisions.Order(StringComparer.Ordinal).Select(r => (object?)r).ToList(),
            ["segments"] = (long)spans.Count,
            ["duration"] = Py.Round(Py.Sum(spans.Select(s => s.End - s.Start)), 6),
        };
        bool passed = _textReport.GetValueOrDefault("passed") is true;
        log(passed
            ? $"   文字导演：通过 {Py.FormatFixed(DirectorCritic.Num(_textReport, "score"), 1)} 分"
            : $"   文字导演：{Py.FormatFixed(DirectorCritic.Num(_textReport, "score"), 1)} 分，仍有 {DirectorCritic.Issues(_textReport).Count(i => DirectorCritic.Str(i, "severity") is "critical" or "major")} 个待办，已记录在索引的 director_audit");
        return (spans, cutFinal);
    }

    /// <summary>The plan's evidence.director: what can be said with the text review alone.</summary>
    public Dictionary<string, object?> Evidence() => new()
    {
        ["text_score"] = _textReport.GetValueOrDefault("score"),
        ["multimodal_score"] = null,
        ["passed"] = _textReport.GetValueOrDefault("passed") is true,
        ["audio_reports"] = 0L,
        ["visual_nodes"] = 0L,
        ["auto_learning_eligible"] = false,
        ["timeline_revision"] = _revision,
        ["timeline_frozen"] = _stable,
        ["scope"] = "text_only",
    };

    /// <summary>Writes the review into index.json's director_audit, as autopilot does; a failure is only logged.</summary>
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
            Analyzer.WriteIndex(indexJson, saved);
            data.Data["director_audit"] = _audit;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            log("   导演审片报告未写回索引：" + (ex.Message.Length > 60 ? ex.Message[..60] : ex.Message));
        }
    }
}
