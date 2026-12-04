using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Subtitles;
using SmartCut.Llm;

namespace SmartCut.Tests;

/// <summary>
/// Subtitle proofreading and caption edge refinement against Python (tools/golden/g_proofread.py):
/// accept_correction with the pinyin table, parse_batch, the batch prompts, select_entries,
/// correct_texts and correct_rows with the scripted stand-in model, refine_caption_segments.
/// </summary>
public class ProofreadGoldenTests
{
    private static IEnumerable<JsonElement> Cases(string fn) =>
        GoldenData.Cases("proofread").Where(c => c.GetProperty("fn").GetString() == fn);

    private static object? Obj(JsonElement e) => GoldenData.ToObject(e);

    private const string Table = "六氟化铀 ← 六伏化油、六幅化油\n子枫 ← 子凤\n富硅岩燃料\n量子锭 ← 量子定";

    private static readonly List<KbEntry> Kb =
    [
        new("六氟化铀", ["六伏化油", "六幅化油"], "03_材料化学"), new("熔炉", ["融炉"], "02_机器设备"),
        new("钻石镐", ["钻石搞"], "02_机器设备"), new("哈喽", [], "05_口头语"), new("富硅岩燃料", ["含氟硅岩燃料"], "03_材料化学"),
        new("子枫", ["子凤"], "自定义"), new("单", ["丹"], "07_单位与符号"),
    ];

    private static readonly string[] Mutated =
    [
        "六氟化铀做出来了", "这个东锡", "你们去挖矿", "做四个", "她说：好的", "放在这里吧。", "量子锭", "这里是融炉", "常度不够",
        "律色的方块", "我先去吧", "子枫来了", "饿那个", "一二三四五", "机器怀了", "抱歉，这个", "用钻石搞", "A3", "好", "冬西",
    ];

    /// <summary>g_proofread._Server.complete: answers by the prompt's length; every fifth length a malformed answer.</summary>
    private static Func<string, int, string> Server(List<object?> prompts) => (prompt, tokens) =>
    {
        prompts.Add(new Dictionary<string, object?> { ["prompt"] = prompt, ["n_predict"] = (long)tokens });
        string body = prompt.Split("【待校对（只输出这些编号）】\n", 2)[1].Split("\n\n", 2)[0];
        int count = body.Count(ch => ch == '\n') + 1;
        if (prompt.Length % 5 == 0)
        {
            return "格式不对";
        }
        return string.Join("\n", Enumerable.Range(0, count).Select(k => $"{k + 1}. {Mutated[(prompt.Length + k) % Mutated.Length]}"));
    };

    private static void Same(Mismatches bad, string label, object? want, object? got)
    {
        string w = PyJson.DumpsCanonical(want), g = PyJson.DumpsCanonical(got);
        bad.Check(w == g, () => $"{label}\n{GoldenData.FirstDifference(w, g)}");
    }

    private static List<(int, string)> Items(JsonElement rows) => rows.EnumerateArray().Select(r => (r[0].GetInt32(), r[1].GetString()!)).ToList();

    [Fact]
    public void AcceptanceMatchesPython()
    {
        var bad = new Mismatches("proofread/accept");
        foreach (JsonElement c in Cases("accept"))
        {
            List<(string Wrong, string Right)> pairs = ProofreadRules.KnownPairsFromTable(GoldenData.Str(c, "table"));
            foreach (JsonElement row in c.GetProperty("rows").EnumerateArray())
            {
                string old = GoldenData.Str(row, "old"), corrected = GoldenData.Str(row, "new");
                bad.Check(ProofreadRules.CorrectionViolation(old, corrected, pairs) == GoldenData.Str(row, "violation"), () => $"correction_violation({old}, {corrected})");
                bad.Check(Proofreader.AcceptCorrection(old, corrected, pairs) == row.GetProperty("plain").GetBoolean(), () => $"accept_correction({old}, {corrected})");
                bad.Check(Proofreader.AcceptCorrection(old, corrected, pairs, true) == row.GetProperty("homophone").GetBoolean(),
                    () => $"accept_correction({old}, {corrected}, allow_homophone=True)");
            }
            foreach (JsonElement row in c.GetProperty("parses").EnumerateArray())
            {
                List<string>? got = Proofreader.ParseBatch(GoldenData.Str(row, "raw"), row.GetProperty("n").GetInt32());
                Same(bad, $"parse_batch({GoldenData.Str(row, "raw")})", Obj(row.GetProperty("result")), got?.Select(s => (object?)s).ToList());
            }
        }
        bad.AssertNone();
    }

