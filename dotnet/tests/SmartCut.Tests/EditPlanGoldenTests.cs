using System.Text;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Tests;

/// <summary>EditPlan against edit_plan.py: canonical JSON, hashes, plans, artifact paths and files.</summary>
public class EditPlanGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("edit_plan");
        foreach (JsonElement c in GoldenData.Cases("edit_plan"))
        {
            string fn = c.GetProperty("fn").GetString()!;
            switch (fn)
            {
                case "canonical":
                {
                    object? value = GoldenData.ToObject(c.GetProperty("value"));
                    string want = c.GetProperty("text").GetString()!;
                    string got = GoldenData.Try(() => EditPlan.CanonicalText(value));
                    bad.Check(got == want, () => $"canonical_bytes({c.GetProperty("value").GetRawText()})\n{GoldenData.FirstDifference(want, got)}");
                    string sha = GoldenData.Try(() => EditPlan.Sha256Value(value));
                    bad.Check(sha == c.GetProperty("sha").GetString(), () => $"sha256_value({c.GetProperty("value").GetRawText()}) 应为 {c.GetProperty("sha")}，C# 得到 {sha}");
                    break;
                }
                case "config_fingerprint":
                {
                    object? config = GoldenData.ToObject(c.GetProperty("config"));
                    string got = EditPlan.ConfigFingerprint(config);
                    bad.Check(got == c.GetProperty("result").GetString(), () => $"config_fingerprint 应为 {c.GetProperty("result")}，C# 得到 {got}");
                    break;
                }
                case "build_plan":
                {
                    var source = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("source"))!;
                    var args = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("args"))!;
                    Dictionary<string, object?> plan = EditPlan.Build(
                        source, (string)args["mode"]!, (string)args["level"]!,
                        config: args.GetValueOrDefault("config"),
                        semanticSpans: args.GetValueOrDefault("semantic_spans"),
                        refinedSpans: args.GetValueOrDefault("refined_spans"),
                        directorModifications: args.GetValueOrDefault("director_modifications"),
                        finalRenderSpans: args.GetValueOrDefault("final_render_spans"),
                        evidence: args.GetValueOrDefault("evidence"),
                        versions: args.GetValueOrDefault("versions"));
                    ComparePlan(bad, "build_plan", c.GetProperty("plan"), plan);
                    break;
                }
                case "extend_plan":
                {
                    var plan = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("plan"))!;
                    var changes = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("changes"))!;
                    ComparePlan(bad, "extend_plan", c.GetProperty("result"), EditPlan.Extend(plan, changes));
                    break;
                }
                case "extend_plan_error":
                {
                    var plan = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("plan"))!;
                    var changes = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("changes"))!;
                    string got = GoldenData.Try(() => PyJson.Dumps(EditPlan.Extend(plan, changes)));
                    string want = $"<ArgumentException: {c.GetProperty("error").GetString()}>";
                    bad.Check(got == want, () => $"extend_plan 非法字段应报 {want}，C# 得到 {got}");
                    break;
                }
                case "artifact_path":
                {
                    var plan = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("plan"))!;
                    string stage = c.GetProperty("stage").GetString()!;
                    string got = GoldenData.Try(() => EditPlan.ArtifactPath(c.GetProperty("index_dir").GetString()!, stage, plan));
                    string want = c.GetProperty("result").GetString()!;
                    bad.Check(got == want, () => $"artifact_path(stage={stage}) 应为 {want}，C# 得到 {got}");
                    break;
                }
                case "write_artifact":
                {
                    var plan = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("plan"))!;
                    string stage = c.GetProperty("stage").GetString()!;
                    string? task = c.GetProperty("task_id").ValueKind == JsonValueKind.String ? c.GetProperty("task_id").GetString() : null;
                    using var folder = new TempFolder();
                    string path = EditPlan.WriteArtifact(folder.Path, stage, plan, task, GoldenData.Number(c.GetProperty("created_at_unix")));
                    string name = Path.GetRelativePath(folder.Path, path);
                    bad.Check(name == c.GetProperty("name").GetString(), () => $"write_artifact 文件名应为 {c.GetProperty("name")}，C# 得到 {name}");
                    string want = c.GetProperty("text").GetString()!;
                    string got = Encoding.UTF8.GetString(File.ReadAllBytes(path));
                    bad.Check(got == want, () => $"write_artifact({stage}) 文件内容\n{GoldenData.FirstDifference(want, got)}");
                    // Writing the same plan again is a no-op, whatever the time.
                    string again = EditPlan.WriteArtifact(folder.Path, stage, plan, "other", 1.0);
                    bad.Check(again == path && Encoding.UTF8.GetString(File.ReadAllBytes(path)) == want, () => "同一计划再次写入不应改动文件");
                    break;
                }
                case "source_fingerprint":
                {
                    string media = Path.Combine(GoldenData.Dir, "media", c.GetProperty("name").GetString()!);
                    Dictionary<string, object?> info = EditPlan.SourceFingerprint(media);
                    bad.Check((string)info["sha256"]! == c.GetProperty("sha256").GetString() && (long)info["size"]! == c.GetProperty("size").GetInt64()
                              && (string)info["algorithm"]! == c.GetProperty("algorithm").GetString(),
                        () => $"source_fingerprint({c.GetProperty("name")}) 应为 {c.GetProperty("sha256")}，C# 得到 {info["sha256"]}");
                    break;
                }
                default:
                    bad.Check(false, () => $"未知函数：{fn}");
                    break;
            }
        }
        bad.AssertNone();
    }

    private static void ComparePlan(Mismatches bad, string fn, JsonElement want, Dictionary<string, object?> got)
    {
        string wantText = PyJson.DumpsCanonical(GoldenData.ToObject(want));
        string gotText = PyJson.DumpsCanonical(got);
        bad.Check(wantText == gotText, () => $"{fn}\n{GoldenData.FirstDifference(wantText, gotText)}");
        bad.Check(PyJson.ToStr(want.GetProperty("plan_sha256")) == (string)got["plan_sha256"]!,
            () => $"{fn} plan_sha256 应为 {want.GetProperty("plan_sha256")}，C# 得到 {got["plan_sha256"]}");
    }

    [Fact]
    public void SourceFingerprintReusesTheCacheOnlyWhileSizeAndTimeMatch()
    {
        using var folder = new TempFolder();
        string media = Path.Combine(folder.Path, "素材.bin");
        File.WriteAllBytes(media, Encoding.ASCII.GetBytes("first version"));
        string cache = Path.Combine(folder.Path, "plans");
        Dictionary<string, object?> first = EditPlan.SourceFingerprint(media, cache);
        string cacheFile = Path.Combine(cache, "source.sha256.json");
        Assert.True(File.Exists(cacheFile));

        // A cache entry whose size and mtime still match is trusted as it is.
        string fake = new('f', 64);
        string text = File.ReadAllText(cacheFile).Replace((string)first["sha256"]!, fake);
        File.WriteAllText(cacheFile, text);
        Assert.Equal(fake, EditPlan.SourceFingerprint(media, cache)["sha256"]);

        // Change the file (size differs): the hash is computed again and the cache rewritten.
        File.WriteAllBytes(media, Encoding.ASCII.GetBytes("second, longer version"));
        Dictionary<string, object?> second = EditPlan.SourceFingerprint(media, cache);
        Assert.NotEqual(fake, second["sha256"]);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(media))), second["sha256"]);
        Assert.Contains((string)second["sha256"]!, File.ReadAllText(cacheFile), StringComparison.Ordinal);
    }

    [Fact]
    public void ACollidingPlanIsRefused()
    {
        using var folder = new TempFolder();
        Dictionary<string, object?> plan = EditPlan.Build(new Dictionary<string, object?> { ["path"] = "a" }, "gameplay", "medium");
        string path = EditPlan.WriteArtifact(folder.Path, "editor", plan, "t", 1.0);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"gameplay\"", "\"general\""));
        Assert.Throws<InvalidOperationException>(() => EditPlan.WriteArtifact(folder.Path, "editor", plan, "t", 2.0));
    }
}
