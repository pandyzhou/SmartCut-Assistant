using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Media;
using SmartCut.Pipeline;

namespace SmartCut.Tests;

/// <summary>
/// The C# editing steps against the real _WorkflowRun methods on a golden recording: the rule
/// editor, refine_boundaries and finalize_cut_points (silence trim, no-dialogue mask and the
/// boundary closure with waveform edges). Each step gets Python's input for that step, so a
/// difference points at one step. Also the editing configuration.
/// </summary>
public class PipelineGoldenTests
{
    [Fact]
    public void ConfigurationMatchesPython()
    {
        string? repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO");
        var bad = new Mismatches("pipeline");
        foreach (JsonElement c in GoldenData.Cases("pipeline"))
        {
            switch (c.GetProperty("fn").GetString())
            {
                case "default_conf":
                    CompareJson(bad, "DEFAULT_CONF", c.GetProperty("conf"), EditConfig.Defaults());
                    break;
                case "editor_conf":
                {
                    if (string.IsNullOrEmpty(repo))
                    {
                        Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_REPO");
                        break;
                    }
                    string? mode = c.GetProperty("mode").ValueKind == JsonValueKind.String ? c.GetProperty("mode").GetString() : null;
                    Dictionary<string, object?> conf = EditConfig.ForEditor(repo, mode);
                    CompareJson(bad, $"editor conf({mode})", c.GetProperty("conf"), conf);
                    bad.Check(EditPlan.ConfigFingerprint(conf) == c.GetProperty("fingerprint").GetString(), () => $"config_fingerprint({mode}) 不同");
                    bad.Check(EditConfig.NormalizeMode(mode) == c.GetProperty("normalized").GetString(), () => $"normalize({mode}) 应为 {c.GetProperty("normalized")}");
                    bad.Check(EditConfig.ModeLabel(mode) == c.GetProperty("label").GetString(), () => $"label({mode}) 应为 {c.GetProperty("label")}");
                    break;
                }
                case "load_conf":
                {
                    using var folder = new TempFolder();
                    string path = Path.Combine(folder.Path, "autocut.json");
                    File.WriteAllText(path, c.GetProperty("text").GetString());
                    CompareJson(bad, $"load_conf({c.GetProperty("text").GetString()})", c.GetProperty("result"), EditConfig.LoadConf(path));
                    break;
                }
            }
        }
        bad.AssertNone();
    }

    [Fact]
    public void EditingChainMatchesPython()
    {
        string? ffmpeg = Environment.GetEnvironmentVariable("SMARTCUT_FFMPEG");
        if (string.IsNullOrEmpty(ffmpeg))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_FFMPEG");
            return;
        }
        string media = Path.Combine(GoldenData.Dir, "media", "obs.mkv");
        var bad = new Mismatches("pipeline");
        int chains = 0;
        foreach (JsonElement c in GoldenData.Cases("pipeline").Where(c => c.GetProperty("fn").GetString() == "chain"))
        {
            chains++;
            var data = new IndexData((Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("index"))!);
            double keep = GoldenData.Number(c.GetProperty("keep_ratio"));
            List<int>? tracks = c.GetProperty("tracks").ValueKind == JsonValueKind.Array
                ? c.GetProperty("tracks").EnumerateArray().Select(e => e.GetInt32()).ToList()
                : null;
            bool seam = c.TryGetProperty("seam", out JsonElement seamFlag) && seamFlag.ValueKind == JsonValueKind.True;
            string label = $"说话轨 {c.GetProperty("speech_track")} 保留 {keep} 音轨 {c.GetProperty("tracks").GetRawText()}{(seam ? " 接缝重选" : "")}";
            List<int> selected = data.SelectedTracks(tracks);
            var wantSelected = c.GetProperty("selected").EnumerateArray().Select(e => e.GetInt32()).ToList();
            bad.Check(selected.SequenceEqual(wantSelected), () => $"{label}：selected_tracks 应为 [{string.Join(", ", wantSelected)}]，C# 得到 [{string.Join(", ", selected)}]");

            List<Interval> editor = CutSteps.RuleEditorSpans(data, keep);
            CompareSpans(bad, $"{label}：规则剪辑", c.GetProperty("editor"), editor);

            using var audio = new AudioEvidence(media, selected, ffmpeg);
            var (refined, _, summary) = CutSteps.RefineBoundaries(
                data, GoldenData.Spans(c.GetProperty("editor")), c.GetProperty("seed").GetString(), audio, selected);
            CompareSpans(bad, $"{label}：边界精修", c.GetProperty("refined"), refined);
            CompareJson(bad, $"{label}：边界摘要", c.GetProperty("summary"), summary);

            var logs = new List<string>();
            var (final, cutFinal) = CutSteps.FinalizeCutPoints(
                data, GoldenData.Spans(c.GetProperty("refined")), keep, audio, selected, logs,
                seam: new SeamOptions(seam, (_, user) => SeamGoldenTests.ScriptedAnswer(user), null, (0.7, 0.3)));
            string pythonLogs = string.Join("\n", c.GetProperty("logs").EnumerateArray().Select(e => e.GetString()));
            CompareSpans(bad, $"{label}：切点定稿\nPython 日志：\n{pythonLogs}\nC# 日志：\n{string.Join("\n", logs)}", c.GetProperty("final"), final);
            var want = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("cut_final"))!;
            string wantText = PyJson.DumpsCanonical(want);
            string gotText = PyJson.DumpsCanonical(cutFinal);
            bad.Check(wantText == gotText, () => $"{label}：cut_final\n{GoldenData.FirstDifference(wantText, gotText)}");
        }
        Assert.True(chains > 0, "golden 数据里没有剪辑链用例（g_media 的 obs.mkv 没生成？）");
        bad.AssertNone();
    }

    private static void CompareSpans(Mismatches bad, string label, JsonElement want, IReadOnlyList<Interval> got)
    {
        List<Interval> expected = GoldenData.Spans(want);
        bad.Check(GoldenData.SameSpans(expected, got), () => $"{label}\n  Python：{GoldenData.Show(expected)}\n  C#    ：{GoldenData.Show(got)}");
    }

    private static void CompareJson(Mismatches bad, string label, JsonElement want, object? got)
    {
        string wantText = PyJson.DumpsCanonical(GoldenData.ToObject(want));
        string gotText = PyJson.DumpsCanonical(got);
        bad.Check(wantText == gotText, () => $"{label}\n{GoldenData.FirstDifference(wantText, gotText)}");
    }
}
