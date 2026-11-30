using System.Text.Json;
using SmartCut.Core;
using SmartCut.Llm;

namespace SmartCut.Tests;

/// <summary>
/// model_editor against the Python reference (tools/golden/g_model_editor.py): the C# editor
/// replays the recorded model answers and must build the same chapters, timeline, batches and
/// prompts, ask exactly the same questions, and reach the same decisions, audit, log and kept
/// timeline.
/// </summary>
public class ModelEditorGoldenTests
{
    private static JsonElement Doc => GoldenData.Cases("model_editor")[0];

    /// <summary>Answers in the recorded order; remembers every question.</summary>
    private sealed class Replay(IEnumerable<string> answers) : IChatModel
    {
        private readonly Queue<string> _answers = new(answers);

        public List<(string System, string User, int MaxTokens, double Temperature)> Calls { get; } = [];

        public string Describe => "回放";

        public string ReviewedBy => "replay";

        public string Chat(string system, string user, int maxTokens = 400, double temperature = 0.3, CancellationToken cancel = default)
        {
            Calls.Add((system, user, maxTokens, temperature));
            return _answers.Dequeue();
        }
    }

    [Fact]
    public void SystemPromptMatchesPython() => Assert.Equal(ModelEditor.SysPlan, Doc.GetProperty("sys_plan").GetString());

    [Fact]
    public void EditorMatchesPython()
    {
        foreach (JsonElement c in Doc.GetProperty("editor").EnumerateArray())
        {
            Check(c);
        }
    }

