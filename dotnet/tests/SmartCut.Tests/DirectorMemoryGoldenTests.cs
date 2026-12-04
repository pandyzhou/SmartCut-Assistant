using System.Text.Json;
using SmartCut.Core;
using SmartCut.Pipeline;

namespace SmartCut.Tests;

/// <summary>
/// The director's long-term memory against Python (tools/golden/g_memory.py): the SQLite
/// store's operations with a counting clock (every result and every table row after each step)
/// and autopilot's learning helpers (guidance, debrief, candidate lessons, rewards).
/// </summary>
public class DirectorMemoryGoldenTests
{
    private static IEnumerable<JsonElement> Cases(string fn) =>
        GoldenData.Cases("memory").Where(c => c.GetProperty("fn").GetString() == fn);

    private static object? Obj(JsonElement e) => GoldenData.ToObject(e);

    private static Func<string> Clock()
    {
        int tick = 0;
        return () =>
        {
            tick++;
            return $"2026-01-01T00:00:{tick / 1000 % 60:00}.{tick % 1000:000}Z";
        };
    }

    private static string? Text(JsonElement args, string key) =>
        args.TryGetProperty(key, out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static bool Flag(JsonElement args, string key) => args.TryGetProperty(key, out JsonElement e) && e.ValueKind == JsonValueKind.True;

    private static bool? NullableFlag(JsonElement args, string key) =>
        args.TryGetProperty(key, out JsonElement e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetBoolean() : null;

    private static List<string?>? Strings(JsonElement args, string key) =>
        args.TryGetProperty(key, out JsonElement e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(x => x.GetString()).ToList() : null;

    private static string? ErrorName(Exception ex) => ex switch
    {
        MemoryValueError => "ValueError",
        MemoryKeyError => "KeyError",
        MemoryPermissionError => "PermissionError",
        _ => ex.GetType().Name,
    };

    private static object? Call(DirectorMemoryStore store, string op, JsonElement a) => op switch
    {
        "record_observation" => store.RecordObservation(Text(a, "mode"), Text(a, "content_type"), Text(a, "role"), Text(a, "category"),
            Text(a, "summary"), Obj(a.GetProperty("content")), GoldenData.Num(a, "confidence"), Strings(a, "evidence_refs"),
            Text(a, "source_task_id"), Text(a, "source_plan_sha256"), Text(a, "scope_type"), Text(a, "scope_key"), NullableFlag(a, "passed"),
            Flag(a, "auto_learning_eligible"), Text(a, "promotion_policy"), Strings(a, "relation_ids")?.Select(s => s!)),
        "reinforce" => store.Reinforce(Strings(a, "memory_ids"), Text(a, "source_task_id"), Flag(a, "success"), Text(a, "source_plan_sha256"),
            Strings(a, "evidence_refs"), Obj(a.GetProperty("metadata")) as Dictionary<string, object?>, GoldenData.Num(a, "confidence"))
            .Select(r => (object?)r).ToList(),
        "transition_lifecycle" => store.TransitionLifecycle(Text(a, "memory_id"), Text(a, "lifecycle"), Flag(a, "manual"), Flag(a, "passed"),
            Flag(a, "auto_learning_eligible")),
        "add_relation" => AddRelation(store, a),
        "query" => store.Query(Text(a, "mode"), Text(a, "content_type"), Text(a, "role"), Strings(a, "categories")?.Select(s => s!),
            Strings(a, "lifecycles")!.Select(s => s!), Text(a, "project_id"), Text(a, "game_id"), Text(a, "cross_mode_sharing"),
            a.GetProperty("limit").GetInt64()).Select(r => (object?)r).ToList(),
        _ => throw new InvalidOperationException(op),
    };

    private static object? AddRelation(DirectorMemoryStore store, JsonElement a)
    {
        store.AddRelation(Text(a, "source_memory_id"), Text(a, "target_memory_id"), Text(a, "relation_type"), GoldenData.Num(a, "weight"),
            Obj(a.GetProperty("metadata")) as Dictionary<string, object?>, Flag(a, "bidirectional"));
        return null;
    }

    private static Dictionary<string, object?> Tables(DirectorMemoryStore store) => new()
    {
        ["memories"] = store.Table("memories", "memory_id").Select(r => (object?)r).ToList(),
        ["memory_sources"] = store.Table("memory_sources", "source_id").Select(r => (object?)r).ToList(),
        ["memory_relations"] = store.Table("memory_relations", "source_memory_id,target_memory_id,relation_type").Select(r => (object?)r).ToList(),
        ["memory_applications"] = store.Table("memory_applications", "application_id").Select(r => (object?)r).ToList(),
    };

    private static string TempRoot() => Directory.CreateTempSubdirectory("golden_memory_").FullName;

    private static void Delete(string folder)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void StoreMatchesPython()
    {
        var bad = new Mismatches("memory/store");
        foreach (JsonElement c in Cases("store"))
        {
            string folder = TempRoot();
            try
            {
                var config = (Dictionary<string, object?>)Obj(c.GetProperty("config"))!;
                using var store = new DirectorMemoryStore(folder, config, Clock());
                int step = 0;
                foreach (JsonElement s in c.GetProperty("steps").EnumerateArray())
                {
                    step++;
                    string op = GoldenData.Str(s, "op");
                    object? result = null;
                    string? error = null;
                    try
                    {
                        result = Call(store, op, s.GetProperty("args"));
                    }
                    catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or UnauthorizedAccessException)
                    {
                        error = ErrorName(ex);
                    }
                    string label = $"{config["candidate_promotion"]} 第 {step} 步 {op}";
                    string? wantError = s.GetProperty("error").ValueKind == JsonValueKind.String ? s.GetProperty("error").GetString() : null;
                    bad.Check(wantError == error, () => $"{label} 错误：Python {wantError ?? "无"}，C# {error ?? "无"}");
                    void Check(string what, JsonElement want, object? got)
                    {
                        string? d = DirectorAudioGoldenTests.Near(Obj(want), got, 1e-12);
                        bad.Check(d is null, () => $"{label} {what}：{d}");
                    }
                    Check("结果", s.GetProperty("result"), result);
                    Check("表", s.GetProperty("tables"), Tables(store));
                    if (s.TryGetProperty("probe", out JsonElement probe))
                    {
                        string id = probe.GetString()!;
                        Check("get", s.GetProperty("get"), store.Get(id));
                        Check("sources", s.GetProperty("sources"), store.Sources(id).Select(r => (object?)r).ToList());
                        Check("applications", s.GetProperty("applications"), store.Applications(id).Select(r => (object?)r).ToList());
                        Check("related", s.GetProperty("related"), store.Related(id).Select(r => (object?)r).ToList());
                    }
                }
            }
            finally
            {
                Delete(folder);
            }
        }
        bad.AssertNone();
    }

    [Fact]
    public void LearningMatchesPython()
    {
        var bad = new Mismatches("memory/learning");
        foreach (JsonElement c in Cases("learning"))
        {
            string folder = TempRoot();
            try
            {
                var conf = (Dictionary<string, object?>)Obj(c.GetProperty("conf"))!;
                using var store = new DirectorMemoryStore(folder, conf, Clock());
                string taskId = GoldenData.Str(c, "task_id"), mode = GoldenData.Str(c, "mode"), src = GoldenData.Str(c, "src");
                var multimodal = (Dictionary<string, object?>)Obj(c.GetProperty("multimodal"))!;
                var plan = (Dictionary<string, object?>)Obj(c.GetProperty("plan"))!;
                var modifications = (List<object?>)Obj(c.GetProperty("modifications"))!;
                var state = Obj(c.GetProperty("state")) as Dictionary<string, object?>;
                string label = $"{taskId} {mode} {src}";
                void Check(string what, string key, object? got)
                {
                    string? d = DirectorAudioGoldenTests.Near(Obj(c.GetProperty(key)), got, 1e-12);
                    bad.Check(d is null, () => $"{label} {what}：{d}");
                }
                Check("复盘", "debrief", DirectorLearning.BuildDebrief(multimodal, modifications, state));
                var logs = new List<string>();
                List<string> ids = DirectorLearning.RecordLearning(store, conf, multimodal, plan, modifications, mode, src, taskId, "medium", logs.Add);
                Check("候选经验", "ids", ids.Select(i => (object?)i).ToList());
                Check("边界保护", "guard", DirectorLearning.LearningAudioGuard(plan));
                var (contentType, projectId) = DirectorLearning.MemoryPartition(mode, src);
                Check("分区", "partition", new List<object?> { contentType, projectId });
                string[] lives = ["candidate", "validated", "active"];
                Check("记忆", "memories", store.Query(mode, contentType, lifecycles: lives, projectId: projectId, limit: 20).Select(r => (object?)r).ToList());
                var previous = (Dictionary<string, object?>)Obj(c.GetProperty("previous"))!;
                var rendered = (Dictionary<string, object?>)Obj(c.GetProperty("rendered"))!;
                Check("奖惩", "reinforcement", DirectorLearning.Reinforce(store, previous, rendered, c.GetProperty("success").GetBoolean(), taskId));
                foreach (JsonElement extra in c.GetProperty("extra").EnumerateArray())
                {
                    store.Reinforce(ids, GoldenData.Str(extra, "task"), extra.GetProperty("success").GetBoolean(),
                        metadata: new Dictionary<string, object?> { ["audio_guard_sec"] = GoldenData.Num(extra, "guard") });
                }
                List<Dictionary<string, object?>> after = store.Query(mode, contentType, lifecycles: lives, projectId: projectId, limit: 20);
                Check("奖惩后记忆", "after", after.Select(r => (object?)r).ToList());
                Check("经验指引", "guidance", DirectorLearning.CompileGuidance(after, store));
                var findings = ((List<object?>)rendered["findings"]!).OfType<Dictionary<string, object?>>().ToList();
                Check("失败归因", "matches", after.Select(m => (object?)DirectorLearning.MatchesRenderFailure(m, findings)).ToList());
                Check("表", "tables", Tables(store));
            }
            finally
            {
                Delete(folder);
            }
        }
        bad.AssertNone();
    }
}
