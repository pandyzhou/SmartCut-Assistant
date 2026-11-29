using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Tests;

/// <summary>SpanGuards against the cut guards of autopilot._WorkflowRun.</summary>
public class SpanGuardsGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("spans");
        foreach (JsonElement c in GoldenData.Cases("spans"))
        {
            string fn = c.GetProperty("fn").GetString()!;
            object? got;
            switch (fn)
            {
                case "timeline_revision":
                    got = SpanGuards.TimelineRevision(GoldenData.Spans(c.GetProperty("spans")));
                    break;
                case "apply_expansions":
                    got = Pairs(SpanGuards.ApplyExpansions(GoldenData.Spans(c.GetProperty("spans")), GoldenData.Spans(c.GetProperty("intervals"))));
                    break;
                case "frame_safe_spans":
                    got = Pairs(SpanGuards.FrameSafeSpans(
                        GoldenData.Spans(c.GetProperty("spans")),
                        GoldenData.Number(c.GetProperty("fps")),
                        GoldenData.Number(c.GetProperty("duration"))));
                    break;
                case "sentence_safe_spans":
                {
                    // Segments are [start, end, text]; only the times matter.
                    var segments = c.GetProperty("segments").EnumerateArray()
                        .Select(r => new Interval(GoldenData.Number(r[0]), GoldenData.Number(r[1])))
                        .ToList();
                    var (spans, stats) = SpanGuards.SentenceSafeSpans(
                        GoldenData.Spans(c.GetProperty("spans")),
                        segments,
                        GoldenData.Number(c.GetProperty("min_keep")),
                        GoldenData.Number(c.GetProperty("duration")));
                    got = new Dictionary<string, object?>
                    {
                        ["spans"] = Pairs(spans),
                        ["stats"] = new Dictionary<string, object?>
                        {
                            ["expanded"] = (long)stats.Expanded,
                            ["dropped"] = (long)stats.Dropped,
                            ["before"] = stats.Before,
                            ["after"] = stats.After,
                        },
                    };
                    break;
                }
                case "word_safe_spans":
                {
                    var (spans, changes) = SpanGuards.WordSafeSpans(
                        GoldenData.Spans(c.GetProperty("spans")),
                        GoldenData.Words(c.GetProperty("words")),
                        GoldenData.Number(c.GetProperty("edge_margin")),
                        GoldenData.Number(c.GetProperty("duration")));
                    got = new Dictionary<string, object?>
                    {
                        ["spans"] = Pairs(spans),
                        ["changes"] = changes.Select(ch => (object?)new List<object?> { ch.OldStart, ch.OldEnd, ch.NewStart, ch.NewEnd }).ToList(),
                    };
                    break;
                }
                case "visual_boundaries":
                {
                    var times = c.GetProperty("times").EnumerateArray().Select(PyJson.ToFloat).ToList();
                    var diffs = c.GetProperty("diffs").EnumerateArray().Select(PyJson.ToFloat).ToList();
                    var runs = c.GetProperty("runs").EnumerateArray().Select(r => (IReadOnlyList<double>)GoldenData.Numbers(r)).ToList();
                    got = SpanGuards.VisualBoundaries(times, diffs, runs, GoldenData.Spans(c.GetProperty("spans")))
                        .Select(v => (object?)v.ToPython()).ToList();
                    break;
                }
                default:
                    bad.Check(false, () => $"未知函数：{fn}");
                    continue;
            }
            string want = PyJson.Dumps(Normalised(GoldenData.ToObject(c.GetProperty("result"))));
            string actual = PyJson.Dumps(got);
            bad.Check(want == actual, () => $"{fn}：{GoldenData.FirstDifference(want, actual)}\n  输入：{Inputs(c)}");
        }
        bad.AssertNone();
    }

    private static List<object?> Pairs(IEnumerable<Interval> spans) =>
        spans.Select(s => (object?)new List<object?> { s.Start, s.End }).ToList();

    /// <summary>
    /// Python sums that start from the int 0 stay ints when nothing is added; the port always
    /// gives a float, so whole-number results are compared as floats.
    /// </summary>
    private static object? Normalised(object? value) => value switch
    {
        Dictionary<string, object?> map when map.ContainsKey("before") && map.ContainsKey("after") =>
            map.ToDictionary(p => p.Key, p => p.Key is "before" or "after" && p.Value is long whole ? (object?)(double)whole : p.Value),
        Dictionary<string, object?> map => map.ToDictionary(p => p.Key, p => Normalised(p.Value)),
        List<object?> list => list.Select(Normalised).ToList(),
        _ => value,
    };

    private static string Inputs(JsonElement c)
    {
        string text = string.Join(", ", c.EnumerateObject()
            .Where(p => p.Name is not "fn" and not "result")
            .Select(p => $"{p.Name}={p.Value.GetRawText()}"));
        return text.Length > 600 ? text[..600] + "…" : text;
    }
}
