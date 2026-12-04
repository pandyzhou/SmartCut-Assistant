using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Tests;

/// <summary>
/// The seam picker against Python (tools/golden/g_seam.py): the one-sided measures and
/// seam_axes, refine_to_valley, sentence_edges, pick_cuts with and without the scripted
/// stand-in model, longchain's questions and answer parsing, and the text marks.
/// </summary>
public class SeamGoldenTests
{
    private static readonly string[] Answers =
    [
        "结果：通\n理由：话题连贯\n缺口：无", "结果：勉强\n理由：略有跳跃\n缺口：一点背景",
        "结果：断\n理由：话题跳了\n缺口：前因", "我觉得是断的", "勉强能接上", "通顺", "看不出来",
    ];

    /// <summary>g_seam.scripted_answer: the stand-in model answers by the question's length.</summary>
    internal static string ScriptedAnswer(string question) => Answers[question.Length % Answers.Length];

    private static IEnumerable<JsonElement> Cases(string fn) =>
        GoldenData.Cases("seam").Where(c => c.GetProperty("fn").GetString() == fn);

    private static object? Obj(JsonElement e) => GoldenData.ToObject(e);

    private static float[] Audio(JsonElement c) =>
        TransitionGoldenTests.MakePcm(c.GetProperty("seed").GetInt64(), c.GetProperty("blocks")).Select(s => s / 32768f).ToArray();

    private static List<object?> Floats(float[] values) => values.Select(v => (object?)(double)v).ToList();

    private static void Near(Mismatches bad, string label, JsonElement want, object? got, double tolerance)
    {
        string? d = DirectorAudioGoldenTests.Near(Obj(want), got, tolerance);
        bad.Check(d is null, () => $"{label}：{d}");
    }

    [Fact]
    public void MeasuresMatchPython()
    {
        var bad = new Mismatches("seam/measures");
        foreach (JsonElement c in Cases("measures"))
        {
            float[] audio = Audio(c);
            string label = $"seed={c.GetProperty("seed")}";
            foreach (JsonElement p in c.GetProperty("points").EnumerateArray())
            {
                double t = GoldenData.Num(p, "t"), win = GoldenData.Num(p, "win");
                string at = $"{label} t={Py.Repr(t)} win={Py.Repr(win)}";
                Near(bad, at + " db_at", p.GetProperty("db_at"), SeamPicker.DbAt(audio, t, win: win), 1e-6);
                Near(bad, at + " tone_at", p.GetProperty("tone_at"), SeamPicker.ToneAt(audio, t, win: win), 1e-6);
                Near(bad, at + " side_db", p.GetProperty("side_db"), new List<object?> { SeamPicker.SideDb(audio, t, true), SeamPicker.SideDb(audio, t, false) }, 1e-6);
                Near(bad, at + " side_tone", p.GetProperty("side_tone"), new List<object?> { SeamPicker.SideTone(audio, t, true), SeamPicker.SideTone(audio, t, false) }, 1e-6);
                Near(bad, at + " side_shape", p.GetProperty("side_shape"),
                    new List<object?> { Floats(SeamPicker.SideShape(audio, t, true)), Floats(SeamPicker.SideShape(audio, t, false)) }, 1e-4);
                Near(bad, at + " shape_at", p.GetProperty("shape_at"), Floats(SeamPicker.ShapeAt(audio, t)), 1e-4);
            }
            foreach (JsonElement a in c.GetProperty("axes").EnumerateArray())
            {
                double left = GoldenData.Num(a, "left"), right = GoldenData.Num(a, "right");
                Near(bad, $"{label} seam_axes({Py.Repr(left)}, {Py.Repr(right)})", a.GetProperty("axes"), SeamPicker.SeamAxes(audio, left, right), 1e-9);
            }
            foreach (JsonElement v in c.GetProperty("valleys").EnumerateArray())
            {
                double t = GoldenData.Num(v, "t");
                double? lo = v.GetProperty("lo").ValueKind == JsonValueKind.Number ? v.GetProperty("lo").GetDouble() : null;
                double? hi = v.GetProperty("hi").ValueKind == JsonValueKind.Number ? v.GetProperty("hi").GetDouble() : null;
                var (vt, vdb) = SeamPicker.RefineToValley(audio, t, lo: lo, hi: hi);
                Near(bad, $"{label} refine_to_valley({Py.Repr(t)})", v.GetProperty("result"), new List<object?> { vt, vdb }, 1e-9);
            }
        }
        bad.AssertNone();
    }

    [Fact]
    public void SentenceEdgesMatchPython()
    {
        var bad = new Mismatches("seam/sentence_edges");
        foreach (JsonElement c in Cases("measures"))
        {
            var segments = (List<object?>)Obj(c.GetProperty("segments"))!;
            List<object?> got = SeamPicker.SentenceEdges(segments).Select(e => (object?)e.ToPython()).ToList();
            Near(bad, "sentence_edges", c.GetProperty("edges"), got, 0);
        }
        bad.AssertNone();
    }