    [Fact]
    public void BatchPromptsMatchPython()
    {
        var bad = new Mismatches("proofread/batch");
        foreach (JsonElement c in Cases("batch"))
        {
            var items = Items(c.GetProperty("items"));
            var before = Items(c.GetProperty("before"));
            var after = Items(c.GetProperty("after"));
            bad.Check(Proofreader.BuildBatch(items, Table, before, after) == GoldenData.Str(c, "plain"), () => "build_batch 不同");
            var (prompt, hits, used) = Proofreader.BuildBatchKb(items, Kb, before, after);
            bad.Check(prompt == GoldenData.Str(c, "kb"), () => $"build_batch_kb 不同：\n{GoldenData.Str(c, "kb")}\nC#：\n{prompt}");
            bad.Check(hits == c.GetProperty("hits").GetInt32() && used == c.GetProperty("used").GetInt32(), () => $"build_batch_kb 命中 {hits}/{used}");
            var (chosen, used2) = Proofreader.SelectEntries(before.Concat(items).Concat(after).Select(r => r.Item2).ToList(), Kb);
            Same(bad, "select_entries", Obj(c.GetProperty("chosen")),
                chosen.Select(e => (object?)new List<object?> { e.Right, e.Wrongs.Select(w => (object?)w).ToList(), e.Category }).ToList());
            bad.Check(used2 == c.GetProperty("used2").GetInt32(), () => "select_entries 用字数不同");
        }
        bad.AssertNone();
    }

    [Fact]
    public void CorrectionPassMatchesPython()
    {
        var bad = new Mismatches("proofread/correct_texts");
        foreach (JsonElement c in Cases("correct"))
        {
            var items = Items(c.GetProperty("items"));
            var prompts = new List<object?>();
            var logs = new List<string>();
            // The batch size is not recorded: it is the first prompt's item count unless a malformed answer split it.
            foreach (int size in new[] { 8, 16, 4 })
            {
                foreach (int context in new[] { 4, 0, 2 })
                {
                    prompts.Clear();
                    logs.Clear();
                    var (changes, lowconf) = Proofreader.CorrectTexts(items, Table, Server(prompts), size,
                        c.GetProperty("kb").GetBoolean() ? Kb : null, context, true, logs.Add, logs.Add);
                    if (PyJson.DumpsCanonical(prompts) == PyJson.DumpsCanonical(Obj(c.GetProperty("prompts"))))
                    {
                        Same(bad, $"changes（每批 {size}）", Obj(c.GetProperty("changes")), changes.ToDictionary(p => p.Key.ToString(), p => (object?)p.Value));
                        Same(bad, $"lowconf（每批 {size}）", Obj(c.GetProperty("lowconf")), lowconf.ToDictionary(p => p.Key.ToString(), p => (object?)p.Value));
                        Same(bad, $"日志（每批 {size}）", Obj(c.GetProperty("logs")), logs.Select(l => (object?)l).ToList());
                        goto found;
                    }
                }
            }
            bad.Check(false, () => $"correct_texts {items.Count} 句：没有一种批大小/上下文得到和 Python 一样的提示词序列");
        found:;
        }
        foreach (JsonElement c in Cases("rows"))
        {
            var rows = ((List<object?>)Obj(c.GetProperty("rows"))!).OfType<Dictionary<string, object?>>().ToList();
            var prompts = new List<object?>();
            var logs = new List<string>();
            Proofreader.CorrectRows(rows, Table, Kb, Server(prompts), logs.Add);
            Same(bad, "correct_rows 结果", Obj(c.GetProperty("result")), rows.Select(r => (object?)r).ToList());
            Same(bad, "correct_rows 提示词", Obj(c.GetProperty("prompts")), prompts);
            Same(bad, "correct_rows 日志", Obj(c.GetProperty("logs")), logs.Select(l => (object?)l).ToList());
        }
        bad.AssertNone();
    }

    [Fact]
    public void CaptionRefinementMatchesPython()
    {
        var bad = new Mismatches("proofread/refine_caption_segments");
        foreach (JsonElement c in Cases("caption"))
        {
            float[] audio = TransitionGoldenTests.MakePcm(c.GetProperty("seed").GetInt64(), c.GetProperty("blocks")).Select(v => v / 32768f).ToArray();
            var segments = c.GetProperty("segments").EnumerateArray().Select(r => new Caption(r[0].GetDouble(), r[1].GetDouble(), r[2].GetString()!)).ToList();
            var evidence = (List<object?>)Obj(c.GetProperty("evidence"))!;
            var refined = CaptionBounds.Refine(audio, segments, evidence, Obj(c.GetProperty("tracks")));
            string? d = DirectorAudioGoldenTests.Near(Obj(c.GetProperty("refined")), refined.Select(r => (object?)new List<object?> { r.Start, r.End }).ToList(), 1e-9);
            bad.Check(d is null, () => $"seed={c.GetProperty("seed")}：{d}");
        }
        bad.AssertNone();
    }
}
