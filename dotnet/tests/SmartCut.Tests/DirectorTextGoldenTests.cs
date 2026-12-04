using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Tests;

/// <summary>
/// The text director against Python (tools/golden/g_director_text.py): stage labels, budget,
/// chapter story chain, sentence scores, director_critic's review / rebuild / review_and_rebuild
/// and autopilot's apply_text_findings / direct_text_rework, all compared as canonical JSON.
/// </summary>
public class DirectorTextGoldenTests
{
    private static IEnumerable<JsonElement> Cases() => GoldenData.Cases("director_text");

    private static string Canon(object? value) => PyJson.DumpsCanonical(value);

    private static object? Spans(IEnumerable<Interval> spans) =>
        spans.Select(s => (object?)new List<object?> { s.Start, s.End }).ToList();

    private static double? Target(JsonElement e) => e.ValueKind == JsonValueKind.Number ? GoldenData.Number(e) : null;

    private static void Same(Mismatches bad, string label, JsonElement want, object? got)
    {
        string w = Canon(GoldenData.ToObject(want)), g = Canon(got);
        bad.Check(w == g, () => $"{label}\n{GoldenData.FirstDifference(w, g)}");
    }

    private static object? Ints(IEnumerable<int> values) => values.Select(v => (object?)(long)v).ToList();