    [Fact]
    public void PickCutsMatchesPython()
    {
        var bad = new Mismatches("seam/pick_cuts");
        foreach (JsonElement c in Cases("pick"))
        {
            float[] audio = Audio(c);
            var segments = (List<object?>)Obj(c.GetProperty("segments"))!;
            List<Interval>? words = c.GetProperty("words").ValueKind == JsonValueKind.Array
                ? c.GetProperty("words").EnumerateArray().Select(w => new Interval(GoldenData.Num(w, "start"), GoldenData.Num(w, "end"))).ToList()
                : null;
            var gaps = c.GetProperty("gaps").EnumerateArray().Select(g => (g[0].GetDouble(), g[1].GetDouble())).ToList();
            var questions = new List<object?>();
            Func<string, string, string>? chat = c.GetProperty("server").GetBoolean()
                ? (system, user) =>
                {
                    questions.Add(new Dictionary<string, object?> { ["system"] = system, ["user"] = user, ["max_tokens"] = 120L });
                    if (user.Length % 11 == 0)
                    {
                        throw new InvalidOperationException("连接被重置");
                    }
                    return ScriptedAnswer(user);
                }
                : null;
            var cuts = SeamPicker.PickCuts(segments, audio, gaps, words, chat);
            string label = $"seed={c.GetProperty("seed")} 模型={c.GetProperty("server")}";
            Near(bad, label + " 切点", c.GetProperty("cuts"), cuts.Select(r => (object?)r).ToList(), 1e-9);
            Near(bad, label + " 问模型的问题", c.GetProperty("questions"), questions, 0);
        }
        bad.AssertNone();
    }

    [Fact]
    public void LongchainMatchesPython()
    {
        var bad = new Mismatches("seam/longchain");
        foreach (JsonElement c in Cases("longchain"))
        {
            string raw = GoldenData.Str(c, "raw"), before = GoldenData.Str(c, "before"), after = GoldenData.Str(c, "after"), level = GoldenData.Str(c, "level");
            string question = Longchain.BuildQuestion(before, "（中间省略）", after, level);
            bad.Check(question == GoldenData.Str(c, "question"), () => $"build_question 不同：\n{GoldenData.Str(c, "question")}\nC#：\n{question}");
            var result = Longchain.Judge(before, "（中间省略）", after, level, (_, _) => raw);
            Near(bad, $"judge({raw})", c.GetProperty("result"), result, 0);
        }
        foreach (JsonElement c in Cases("levels"))
        {
            foreach (JsonElement row in c.GetProperty("rows").EnumerateArray())
            {
                double? seconds = row[0].ValueKind == JsonValueKind.Number ? row[0].GetDouble() : null;
                bad.Check(Longchain.LevelForRemoved(seconds) == row[1].GetString(), () => $"level_for_removed({row[0]})");
            }
            bad.Check(Longchain.System == GoldenData.Str(c, "system"), () => "longchain.SYSTEM 不同");
            string clip = Longchain.BuildQuestion(string.Concat(Enumerable.Repeat("a\nb", 400)), new string('c', 500), "", "sentence");
            bad.Check(clip == GoldenData.Str(c, "clip"), () => "build_question 截断不同");
        }
        bad.AssertNone();
    }

    [Fact]
    public void AnnotationMatchesPython()
    {
        var bad = new Mismatches("seam/annotate");
        foreach (JsonElement c in Cases("annotate"))
        {
            foreach (JsonElement row in c.GetProperty("rows").EnumerateArray())
            {
                string text = row[0].GetString()!;
                bad.Check(TextMarks.Annotate(text) == row[1].GetString(), () => $"_annotate({text})：Python {row[1].GetString()}，C# {TextMarks.Annotate(text)}");
            }
            var sentences = new List<(double, double, string)> { (0.0, 1.0, "一"), (1.5, 2.0, "二"), (3.0, 4.0, "三") };
            foreach (JsonElement row in c.GetProperty("texts_around").EnumerateArray())
            {
                var (b, a) = SeamPicker.TextsAround(sentences, row[0].GetDouble(), row[1].GetDouble());
                bad.Check(b == row[2][0].GetString() && a == row[2][1].GetString(), () => $"_texts_around({row[0]}, {row[1]})");
            }
            var (semantic, axes) = SeamPicker.CandidateRank(Path.Combine(AppContext.BaseDirectory, "no-such-home"));
            bad.Check(GoldenData.Same(semantic, c.GetProperty("rank")[0].GetDouble()) && GoldenData.Same(axes, c.GetProperty("rank")[1].GetDouble()),
                () => "candidate_rank 不同");
        }
        bad.AssertNone();
    }
}
