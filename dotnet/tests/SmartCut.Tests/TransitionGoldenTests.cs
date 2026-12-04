using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Render;
using SmartCut.Pipeline;

namespace SmartCut.Tests;

/// <summary>
/// The transition role and the segmented renderer against Python (tools/golden/g_transitions.py):
/// picture distances and shot cuts, the seam judge, the transition stage, the seam audio
/// prechecks, the render layout and the per-piece FFmpeg commands.
/// </summary>
public class TransitionGoldenTests
{
    private const string Ff = "C:\\SmartCut\\bin\\ffmpeg.exe";
    private const string Src = "D:\\录像\\素材 01.mkv";
    private const string Out = "D:\\导出\\p00001.mp4";

    private static IEnumerable<JsonElement> Cases(string fn) =>
        GoldenData.Cases("transitions").Where(c => c.GetProperty("fn").GetString() == fn);

    private static BgrFrame Frame(JsonElement image, int width, int height) =>
        new(width, height, Convert.FromBase64String(image.GetString()!));

    private static Dictionary<string, object?> Map(JsonElement e) => (Dictionary<string, object?>)GoldenData.ToObject(e)!;

    private static string Canon(object? value) => PyJson.DumpsCanonical(value);

    [Fact]
    public void HistogramDistanceMatchesOpenCv()
    {
        var bad = new Mismatches("transitions/hist_distance");
        foreach (JsonElement c in Cases("hist_distance"))
        {
            int w = c.GetProperty("w").GetInt32(), h = c.GetProperty("h").GetInt32();
            BgrFrame? a = c.GetProperty("a").ValueKind == JsonValueKind.String ? Frame(c.GetProperty("a"), w, h) : null;
            BgrFrame? b = c.GetProperty("b").ValueKind == JsonValueKind.String ? Frame(c.GetProperty("b"), w, h) : null;
            double got = FrameHistograms.Distance(a, b);
            double want = GoldenData.Num(c, "result");
            bad.Check(Math.Abs(got - want) <= 1e-9, () => $"_hist_distance 应为 {Py.Repr(want)}，C# 得到 {Py.Repr(got)}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void ShotBoundariesMatchPython()
    {
        var bad = new Mismatches("transitions/shot_boundaries");
        foreach (JsonElement c in Cases("shot_boundaries"))
        {
            int w = c.GetProperty("w").GetInt32(), h = c.GetProperty("h").GetInt32();
            double fps = GoldenData.Num(c, "fps");
            var histograms = c.GetProperty("frames").EnumerateArray().Select(f => FrameHistograms.Colour(Frame(f, w, h))).ToList();
            var times = Enumerable.Range(0, histograms.Count).Select(i => i / fps).ToList();
            List<double> got = FrameHistograms.ShotBoundaries(times, histograms, GoldenData.Num(c, "thr"));
            List<double> want = GoldenData.Numbers(c.GetProperty("cuts"));
            bad.Check(got.SequenceEqual(want), () => $"shot_boundaries 应为 [{string.Join(", ", want)}]，C# 得到 [{string.Join(", ", got)}]");
        }
        bad.AssertNone();
    }

    private static (List<BgrFrame> Pool, int W, int H) Pool()
    {
        JsonElement c = Cases("pool").Single();
        int w = c.GetProperty("w").GetInt32(), h = c.GetProperty("h").GetInt32();
        return (c.GetProperty("images").EnumerateArray().Select(i => Frame(i, w, h)).ToList(), w, h);
    }

    /// <summary>The recorded frame lookup: every time the judge asked for, with the pool picture Python handed back.</summary>
    private static Func<IReadOnlyList<double>, IReadOnlyDictionary<double, BgrFrame?>> Frames(JsonElement rows, List<BgrFrame> pool, Mismatches bad, string label)
    {
        var recorded = new Dictionary<double, BgrFrame?>();
        foreach (JsonElement row in rows.EnumerateArray())
        {
            recorded[GoldenData.Number(row[0])] = row[1].ValueKind == JsonValueKind.Number ? pool[row[1].GetInt32()] : null;
        }
        return times =>
        {
            bad.Check(times.Order().SequenceEqual(recorded.Keys.Order()),
                () => $"{label} 取帧时间应为 [{string.Join(", ", recorded.Keys.Order())}]，C# 要的是 [{string.Join(", ", times)}]");
            return recorded;
        };
    }

    private static List<Interval> Runs(JsonElement rows) =>
        rows.EnumerateArray().Select(r => new Interval(GoldenData.Number(r[0]), GoldenData.Number(r[1]))).ToList();

    [Fact]
    public void JudgeMatchesPython()
    {
        var (pool, _, _) = Pool();
        var bad = new Mismatches("transitions/judge");
        foreach (JsonElement c in Cases("judge"))
        {
            List<Interval> spans = GoldenData.Spans(c.GetProperty("spans"));
            string label = $"judge {GoldenData.Str(c, "conf_name")} spans={spans.Count}";
            List<Seam> seams = Transitions.Judge(spans, Frames(c.GetProperty("frames"), pool, bad, label),
                GoldenData.Numbers(c.GetProperty("shots")), Runs(c.GetProperty("runs")), Map(c.GetProperty("conf")));
            string want = Canon(GoldenData.ToObject(c.GetProperty("seams")));
            string got = Canon(seams.Select(s => (object?)s.ToPython()).ToList());
            bad.Check(got == want, () => $"{label}\n{GoldenData.FirstDifference(want, got)}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void TransitionStageMatchesPython()
    {
        var (pool, _, _) = Pool();
        var bad = new Mismatches("transitions/stage");
        foreach (JsonElement c in Cases("stage"))
        {
            List<Interval> spans = GoldenData.Spans(c.GetProperty("spans"));
            string label = $"stage spans={spans.Count}";
            var conf = Map(c.GetProperty("conf"));
            var data = new IndexData(Map(c.GetProperty("data")));
            List<Seam> seams = Transitions.Judge(spans, Frames(c.GetProperty("frames"), pool, bad, label),
                GoldenData.Numbers(c.GetProperty("shots")), data.SpeechRuns(), conf);
            var logs = new List<string>();
            var kinds = Transitions.Direct(seams, spans, (List<object?>)GoldenData.ToObject(c.GetProperty("directives"))!,
                data.Words().Select(w => w.Span).ToList(), conf, logs.Add);
            string want = Canon(GoldenData.ToObject(c.GetProperty("seams")));
            string got = Canon(seams.Select(s => (object?)s.ToPython()).ToList());
            bad.Check(got == want, () => $"{label} 接缝\n{GoldenData.FirstDifference(want, got)}");
            var wantKinds = c.GetProperty("kinds").EnumerateObject().Select(p => $"{p.Name}={p.Value.GetInt64()}");
            bad.Check(wantKinds.SequenceEqual(kinds.Select(k => $"{k.Key}={k.Value}")),
                () => $"{label} 计数应为 {c.GetProperty("kinds").GetRawText()}，C# 得到 {Transitions.KindsRepr(kinds)}");
            var wantLogs = c.GetProperty("logs").EnumerateArray().Select(e => e.GetString()!).ToList();
            bad.Check(wantLogs.SequenceEqual(logs), () => $"{label} 日志应为\n{string.Join("\n", wantLogs)}\nC# 得到\n{string.Join("\n", logs)}");
        }
        bad.AssertNone();
    }

    /// <summary>make_pcm: an LCG through a one-pole integer smoother, scaled per block.</summary>
    internal static short[] MakePcm(long seed, JsonElement blocks)
    {
        long x = seed & 0xFFFFFFFF;
        long y = 0;
        var samples = new List<short>();
        foreach (JsonElement block in blocks.EnumerateArray())
        {
            long count = block[0].GetInt64(), amp = block[1].GetInt64(), smooth = block[2].GetInt64();
            for (long i = 0; i < count; i++)
            {
                x = ((1103515245L * x) + 12345) & 0xFFFFFFFF;
                long noise = ((x >> 16) & 0x7FFF) - 16384;
                y = FloorDiv(noise + (smooth * y), smooth + 1);
                samples.Add((short)Math.Clamp(FloorDiv(y * amp, 64), -32768, 32767));
            }
        }
        return samples.ToArray();
    }

    private static long FloorDiv(long a, long b) => (a / b) - (((a % b) != 0 && ((a < 0) != (b < 0))) ? 1 : 0);

    [Fact]
    public void PcmGeneratorMatchesPython()
    {
        JsonElement c = Cases("pcm").Single();
        short[] got = MakePcm(c.GetProperty("seed").GetInt64(), c.GetProperty("blocks"));
        long[] want = c.GetProperty("samples").EnumerateArray().Select(e => e.GetInt64()).ToArray();
        Assert.Equal(want, got.Select(s => (long)s).ToArray());
    }

    [Fact]
    public void SeamPrechecksMatchPython()
    {
        var bad = new Mismatches("transitions/precheck");
        var pcmCache = new Dictionary<string, short[]>();
        foreach (JsonElement c in Cases("precheck"))
        {
            string key = c.GetProperty("pcm_seed").GetRawText() + c.GetProperty("blocks").GetRawText().Length;
            if (!pcmCache.TryGetValue(key, out short[]? pcm))
            {
                pcm = MakePcm(c.GetProperty("pcm_seed").GetInt64(), c.GetProperty("blocks"));
                pcmCache[key] = pcm;
            }
            float[] Read(double start, double duration)
            {
                start = Py.Max(0.0, start);
                duration = Py.Max(0.0, duration);
                if (duration <= 0.0)
                {
                    return [];
                }
                long first = Py.RoundToInteger(start * 16000);
                long count = Py.RoundToInteger(duration * 16000);
                long from = Math.Min(first, pcm.Length), to = Math.Min(first + count, pcm.Length);
                return pcm[(int)from..(int)to].Select(s => s / 32768f).ToArray();
            }
            var conf = Map(c.GetProperty("conf"));
            var transition = conf.GetValueOrDefault("transition") as Dictionary<string, object?> ?? new Dictionary<string, object?>();
            var render = (Dictionary<string, object?>)conf["render"]!;
            var kinds = c.GetProperty("seams").EnumerateArray().ToDictionary(s => s.GetProperty("i").GetInt32(), s => s.GetProperty("kind").GetString()!);
            var data = new IndexData(Map(c.GetProperty("data")));
            var logs = new List<string>();
            SeamPrecheckResult got = SeamPrechecks.Run(GoldenData.Spans(c.GetProperty("work")), kinds, transition, render, Read,
                data.EvidenceWordTimes(), logs.Add);
            string label = $"precheck {GoldenData.Str(c, "conf_name")} seed={c.GetProperty("pcm_seed").GetRawText()}";
            string Rows(IReadOnlyDictionary<int, double> rows) => Canon(rows.OrderBy(p => p.Key).Select(p => (object?)new List<object?> { (long)p.Key, p.Value }).ToList());
            string wantGlue = Canon(GoldenData.ToObject(c.GetProperty("glue")));
            string wantCard = Canon(GoldenData.ToObject(c.GetProperty("card")));
            string wantTone = Canon(GoldenData.ToObject(c.GetProperty("tone")));
            string gotTone = Canon(got.Tone.OrderBy(p => p.Key).Select(p => (object?)new List<object?>
            {
                (long)p.Key, new List<object?> { p.Value.Head, p.Value.Tail },
            }).ToList());
            bad.Check(Rows(got.Glue) == wantGlue, () => $"{label} 胶合应为 {wantGlue}，C# 得到 {Rows(got.Glue)}");
            bad.Check(Rows(got.Cards) == wantCard, () => $"{label} 章节卡应为 {wantCard}，C# 得到 {Rows(got.Cards)}");
            bad.Check(gotTone == wantTone, () => $"{label} 音色 EQ 应为 {wantTone}，C# 得到 {gotTone}");
            var wantLogs = c.GetProperty("logs").EnumerateArray().Select(e => e.GetString()!).ToList();
            bad.Check(wantLogs.SequenceEqual(logs), () => $"{label} 日志应为\n{string.Join("\n", wantLogs)}\nC# 得到\n{string.Join("\n", logs)}");
        }
        bad.AssertNone();
    }

    private static Dictionary<int, double> Pairs(JsonElement rows) =>
        rows.EnumerateArray().ToDictionary(r => r[0].GetInt32(), r => GoldenData.Number(r[1]));

    [Fact]
    public void RenderLayoutMatchesPython()
    {
        var bad = new Mismatches("transitions/pieces");
        foreach (JsonElement c in Cases("pieces"))
        {
            List<Interval> spans = GoldenData.Spans(c.GetProperty("spans"));
            var kinds = c.GetProperty("seams").EnumerateArray().ToDictionary(s => s.GetProperty("i").GetInt32(), s => s.GetProperty("kind").GetString()!);
            var tone = c.GetProperty("tone").EnumerateArray().ToDictionary(
                r => r[0].GetInt32(), r => (GoldenData.Number(r[1][0]), GoldenData.Number(r[1][1])));
            var prechecks = new SeamPrecheckResult(Pairs(c.GetProperty("glue")), Pairs(c.GetProperty("card")), tone);
            var render = Map(c.GetProperty("render"));
            RenderLayout layout = RenderLayout.Build(spans, kinds, Map(c.GetProperty("transition")), prechecks);
            string label = $"pieces spans={spans.Count} seams={c.GetProperty("seams").GetArrayLength()}";

            List<RenderPiece> want = RenderGoldenTests.Pieces(c.GetProperty("pieces"));
            bad.Check(want.SequenceEqual(layout.Pieces),
                () => $"{label} 片段应为\n{string.Join("\n", want)}\nC# 得到\n{string.Join("\n", layout.Pieces)}");
            bad.Check(layout.Crossfades == c.GetProperty("n_cross").GetInt32(), () => $"{label} 叠化数应为 {c.GetProperty("n_cross")}，C# 得到 {layout.Crossfades}");

            var (single, reason, log) = layout.Engine(render);
            bad.Check(single == c.GetProperty("single").GetBoolean() && reason == GoldenData.Str(c, "reason"),
                () => $"{label} 渲染引擎应为 {c.GetProperty("single")}/{GoldenData.Str(c, "reason")}，C# 得到 {single}/{reason}");
            var wantLog = c.GetProperty("logs").EnumerateArray().Select(e => e.GetString()!)
                .Where(l => l.StartsWith("开始渲染", StringComparison.Ordinal) || l.StartsWith("渲染引擎", StringComparison.Ordinal)).ToList();
            bad.Check(wantLog.SequenceEqual(log), () => $"{label} 日志应为\n{string.Join("\n", wantLog)}\nC# 得到\n{string.Join("\n", log)}");

            var (timeline, chapters, seamRows) = RenderLayout.Timeline(layout.Pieces);
            string wantTimeline = Canon(GoldenData.ToObject(c.GetProperty("timeline")));
            string gotTimeline = Canon(timeline.Select(r => (object?)new List<object?> { r.OutputStart, r.SourceStart, r.Duration }).ToList());
            bad.Check(gotTimeline == wantTimeline, () => $"{label} 时间轴\n{GoldenData.FirstDifference(wantTimeline, gotTimeline)}");
            string wantChapters = Canon(GoldenData.ToObject(c.GetProperty("chapter_ranges")));
            string gotChapters = Canon(chapters.Select(r => (object?)new List<object?> { r.Start, r.End }).ToList());
            bad.Check(gotChapters == wantChapters, () => $"{label} 章节卡区间应为 {wantChapters}，C# 得到 {gotChapters}");
            string wantSeams = Canon(GoldenData.ToObject(c.GetProperty("seam_kinds")));
            string gotSeams = Canon(seamRows.Select(r => (object?)new List<object?> { r.At, r.Kind }).ToList());
            bad.Check(gotSeams == wantSeams, () => $"{label} 接缝类型\n{GoldenData.FirstDifference(wantSeams, gotSeams)}");
            List<double> offsets = SmartCut.Media.Renderer.PieceOffsets(layout.Pieces);
            List<double> wantOffsets = GoldenData.Numbers(c.GetProperty("offsets"));
            bad.Check(offsets.SequenceEqual(wantOffsets), () => $"{label} 片段源起点应为 [{string.Join(", ", wantOffsets)}]，C# 得到 [{string.Join(", ", offsets)}]");
        }
        bad.AssertNone();
    }

    [Fact]
    public void SegmentCommandsMatchPython()
    {
        JsonElement setup = Cases("renders").Single();
        var renders = setup.GetProperty("renders").EnumerateObject().ToDictionary(p => p.Name, p => Map(p.Value));
        var kinds = Map(setup.GetProperty("kinds"));
        var bad = new Mismatches("transitions/piece_cmd");
        foreach (JsonElement c in Cases("piece_cmd"))
        {
            var render = renders[GoldenData.Str(c, "render_name")];
            RenderPiece piece = RenderGoldenTests.Pieces(JsonDocument.Parse($"[{c.GetProperty("piece").GetRawText()}]").RootElement)[0];
            List<int>? tracks = c.GetProperty("tracks").ValueKind == JsonValueKind.Array ? c.GetProperty("tracks").EnumerateArray().Select(e => e.GetInt32()).ToList() : null;
            List<string> hw = c.GetProperty("hw").EnumerateArray().Select(e => e.GetString()!).ToList();
            string? ass = c.GetProperty("ass").ValueKind == JsonValueKind.String ? c.GetProperty("ass").GetString() : null;
            string? scale = c.GetProperty("scale").ValueKind == JsonValueKind.String ? c.GetProperty("scale").GetString() : null;
            int fps = c.GetProperty("fps").GetInt32();
            string label = $"_piece_cmd {GoldenData.Str(c, "render_name")} {c.GetProperty("piece").GetRawText()} tracks={c.GetProperty("tracks").GetRawText()} hw={hw.Count} ass={ass} fps={fps}";
            var (command, duration) = SegmentCommand.Piece(Ff, Src, piece, Out, render, fps, scale, tracks, () => false, hw, ass, kinds);
            var want = c.GetProperty("command").EnumerateArray().Select(e => e.GetString()!).ToList();
            int i = 0;
            while (i < want.Count && i < command.Count && want[i] == command[i])
            {
                i++;
            }
            bad.Check(want.SequenceEqual(command), () => $"{label} 第 {i} 个参数不同（共 {want.Count}/{command.Count} 个）\n"
                + GoldenData.FirstDifference(i < want.Count ? want[i] : "<结束>", i < command.Count ? command[i] : "<结束>"));
            bad.Check(GoldenData.Same(duration, GoldenData.Num(c, "duration")), () => $"{label} 时长应为 {c.GetProperty("duration").GetRawText()}，C# 得到 {Py.Repr(duration)}");
        }
        JsonElement concat = Cases("concat_cmd").Single();
        var wantConcat = concat.GetProperty("command").EnumerateArray().Select(e => e.GetString()!).ToList();
        bad.Check(wantConcat.SequenceEqual(SegmentCommand.Concat(Ff, GoldenData.Str(concat, "list"), GoldenData.Str(concat, "out"))),
            () => "_concat_piece_cmd 不同");
        bad.AssertNone();
    }

    [Fact]
    public void ShotGapAndVoiceNearFollowPython()
    {
        Assert.Equal(9.9, Transitions.SeamShotGap([], 5.0));
        Assert.Equal(0.5, Transitions.SeamShotGap([1.0, 4.5, 9.0], 5.0), 12);
        Assert.Equal(1.0, Transitions.SeamShotGap([1.0], 0.0), 12);
        Assert.True(Transitions.VoiceNear([new Interval(3.0, 4.0)], 4.9));
        Assert.False(Transitions.VoiceNear([new Interval(3.0, 4.0)], 5.1));
        Assert.Equal("{}", Transitions.KindsRepr([]));
    }
}