    private static void Check(JsonElement c)
    {
        string label = "seed " + c.GetProperty("seed").GetInt32();
        var units = c.GetProperty("units").EnumerateArray()
            .Select(u => new EditorUnit(GoldenData.Number(u.GetProperty("a")), GoldenData.Number(u.GetProperty("b")), u.GetProperty("text").GetString()!))
            .ToList();
        double duration = GoldenData.Number(c.GetProperty("duration"));
        var shots = c.GetProperty("shots").EnumerateArray().Select(GoldenData.Number).ToList();
        var frames = c.GetProperty("frames").EnumerateObject().ToDictionary(p => int.Parse(p.Name), p => p.Value.GetString()!);
        var notes = c.GetProperty("scene_notes").EnumerateObject().ToDictionary(p => int.Parse(p.Name), p => p.Value.GetString()!);
        var annotated = (List<object?>)PyObj.FromJson(c.GetProperty("annotated"))!;
        IReadOnlyList<string?>? tags = c.GetProperty("tags").ValueKind == JsonValueKind.Array
            ? c.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToList()
            : null;
        var script = (Dictionary<string, object?>)PyObj.FromJson(c.GetProperty("script"))!;
        double? target = c.GetProperty("target").ValueKind == JsonValueKind.Number ? GoldenData.Number(c.GetProperty("target")) : null;
        string level = c.GetProperty("level").GetString()!;

        var chapters = ModelEditor.Chapters(units, shots, duration);
        if (chapters.Count == 0)
        {
            chapters = [new Interval(0.0, duration)];
        }
        var expectedChapters = c.GetProperty("chapters").EnumerateArray()
            .Select(p => new Interval(GoldenData.Number(p[0]), GoldenData.Number(p[1]))).ToList();
        Assert.True(expectedChapters.SequenceEqual(chapters), $"{label} 章节不同");

        var rows = ModelEditor.ChapterLines(units, chapters, tags);
        Assert.Equal(c.GetProperty("whole_body").GetString(), ModelEditor.Body(rows, frames, notes, annotated, tags));
        var batches = ModelEditor.BatchRows(rows, frames, notes, annotated, tags, c.GetProperty("max_chars").GetInt32());
        var expectedBatches = c.GetProperty("batches").EnumerateArray().ToList();
        Assert.Equal(expectedBatches.Count, batches.Count);
        for (int i = 0; i < batches.Count; i++)
        {
            JsonElement e = expectedBatches[i];
            EditorBatch b = batches[i];
            Assert.Equal(e.GetProperty("body").GetString(), b.Body);
            Assert.True(GoldenData.Same(GoldenData.Number(e.GetProperty("start")), b.Start) && GoldenData.Same(GoldenData.Number(e.GetProperty("end")), b.End),
                $"{label} 第 {i + 1} 批起止不同");
            Assert.Equal(e.GetProperty("chapters").EnumerateArray().Select(x => x.GetInt32()), b.Chapters);
            Assert.Equal(Strings(e.GetProperty("event_ids")), b.EventIds);
            Assert.Equal(Strings(e.GetProperty("readonly_before_ids")), b.ReadonlyBeforeIds);
            Assert.Equal(Strings(e.GetProperty("readonly_after_ids")), b.ReadonlyAfterIds);
            Assert.Equal(e.GetProperty("context_before").GetString(), b.ContextBefore);
            Assert.Equal(e.GetProperty("context_after").GetString(), b.ContextAfter);
        }

        var model = new Replay(Strings(c.GetProperty("answers")));
        var logs = new List<string>();
        EditorPlan? plan = null;
        string? error = null;
        try
        {
            plan = ModelEditor.AskBatches(model, batches, level, duration, logs.Add, script, units, target);
        }
        catch (InvalidOperationException ex)
        {
            error = ex.Message;
        }
        var calls = c.GetProperty("calls").EnumerateArray().ToList();
        Assert.Equal(calls.Count, model.Calls.Count);
        for (int i = 0; i < calls.Count; i++)
        {
            Assert.Equal(calls[i].GetProperty("system").GetString(), model.Calls[i].System);
            Assert.Equal(calls[i].GetProperty("user").GetString(), model.Calls[i].User);
            Assert.Equal(calls[i].GetProperty("max_tokens").GetInt32(), model.Calls[i].MaxTokens);
            Assert.Equal(GoldenData.Number(calls[i].GetProperty("temperature")), model.Calls[i].Temperature);
        }
        if (c.TryGetProperty("error", out JsonElement expectedError))
        {
            Assert.Equal(expectedError.GetString(), error);
            Assert.Equal(Strings(c.GetProperty("logs")), logs);
            return;
        }
        Assert.Null(error);
        JsonElement p = c.GetProperty("plan");
        Assert.True(Spans(p.GetProperty("delete")).SequenceEqual(plan!.Delete), $"{label} 删除区间不同");
        Assert.Equal(p.GetProperty("reason").GetString(), plan.Reason);
        Assert.Equal(Strings(p.GetProperty("reasons")), plan.Reasons);
        Assert.Equal(PyJson.DumpsCanonical(PyObj.FromJson(p.GetProperty("batches"))), PyJson.DumpsCanonical(plan.Batches));

        var delete = ModelEditor.CleanDelete(plan.Delete, duration);
        Assert.True(Spans(c.GetProperty("clean_delete")).SequenceEqual(delete), $"{label} 合并后的删除不同");
        var keep = ModelEditor.KeepSpans(delete, duration);
        var audio = (List<object?>)PyObj.FromJson(c.GetProperty("audio_1s"))!;
        var segments = units.Select(u => (u.A, u.B, u.Text)).ToList();
        keep = ModelEditor.EnforceOpening(keep, ModelEditor.VoicedStart(audio, segments), logs.Add);
        ModelEditor.CoverageReport(keep, units, duration, logs.Add);
        Assert.True(Spans(c.GetProperty("keep")).SequenceEqual(keep), $"{label} 保留时间轴不同");
        Assert.Equal(c.GetProperty("units_in").GetInt32(), ModelEditor.UnitsIn(keep, units));
        Assert.Equal(Strings(c.GetProperty("logs")), logs);
    }

    [Fact]
    public void DecisionParsingMatchesPython()
    {
        foreach (JsonElement c in Doc.GetProperty("decisions").EnumerateArray())
        {
            if (c.TryGetProperty("ranges", out JsonElement ranges))
            {
                var expected = c.GetProperty("range_ids").EnumerateArray().Select(r => (r[0].GetString()!, r[1].GetString()!)).ToList();
                Assert.Equal(expected, ModelEditor.DecisionRangeIds(PyObj.FromJson(ranges)));
                continue;
            }
            object? value = PyObj.FromJson(c.GetProperty("value"));
            Assert.Equal(c.GetProperty("canonical").GetString(), ModelEditor.CanonicalEventId(value));
            Assert.Equal(Strings(c.GetProperty("ids")), ModelEditor.DecisionIds(value));
            Assert.Equal(Strings(c.GetProperty("ids_list")), ModelEditor.DecisionIds(new List<object?> { value }));
        }
    }

    private static List<string> Strings(JsonElement array) => array.EnumerateArray().Select(x => x.GetString()!).ToList();

    private static List<Interval> Spans(JsonElement array) =>
        array.EnumerateArray().Select(p => new Interval(GoldenData.Number(p[0]), GoldenData.Number(p[1]))).ToList();
}
