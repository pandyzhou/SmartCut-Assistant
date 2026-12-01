using System.Net;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Llm;

namespace SmartCut.Tests;

/// <summary>
/// The writer role against the Python reference (tools/golden/g_script_writer.py):
/// source_timeline's events and revision, script_writer's event lines, token estimate and
/// batches, and whole script builds in which the C# writer replays the recorded model answers
/// (and failures) and must ask the same questions and write the same script, log and Markdown.
/// </summary>
public class ScriptWriterGoldenTests
{
    private static JsonElement Doc => GoldenData.Cases("script_writer")[0];

    private static string Canon(JsonElement e) => PyJson.DumpsCanonical(GoldenData.ToObject(e));

    private static string? Text(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    /// <summary>Answers, or fails, in the recorded order; remembers every question.</summary>
    private sealed class Replay(IEnumerable<JsonElement> calls) : IChatModel
    {
        private readonly Queue<JsonElement> _calls = new(calls);

        public List<(string System, string User, int MaxTokens)> Asked { get; } = [];

        public string Describe => "回放";

        public string ReviewedBy => "replay";

        public string Chat(string system, string user, int maxTokens = 400, double temperature = 0.3, CancellationToken cancel = default)
        {
            Asked.Add((system, user, maxTokens));
            Assert.Equal(0.0, temperature);
            Assert.True(_calls.Count > 0, "C# 多问了一次模型：" + user[..Math.Min(200, user.Length)]);
            JsonElement call = _calls.Dequeue();
            if (!call.TryGetProperty("error", out JsonElement error))
            {
                return call.GetProperty("answer").GetString()!;
            }
            string message = error.GetProperty("message").GetString()!;
            throw error.GetProperty("kind").GetString() switch
            {
                "api" => new ApiRequestException(message),
                "http400" => new HttpRequestException(message, null, HttpStatusCode.BadRequest),
                _ => new InvalidOperationException(message),
            };
        }
    }

    [Fact]
    public void PromptsMatchPython()
    {
        JsonElement prompts = Doc.GetProperty("prompts");
        Assert.Equal(prompts.GetProperty("sys_read").GetString(), ScriptWriter.SysRead);
        Assert.Equal(prompts.GetProperty("prompt_read").GetString(), ScriptWriter.PromptRead + "%s");
        Assert.Equal(prompts.GetProperty("sys_plan").GetString(), ScriptWriter.SysPlan);
        Assert.Equal(prompts.GetProperty("prompt_plan").GetString(),
            ScriptWriter.PromptPlanHead + "{level_rule}" + ScriptWriter.PromptPlanMiddle + "{body}" + ScriptWriter.PromptPlanTail);
        Assert.Equal(prompts.GetProperty("schema").GetString(), SourceTimeline.Schema);
        foreach (JsonProperty rule in prompts.GetProperty("rules").EnumerateObject())
        {
            Assert.Equal(rule.Value.GetString(), ScriptWriter.LevelRules[rule.Name]);
        }
    }

    [Fact]
    public void SourceTimelineMatchesPython()
    {
        var bad = new Mismatches("script_writer events");
        int number = 0;
        foreach (JsonElement c in Doc.GetProperty("events").EnumerateArray())
        {
            number++;
            List<SourceEvent> events = SourceTimeline.BuildEvents(
                GoldenData.ToObject(c.GetProperty("segments")), GoldenData.ToObject(c.GetProperty("duration")),
                GoldenData.ToObject(c.GetProperty("chapters")), GoldenData.ToObject(c.GetProperty("audio_tags")),
                GoldenData.ToObject(c.GetProperty("min_gap")));
            string want = Canon(c.GetProperty("events"));
            string got = PyJson.DumpsCanonical(events.Select(e => (object?)e.ToPython()).ToList());
            bad.Check(got == want, () => $"build_events 第 {number} 例：{GoldenData.FirstDifference(want, got)}");
            bad.Check(SourceTimeline.Revision(events) == c.GetProperty("revision").GetString(), () => $"revision 第 {number} 例不同");
            var ids = events.Select(e => e.EventId).Distinct().Order(StringComparer.Ordinal).ToList();
            bad.Check(ids.SequenceEqual(c.GetProperty("ids").EnumerateArray().Select(i => i.GetString()!)), () => $"event_map 第 {number} 例的 ID 不同");
        }
        bad.AssertNone();
    }

    [Fact]
    public void EventLinesAndBatchesMatchPython()
    {
        var bad = new Mismatches("script_writer format");
        JsonElement format = Doc.GetProperty("format");
        int number = 0;
        foreach (JsonElement c in format.GetProperty("indexes").EnumerateArray())
        {
            number++;
            var data = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("data"))!;
            List<SourceEvent> events = ScriptWriter.SourceEvents(data);
            var audio = c.GetProperty("audio").EnumerateArray().Select(a => a.GetString()!).ToList();
            bad.Check(events.Select(e => e.Audio).SequenceEqual(audio), () =>
                $"第 {number} 份索引的证据标签不同：{GoldenData.FirstDifference(string.Join("\n", audio), string.Join("\n", events.Select(e => e.Audio)))}");
            bad.Check(SourceTimeline.Revision(events) == c.GetProperty("revision").GetString(), () => $"第 {number} 份索引的 revision 不同");
            List<string> lines = ScriptWriter.FmtSignals(data);
            string wantLines = string.Join("\n", c.GetProperty("lines").EnumerateArray().Select(l => l.GetString()));
            bad.Check(string.Join("\n", lines) == wantLines, () => $"第 {number} 份索引的事件行：{GoldenData.FirstDifference(wantLines, string.Join("\n", lines))}");
            var tokens = c.GetProperty("tokens").EnumerateArray().Select(t => t.GetInt32()).ToList();
            bad.Check(lines.Take(20).Select(ScriptWriter.EstimateTokens).SequenceEqual(tokens), () => $"第 {number} 份索引的 token 估算不同");
            foreach (JsonElement b in c.GetProperty("batches").EnumerateArray())
            {
                int? Limit(string key) => b.GetProperty(key).ValueKind == JsonValueKind.Number ? b.GetProperty(key).GetInt32() : null;
                List<List<SourceEvent>> batches = ScriptWriter.EventBatches(events, b.GetProperty("max_speech").GetInt32(),
                    b.GetProperty("with_data").GetBoolean() ? data : null, Limit("max_chars"), Limit("max_tokens"));
                string label = $"第 {number} 份索引分批（{b.GetProperty("max_speech")}, {b.GetProperty("max_chars")}, {b.GetProperty("max_tokens")}）";
                string want = PyJson.Dumps(GoldenData.ToObject(b.GetProperty("ids")));
                string got = PyJson.Dumps(batches.Select(batch => (object?)batch.Select(e => (object?)e.EventId).ToList()).ToList());
                bad.Check(got == want, () => $"{label}：{GoldenData.FirstDifference(want, got)}");
                var splits = batches.Take(6).Select(batch => ScriptWriter.SplitEventBatch(batch) is { } halves
                    ? (object?)new List<object?> { (long)halves.Left.Count, (long)halves.Right.Count }
                    : null).ToList();
                bad.Check(PyJson.Dumps(splits) == PyJson.Dumps(GoldenData.ToObject(b.GetProperty("splits"))), () => $"{label} 的对半拆分不同");
            }
        }
        foreach (JsonElement c in format.GetProperty("tokens").EnumerateArray())
        {
            object? text = GoldenData.ToObject(c.GetProperty("text"));
            string input = PyObj.Truthy(text) ? PyObj.Str(text) : "";
            bad.Check(ScriptWriter.EstimateTokens(input) == c.GetProperty("result").GetInt32(), () => $"_estimate_tokens({input}) 应为 {c.GetProperty("result")}");
        }
        foreach (JsonElement c in format.GetProperty("key_ids").EnumerateArray())
        {
            string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
            string got = PyJson.Dumps(ScriptWriter.KeyIds(Text(c.GetProperty("raw"))).Cast<object?>().ToList());
            bad.Check(got == want, () => $"_key_ids({c.GetProperty("raw")}) 应为 {want}，C# 得到 {got}");
        }
        foreach (JsonElement c in format.GetProperty("ts").EnumerateArray())
        {
            string got = ScriptWriter.Ts(GoldenData.ToObject(c.GetProperty("value")));
            bad.Check(got == c.GetProperty("result").GetString(), () => $"_ts({c.GetProperty("value")}) 应为 {c.GetProperty("result")}，C# 得到 {got}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void FallbackSectionsMatchPython()
    {
        var bad = new Mismatches("script_writer fallback");
        foreach (JsonElement c in Doc.GetProperty("fallback").EnumerateArray())
        {
            var chunks = ((List<object?>)GoldenData.ToObject(c.GetProperty("chunks"))!).Cast<Dictionary<string, object?>>().ToList();
            int? want = c.GetProperty("want").ValueKind == JsonValueKind.Number ? c.GetProperty("want").GetInt32() : null;
            string level = c.GetProperty("level").GetString()!;
            (List<Dictionary<string, object?>> sections, string mainline) = ScriptWriter.FallbackSections(chunks, want, level);
            string wantSections = Canon(c.GetProperty("sections"));
            string got = PyJson.DumpsCanonical(sections.Cast<object?>().ToList());
            bad.Check(got == wantSections, () => $"fallback_sections（{chunks.Count} 段，{level}，{want}）：{GoldenData.FirstDifference(wantSections, got)}");
            bad.Check(mainline == c.GetProperty("mainline").GetString(), () => $"fallback_sections（{chunks.Count} 段，{level}）的主线应为 {c.GetProperty("mainline")}，C# 得到 {mainline}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void BuildMatchesPython()
    {
        var bad = new Mismatches("script_writer build");
        foreach (JsonElement build in Doc.GetProperty("builds").EnumerateArray())
        {
            string backend = build.GetProperty("backend").GetString()!;
            int step = 0;
            foreach (JsonElement round in build.GetProperty("rounds").EnumerateArray())
            {
                step++;
                string label = $"seed {build.GetProperty("seed")} 第 {step} 轮";
                var data = (Dictionary<string, object?>)GoldenData.ToObject(round.GetProperty("index"))!;
                var calls = round.GetProperty("calls").EnumerateArray().ToList();
                var model = new Replay(calls);
                var logs = new List<string>();
                string? markdown = null;
                double? keep = round.GetProperty("keep_ratio").ValueKind == JsonValueKind.Number ? GoldenData.Number(round.GetProperty("keep_ratio")) : null;
                int? result = null;
                string? error = null;
                try
                {
                    result = ScriptWriter.Build(data, () => model, backend, logs.Add, round.GetProperty("level").GetString()!,
                        round.GetProperty("mode").GetString(), round.GetProperty("reuse_chunks").GetBoolean(), keep, text => markdown = text).Sections;
                }
                catch (ApiRequestException ex)
                {
                    error = ex.Message;
                }
                int? wantResult = round.TryGetProperty("result", out JsonElement r) ? r.GetInt32() : null;
                string? wantError = round.TryGetProperty("error", out JsonElement e) ? e.GetString() : null;
                bad.Check(result == wantResult && error == wantError, () => $"{label}：Python 返回 {wantResult}（错误 {wantError}），C# 返回 {result}（错误 {error}）");

                bad.Check(model.Asked.Count == calls.Count, () => $"{label}：Python 问了 {calls.Count} 次，C# 问了 {model.Asked.Count} 次");
                foreach (((string system, string user, int maxTokens), JsonElement call) in model.Asked.Zip(calls))
                {
                    bad.Check(system == call.GetProperty("system").GetString() && maxTokens == call.GetProperty("max_tokens").GetInt32(),
                        () => $"{label}：系统提示或 max_tokens 不同（{maxTokens}）");
                    string wantUser = call.GetProperty("user").GetString()!;
                    bad.Check(user == wantUser, () => $"{label} 的提问：{GoldenData.FirstDifference(wantUser, user)}");
                }
                string wantLogs = string.Join("\n", round.GetProperty("logs").EnumerateArray().Select(l => l.GetString()));
                bad.Check(string.Join("\n", logs) == wantLogs, () => $"{label} 的日志：{GoldenData.FirstDifference(wantLogs, string.Join("\n", logs))}");
                string wantScript = Canon(round.GetProperty("script"));
                string gotScript = PyJson.DumpsCanonical(data.GetValueOrDefault("script"));
                bad.Check(gotScript == wantScript, () => $"{label} 的剧本：{GoldenData.FirstDifference(wantScript, gotScript)}");
                string wantVariants = Canon(round.GetProperty("variants"));
                string gotVariants = PyJson.DumpsCanonical(data.GetValueOrDefault("script_variants"));
                bad.Check(gotVariants == wantVariants, () => $"{label} 的剧本缓存：{GoldenData.FirstDifference(wantVariants, gotVariants)}");
                string? wantMarkdown = Text(round.GetProperty("markdown"));
                bad.Check(markdown == wantMarkdown, () => $"{label} 的剧本.md：{GoldenData.FirstDifference(wantMarkdown ?? "<没写>", markdown ?? "<没写>")}");
            }
        }
        bad.AssertNone();
    }
}