    [Fact]
    public void StructureRulesMatchPython()
    {
        var bad = new Mismatches("director_text/structure");
        foreach (JsonElement c in Cases())
        {
            var data = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("data"))!;
            bool api = c.GetProperty("api").GetBoolean();
            string label = $"seed={c.GetProperty("seed")}";
            Same(bad, label + " label_sentences", c.GetProperty("labels"), StoryStages.LabelSentences(data).Select(x => (object?)x).ToList());
            Same(bad, label + " classify_stages", c.GetProperty("stages"), DirectorCritic.ClassifyStages(data).Select(x => (object?)x).ToList());
            foreach (string level in new[] { "light", "medium", "heavy" })
            {
                double budget = StoryStages.SuggestBudget(data, level);
                bad.Check(GoldenData.Same(budget, GoldenData.Num(c.GetProperty("budget"), level)),
                    () => $"{label} suggest_budget({level}) 应为 {c.GetProperty("budget").GetProperty(level)}，C# 得到 {Py.Repr(budget)}");
                Same(bad, $"{label} story_chain({level})", c.GetProperty("spine").GetProperty(level), Ints(StoryStages.StoryChain(data, level, api)));
                double target = DirectorCritic.TargetForLevel(data, level);
                bad.Check(GoldenData.Same(target, GoldenData.Num(c.GetProperty("targets"), level)),
                    () => $"{label} target_for_level({level}) 应为 {c.GetProperty("targets").GetProperty(level)}，C# 得到 {Py.Repr(target)}");
            }
            Same(bad, label + " scores_of", c.GetProperty("scores"), StoryStages.ScoresOf(data, api).Select(x => (object?)x).ToList());
            Same(bad, label + " critic _scores_of", c.GetProperty("critic_scores"), DirectorCritic.ScoresOf(data, api).Select(x => (object?)x).ToList());
        }
        bad.AssertNone();
    }

    [Fact]
    public void ReviewMatchesPython()
    {
        var bad = new Mismatches("director_text/review");
        foreach (JsonElement c in Cases())
        {
            var data = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("data"))!;
            bool api = c.GetProperty("api").GetBoolean();
            string level = GoldenData.Str(c, "level");
            foreach (JsonElement r in c.GetProperty("reviews").EnumerateArray())
            {
                List<Interval> spans = GoldenData.Spans(r.GetProperty("spans"));
                string label = $"seed={c.GetProperty("seed")} {spans.Count} 段";
                List<bool> mask = DirectorCritic.MaskFromSpans(data, spans);
                Same(bad, label + " mask", r.GetProperty("mask"), mask.Select(m => (object?)m).ToList());
                Same(bad, label + " spans_from_mask", r.GetProperty("back"), Spans(DirectorCritic.SpansFromMask(data, mask)));
                Same(bad, label + " review", r.GetProperty("report"), DirectorCritic.Review(data, spans, api, null, Target(r.GetProperty("target")), level));
            }
        }
        bad.AssertNone();
    }

    [Fact]
    public void RebuildMatchesPython()
    {
        var bad = new Mismatches("director_text/rebuild");
        foreach (JsonElement c in Cases())
        {
            var data = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("data"))!;
            bool api = c.GetProperty("api").GetBoolean();
            string level = GoldenData.Str(c, "level");
            foreach (JsonElement r in c.GetProperty("rebuilds").EnumerateArray())
            {
                List<Interval> spans = GoldenData.Spans(r.GetProperty("spans"));
                string label = $"seed={c.GetProperty("seed")} {spans.Count} 段";
                var logs = new List<string>();
                // max_rounds was drawn at random; history only grows to it, so try both values the script picks from.
                (List<Interval> Spans, Dictionary<string, object?> Result)? match = null;
                foreach (int maxRounds in new[] { 2, 10 })
                {
                    logs.Clear();
                    var attempt = DirectorCritic.ReviewAndRebuild(data, spans, api, level, null, maxRounds, logs.Add);
                    if (Canon(attempt.Result) == Canon(GoldenData.ToObject(r.GetProperty("result"))))
                    {
                        match = attempt;
                        break;
                    }
                    match ??= attempt;
                }
                Same(bad, label + " review_and_rebuild 结果", r.GetProperty("result"), match!.Value.Result);
                Same(bad, label + " review_and_rebuild 片段", r.GetProperty("rebuilt"), Spans(match.Value.Spans));
                Same(bad, label + " review_and_rebuild 日志", r.GetProperty("logs"), logs.Select(l => (object?)l).ToList());
            }
        }
        bad.AssertNone();
    }

    [Fact]
    public void TextReworkMatchesPython()
    {
        var bad = new Mismatches("director_text/rework");
        foreach (JsonElement c in Cases())
        {
            var data = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("data"))!;
            bool api = c.GetProperty("api").GetBoolean();
            string level = GoldenData.Str(c, "level");
            double fps = PyObj.Truthy(data.GetValueOrDefault("fps")) ? PyObj.Float(data["fps"]) ?? 30.0 : 30.0;
            object? exact = data.GetValueOrDefault("duration_exact");
            double duration = PyObj.Truthy(exact) ? PyObj.Float(exact) ?? 0.0
                : PyObj.Truthy(data.GetValueOrDefault("duration")) ? PyObj.Float(data["duration"]) ?? 0.0 : 0.0;
            foreach (JsonElement r in c.GetProperty("reworks").EnumerateArray())
            {
                List<Interval> spans = GoldenData.Spans(r.GetProperty("spans"));
                double? target = Target(r.GetProperty("target"));
                string label = $"seed={c.GetProperty("seed")} {spans.Count} 段";
                foreach (JsonElement f in r.GetProperty("findings").EnumerateArray())
                {
                    var issue = (Dictionary<string, object?>)GoldenData.ToObject(f.GetProperty("issue"))!;
                    var (repaired, changes) = TextRework.ApplyFindings(data, spans, [issue], fps, duration, api, level);
                    string what = $"{label} apply_text_findings({issue["type"]}/{issue["action"]})";
                    Same(bad, what + " 片段", f.GetProperty("spans"), Spans(repaired));
                    Same(bad, what + " 改动", f.GetProperty("changes"), changes);
                }
                Dictionary<string, object?> report = DirectorCritic.Review(data, spans, api, null, target, level);
                int maxRounds = r.GetProperty("history").GetArrayLength() > 3 ? 10 : 3;
                (List<Interval>, Dictionary<string, object?>, Dictionary<string, object?>, List<object?>, List<object?>)? result = null;
                foreach (int rounds in new[] { maxRounds, maxRounds == 10 ? 3 : 10 })
                {
                    var reviews = new List<object?>();
                    var attempt = TextRework.Direct(data, spans, report, api, level, target, fps, duration, rounds,
                        (rep, sp) => reviews.Add(new List<object?> { rep.GetValueOrDefault("score"), (long)sp.Count }));
                    result ??= (attempt.Spans, attempt.Report, attempt.Changes, attempt.History, reviews);
                    if (Canon(attempt.History) == Canon(GoldenData.ToObject(r.GetProperty("history"))))
                    {
                        result = (attempt.Spans, attempt.Report, attempt.Changes, attempt.History, reviews);
                        break;
                    }
                }
                var (finalSpans, finalReport, aggregate, history, onReview) = result!.Value;
                Same(bad, label + " direct_text_rework 片段", r.GetProperty("repaired"), Spans(finalSpans));
                Same(bad, label + " direct_text_rework 审稿", r.GetProperty("final"), finalReport);
                Same(bad, label + " direct_text_rework 改动", r.GetProperty("aggregate"), aggregate);
                Same(bad, label + " direct_text_rework 历史", r.GetProperty("history"), history);
                Same(bad, label + " direct_text_rework 回调", r.GetProperty("on_review"), onReview);
            }
        }
        bad.AssertNone();
    }
}
