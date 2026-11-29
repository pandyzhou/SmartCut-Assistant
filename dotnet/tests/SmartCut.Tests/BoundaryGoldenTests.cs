using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Tests;

/// <summary>BoundaryRefiner against boundary_refiner.py.</summary>
public class BoundaryGoldenTests
{
    /// <summary>numpy computes frame levels in float32, so activity confidence (rounded to 1e-6) may differ by a unit.</summary>
    private const double ConfidenceTolerance = 2.5e-6;

    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("boundary");
        foreach (JsonElement c in GoldenData.Cases("boundary"))
        {
            string fn = c.GetProperty("fn").GetString()!;
            switch (fn)
            {
                case "detect_activity_intervals":
                    CheckActivity(bad, c);
                    break;
                case "snap_spans_to_activity_edges":
                    CheckSnap(bad, c);
                    break;
                case "refine_spans":
                    CheckRefine(bad, c);
                    break;
                default:
                    bad.Check(false, () => $"未知函数：{fn}");
                    break;
            }
        }
        bad.AssertNone();
    }

    private static void CheckActivity(Mismatches bad, JsonElement c)
    {
        float[] audio = SilenceTrimGoldenTests.AudioFrom(c.GetProperty("recipe"));
        List<ActivityInterval> got = BoundaryRefiner.DetectActivityIntervals(
            audio, c.GetProperty("sample_rate").GetInt32(), track: c.GetProperty("track").GetString()!, kind: c.GetProperty("kind").GetString()!);
        var want = c.GetProperty("result").EnumerateArray().Select(r => new ActivityInterval(
            GoldenData.Number(r.GetProperty("start")),
            GoldenData.Number(r.GetProperty("end")),
            GoldenData.Number(r.GetProperty("confidence")),
            r.GetProperty("track").GetString()!,
            r.GetProperty("kind").GetString()!,
            r.GetProperty("source").GetString()!)).ToList();
        bool same = want.Count == got.Count && want.Zip(got).All(p =>
            GoldenData.Same(p.First.Start, p.Second.Start) && GoldenData.Same(p.First.End, p.Second.End)
            && Math.Abs(p.First.Confidence - p.Second.Confidence) <= ConfidenceTolerance
            && p.First.Track == p.Second.Track && p.First.Kind == p.Second.Kind && p.First.Source == p.Second.Source);
        bad.Check(same, () => $"detect_activity_intervals({c.GetProperty("recipe").GetRawText()}) 应为 {string.Join(", ", want)}，C# 得到 {string.Join(", ", got)}");
    }

    private static void CheckSnap(Mismatches bad, JsonElement c)
    {
        JsonElement config = c.GetProperty("config");
        var cfg = new WaveformEdgeConfig(
            SearchSeconds: GoldenData.Number(config.GetProperty("search_seconds")),
            PrerollSeconds: GoldenData.Number(config.GetProperty("preroll_seconds")),
            PostrollSeconds: GoldenData.Number(config.GetProperty("postroll_seconds")));
        string want;
        string got;
        try
        {
            var (spans, changes) = BoundaryRefiner.SnapSpansToActivityEdges(
                GoldenData.Spans(c.GetProperty("spans")),
                Activity(c.GetProperty("activity")),
                GoldenData.Spans(c.GetProperty("words")),
                OptionalNumber(c.GetProperty("duration")),
                cfg);
            got = PyJson.Dumps(new Dictionary<string, object?>
            {
                ["spans"] = spans.Select(s => (object?)new List<object?> { s.Start, s.End }).ToList(),
                ["changes"] = changes.Select(ch => (object?)ch.ToPython()).ToList(),
            });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            got = "<error>";
        }
        want = c.TryGetProperty("error", out _) ? "<error>" : PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
        bad.Check(want == got, () => $"snap_spans_to_activity_edges：{GoldenData.FirstDifference(want, got)}\n  输入：{Inputs(c)}");
    }

    private static void CheckRefine(Mismatches bad, JsonElement c)
    {
        var spans = c.GetProperty("spans").EnumerateArray().Select(SemanticSpanOf).ToList();
        string want;
        string got;
        try
        {
            List<BoundaryRefinement> refined = BoundaryRefiner.RefineSpans(
                spans,
                c.GetProperty("words").EnumerateArray().Select(WordOf).ToList(),
                Activity(c.GetProperty("primary")),
                Secondary(c.GetProperty("secondary")),
                c.GetProperty("visuals").EnumerateArray().Select(VisualOf).ToList(),
                GoldenData.Number(c.GetProperty("fps")),
                OptionalNumber(c.GetProperty("duration")),
                c.GetProperty("task_seed").ValueKind == JsonValueKind.Null ? null : PyJson.ToStr(c.GetProperty("task_seed")),
                new BoundaryConfig(MergeGap: GoldenData.Number(c.GetProperty("merge_gap"))));
            got = PyJson.Dumps(refined.Select(r => (object?)r.ToPython()).ToList());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            got = "<error>";
        }
        want = c.TryGetProperty("error", out _) ? "<error>" : PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
        bad.Check(want == got, () => $"refine_spans：{GoldenData.FirstDifference(want, got)}\n  输入：{Inputs(c)}");
    }

    private static double? OptionalNumber(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : GoldenData.Number(e);

    /// <summary>_confidence: the first of confidence / probability / prob present, used only if it is a finite number.</summary>
    private static double? ConfidenceOf(JsonElement row)
    {
        foreach (string key in new[] { "confidence", "probability", "prob" })
        {
            if (row.TryGetProperty(key, out JsonElement value))
            {
                return PyJson.ToFloat(value) is double v && double.IsFinite(v) ? v : null;
            }
        }
        return null;
    }

    /// <summary>str(row.get(key) or "") with the fallbacks Python chains; null when every value is falsy.</summary>
    private static string? TruthyText(JsonElement row, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (row.TryGetProperty(key, out JsonElement value) && PyJson.Truthy(value))
            {
                return PyJson.ToStr(value);
            }
        }
        return null;
    }

    /// <summary>A start/end pair from a dict (start or a, end or b) or a list.</summary>
    private static (double Start, double End) Bounds(JsonElement row)
    {
        if (row.ValueKind == JsonValueKind.Array)
        {
            return (PyJson.ToFloat(row[0]) ?? double.NaN, PyJson.ToFloat(row[1]) ?? double.NaN);
        }
        JsonElement start = row.TryGetProperty("start", out JsonElement s) ? s : row.TryGetProperty("a", out JsonElement a) ? a : default;
        JsonElement end = row.TryGetProperty("end", out JsonElement e) ? e : row.TryGetProperty("b", out JsonElement b) ? b : default;
        return (start.ValueKind == JsonValueKind.Undefined ? double.NaN : PyJson.ToFloat(start) ?? double.NaN,
                end.ValueKind == JsonValueKind.Undefined ? double.NaN : PyJson.ToFloat(end) ?? double.NaN);
    }

    private static List<ActivityInput> Activity(JsonElement rows) => rows.EnumerateArray().Select(row =>
    {
        var (start, end) = Bounds(row);
        if (row.ValueKind == JsonValueKind.Array)
        {
            return new ActivityInput(start, end);
        }
        return new ActivityInput(start, end, ConfidenceOf(row), TruthyText(row, "track"), TruthyText(row, "kind"), TruthyText(row, "source"));
    }).ToList();

    private static SecondaryActivity Secondary(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var byTrack = value.EnumerateObject().ToDictionary(p => p.Name, p => (IReadOnlyList<ActivityInput>)Activity(p.Value));
            return SecondaryActivity.FromTracks(byTrack);
        }
        return SecondaryActivity.FromRows(Activity(value));
    }

    private static BoundaryWord WordOf(JsonElement row)
    {
        var (start, end) = Bounds(row);
        string text = row.TryGetProperty("text", out JsonElement t) ? PyJson.ToStr(t)
            : row.TryGetProperty("word", out JsonElement w) ? PyJson.ToStr(w)
            : "";
        bool required = !row.TryGetProperty("required", out JsonElement r) || PyJson.Truthy(r);
        return new BoundaryWord(start, end, text, ConfidenceOf(row), TruthyText(row, "track", "source_track"), required);
    }

    private static VisualInput VisualOf(JsonElement row)
    {
        if (row.ValueKind == JsonValueKind.Object)
        {
            JsonElement time = row.TryGetProperty("time", out JsonElement t) ? t : row.TryGetProperty("at", out JsonElement a) ? a : default;
            double? value = time.ValueKind == JsonValueKind.Undefined ? null : PyJson.ToFloat(time);
            return new VisualInput(value, ConfidenceOf(row), TruthyText(row, "kind"));
        }
        return new VisualInput(PyJson.ToFloat(row));
    }

    private static SemanticSpan SemanticSpanOf(JsonElement row)
    {
        var (start, end) = Bounds(row);
        return row.ValueKind == JsonValueKind.Object ? new SemanticSpan(start, end, ConfidenceOf(row)) : new SemanticSpan(start, end);
    }

    private static string Inputs(JsonElement c)
    {
        string text = string.Join(", ", c.EnumerateObject()
            .Where(p => p.Name is not "fn" and not "result")
            .Select(p => $"{p.Name}={p.Value.GetRawText()}"));
        return text.Length > 600 ? text[..600] + "…" : text;
    }
}
