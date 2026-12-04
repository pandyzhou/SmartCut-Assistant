using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Tests;

/// <summary>
/// The audio side of the director against Python (tools/golden/g_director_audio.py): review
/// windows, the per-track waveform check, the combined verdict, the issue ledger and the
/// boundary/report helpers. Waveform metrics may differ in the last rounded digit (numpy's
/// float32 order); everything else must be identical.
/// </summary>
public class DirectorAudioGoldenTests
{
    private static IEnumerable<JsonElement> Cases(string fn) =>
        GoldenData.Cases("director_audio").Where(c => c.GetProperty("fn").GetString() == fn);

    private static string Canon(object? value) => PyJson.DumpsCanonical(value);

    private static object? Obj(JsonElement e) => GoldenData.ToObject(e);

    private static Dictionary<string, object?>? Map(JsonElement e) => Obj(e) as Dictionary<string, object?>;

    private static List<Dictionary<string, object?>> Maps(JsonElement e) =>
        e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(x => Map(x)!).ToList() : [];

    private static void Same(Mismatches bad, string label, JsonElement want, object? got)
    {
        string w = Canon(Obj(want)), g = Canon(got);
        bad.Check(w == g, () => $"{label}\n{GoldenData.FirstDifference(w, g)}");
    }

    /// <summary>Structural equality with numbers allowed to differ by <paramref name="tolerance"/>.</summary>
    internal static string? Near(object? want, object? got, double tolerance, string path = "$")
    {
        switch (want)
        {
            case Dictionary<string, object?> w when got is Dictionary<string, object?> g:
                foreach (string key in w.Keys.Union(g.Keys))
                {
                    if (!w.ContainsKey(key) || !g.ContainsKey(key))
                    {
                        return $"{path}.{key} 只在一边";
                    }
                    if (Near(w[key], g[key], tolerance, $"{path}.{key}") is string d)
                    {
                        return d;
                    }
                }
                return null;
            case List<object?> wl when got is List<object?> gl:
                if (wl.Count != gl.Count)
                {
                    return $"{path} 长度 {wl.Count}/{gl.Count}";
                }
                for (int i = 0; i < wl.Count; i++)
                {
                    if (Near(wl[i], gl[i], tolerance, $"{path}[{i}]") is string d)
                    {
                        return d;
                    }
                }
                return null;
            case double or long when got is double or long:
                double a = Convert.ToDouble(want), b = Convert.ToDouble(got);
                return Math.Abs(a - b) <= tolerance ? null : $"{path}: Python {Py.Repr(a)}，C# {Py.Repr(b)}";
            default:
                return Canon(want) == Canon(got) ? null : $"{path}: Python {Canon(want)}，C# {Canon(got)}";
        }
    }

    [Fact]
    public void ReviewWindowsMatchPython()
    {
        var bad = new Mismatches("director_audio/windows");
        foreach (JsonElement c in Cases("windows"))
        {
            var data = Map(c.GetProperty("data"))!;
            List<Interval> spans = GoldenData.Spans(c.GetProperty("spans"));
            var words = (List<object?>)Obj(c.GetProperty("words"))!;
            string label = $"select_review_windows {spans.Count} 段";
            Same(bad, label + " normalize_words", c.GetProperty("normalized"), DirectorMultimodal.NormalizeWords(words).Select(w => (object?)w.ToPython()).ToList());
            var windows = DirectorMultimodal.SelectReviewWindows(data, spans, words, c.GetProperty("api").GetBoolean(), c.GetProperty("max_windows").GetInt32());
            Same(bad, label, c.GetProperty("windows"), windows.Select(w => (object?)w).ToList());
        }
        bad.AssertNone();
    }

    [Fact]
    public void WaveformCheckMatchesPython()
    {
        var bad = new Mismatches("director_audio/analyze_audio_span");
        foreach (JsonElement c in Cases("audio"))
        {
            float[] samples = TransitionGoldenTests.MakePcm(c.GetProperty("seed").GetInt64(), c.GetProperty("blocks")).Select(s => s / 32768f).ToArray();
            JsonElement target = c.GetProperty("target");
            bool[] flags = c.GetProperty("flags").EnumerateArray().Select(e => e.GetBoolean()).ToArray();
            var report = DirectorMultimodal.AnalyzeAudioSpan(samples, 16000, (GoldenData.Number(target[0]), GoldenData.Number(target[1])),
                (List<object?>)Obj(c.GetProperty("words"))!, GoldenData.Str(c, "track"), GoldenData.Str(c, "role"),
                timeOffset: GoldenData.Num(c, "offset"), checkStart: flags[0], checkEnd: flags[1], checkContent: flags[2]);
            string? difference = Near(Obj(c.GetProperty("report")), report, 2e-4);
            bad.Check(difference is null, () => $"analyze_audio_span seed={c.GetProperty("seed")} {GoldenData.Str(c, "role")}：{difference}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void CombinedReviewMatchesPython()
    {
        var bad = new Mismatches("director_audio/combine_review");
        foreach (JsonElement c in Cases("combine"))
        {
            var (prepared, directives) = AudioRework.PrepareVisualReport(Map(c.GetProperty("visual")));
            Same(bad, "prepare_visual_report 报告", c.GetProperty("prepared"), prepared);
            Same(bad, "prepare_visual_report 指令", c.GetProperty("directives"), directives);
            JsonElement args = c.GetProperty("args");
            object? revision = Obj(args.GetProperty("expected_timeline_revision"));
            var result = DirectorMultimodal.CombineReview(Map(c.GetProperty("text")), Maps(c.GetProperty("audio")), Map(c.GetProperty("prepared")),
                args.GetProperty("require_audio").GetBoolean(), args.GetProperty("require_visual").GetBoolean(),
                textApplicable: args.GetProperty("text_applicable").GetBoolean(), expectedAudioWindows: Maps(c.GetProperty("windows")),
                expectedTimelineRevision: revision as string);
            Same(bad, "combine_review", c.GetProperty("result"), result);
        }
        bad.AssertNone();
    }

    [Fact]
    public void IssueLedgerMatchesPython()
    {
        var bad = new Mismatches("director_audio/ledger");
        foreach (JsonElement c in Cases("ledger"))
        {
            var ledger = new DirectorIssueLedger();
            int step = 0;
            foreach (JsonElement s in c.GetProperty("steps").EnumerateArray())
            {
                step++;
                List<Dictionary<string, object?>> observed = ledger.Observe(GoldenData.Str(s, "scope"), Maps(s.GetProperty("findings")),
                    GoldenData.Str(s, "revision"), Obj(s.GetProperty("coverage")), s.GetProperty("complete").GetBoolean(),
                    s.GetProperty("allow_revisit").GetBoolean());
                string label = $"ledger 第 {step} 步（{GoldenData.Str(s, "scope")}）";
                Same(bad, label + " observe", s.GetProperty("observed"), observed.Select(o => (object?)o).ToList());
                Same(bad, label + " counts", s.GetProperty("counts"), ledger.Counts());
                Same(bad, label + " pending", s.GetProperty("pending"), ledger.Pending().Select(o => (object?)o).ToList());
                Same(bad, label + " pending(audio)", s.GetProperty("pending_audio"), ledger.Pending("audio").Select(o => (object?)o).ToList());
            }
            Same(bad, "ledger snapshot", c.GetProperty("snapshot"), ledger.Snapshot());
            var restored = new DirectorIssueLedger(Map(c.GetProperty("snapshot")));
            Same(bad, "ledger 从快照恢复", c.GetProperty("restored"), restored.Snapshot());
            List<Dictionary<string, object?>> inputs = Maps(c.GetProperty("id_inputs"));
            Same(bad, "issue_id_for", c.GetProperty("ids"), inputs.Select(f => (object?)DirectorIssueLedger.IssueIdFor(f)).ToList());
        }
        bad.AssertNone();
    }

    [Fact]
    public void ReworkHelpersMatchPython()
    {
        var bad = new Mismatches("director_audio/helpers");
        foreach (JsonElement c in Cases("helpers"))
        {
            List<Interval> spans = GoldenData.Spans(c.GetProperty("spans"));
            List<Dictionary<string, object?>> reports = Maps(c.GetProperty("reports"));
            var (safe, applied) = AudioRework.ApplyBoundaryFindings(spans, reports, GoldenData.Num(c, "fps"), GoldenData.Num(c, "duration"));
            Same(bad, "apply_boundary_findings 片段", c.GetProperty("safe"), safe.Select(s => (object?)new List<object?> { s.Start, s.End }).ToList());
            Same(bad, "apply_boundary_findings 改动", c.GetProperty("applied"), applied.Select(a => (object?)a).ToList());
            Dictionary<string, long>? attempts = c.GetProperty("attempts").ValueKind == JsonValueKind.Object
                ? c.GetProperty("attempts").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt64())
                : null;
            var settled = AudioRework.SettleAudioReports(reports, c.GetProperty("rounds").GetInt32(), attempts);
            Same(bad, "settle_audio_reports", c.GetProperty("settled"), settled.Select(r => (object?)r).ToList());
            var keys = reports.Select(r => (object?)PyObj.Items(r.GetValueOrDefault("findings")).OfType<Dictionary<string, object?>>()
                .Select(f => (object?)AudioRework.IssueKey(r, f)).ToList()).ToList();
            Same(bad, "audio_issue_key", c.GetProperty("keys"), keys);
        }
        bad.AssertNone();
    }
}
