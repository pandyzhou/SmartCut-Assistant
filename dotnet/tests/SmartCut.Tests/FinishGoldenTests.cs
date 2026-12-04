using System.Text;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Analysis;
using SmartCut.Core.Subtitles;

namespace SmartCut.Tests;

/// <summary>
/// The finishing steps against Python (tools/golden/g_finish.py): the ASS file, the BGM track
/// choice, level curve and window, the gain and dip arithmetic, the crossfaded loop and the mix
/// command. Audio values are compared to within numpy's float32 rounding.
/// </summary>
public class FinishGoldenTests
{
    private static IEnumerable<JsonElement> Cases(string fn) =>
        GoldenData.Cases("finish").Where(c => c.GetProperty("fn").GetString() == fn);

    private static float[] Mono(long seed, JsonElement blocks) =>
        TransitionGoldenTests.MakePcm(seed, blocks).Select(s => s / 32768f).ToArray();

    /// <summary>_stereo: left from the seed, right from seed + 7, interleaved.</summary>
    private static float[] Stereo(long seed, JsonElement blocks)
    {
        float[] left = Mono(seed, blocks), right = Mono(seed + 7, blocks);
        var stereo = new float[left.Length * 2];
        for (int i = 0; i < left.Length; i++)
        {
            stereo[2 * i] = left[i];
            stereo[(2 * i) + 1] = right[i];
        }
        return stereo;
    }

    private static float[] Floats(JsonElement b64)
    {
        byte[] bytes = Convert.FromBase64String(b64.GetString()!);
        var values = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }

    private static short[] Shorts(JsonElement b64)
    {
        byte[] bytes = Convert.FromBase64String(b64.GetString()!);
        var values = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }

    private static string Worst(float[] want, float[] got, double tolerance, string label)
    {
        if (want.Length != got.Length)
        {
            return $"{label} 长度应为 {want.Length}，C# 得到 {got.Length}";
        }
        int bad = -1;
        double worst = 0;
        for (int i = 0; i < want.Length; i++)
        {
            double d = Math.Abs(want[i] - got[i]);
            if (d > worst)
            {
                worst = d;
                bad = i;
            }
        }
        return worst <= tolerance ? "" : $"{label} 第 {bad} 个值应为 {want[bad]}，C# 得到 {got[bad]}（差 {worst}）";
    }

    [Fact]
    public void AssHelpersMatchPython()
    {
        var bad = new Mismatches("finish/ass helpers");
        foreach (JsonElement c in Cases("tc_ass"))
        {
            double t = GoldenData.Num(c, "t");
            string got = AssFile.Timestamp(t), want = GoldenData.Str(c, "result");
            bad.Check(got == want, () => $"_tc_ass({c.GetProperty("t").GetRawText()}) 应为 {want}，C# 得到 {got}");
        }
        foreach (JsonElement c in Cases("hex_to_ass"))
        {
            string got = AssFile.Colour(GoldenData.ToObject(c.GetProperty("color")), GoldenData.ToObject(c.GetProperty("alpha")));
            string want = GoldenData.Str(c, "result");
            bad.Check(got == want, () => $"_hex_to_ass({c.GetProperty("color").GetRawText()}, {c.GetProperty("alpha").GetRawText()}) 应为 {want}，C# 得到 {got}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void AssFileMatchesPython()
    {
        var bad = new Mismatches("finish/write_ass");
        foreach (JsonElement c in Cases("write_ass"))
        {
            var segments = c.GetProperty("segments").EnumerateArray()
                .Select(r => new Caption(GoldenData.Number(r[0]), GoldenData.Number(r[1]), r[2].GetString()!)).ToList();
            var style = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("style"))!;
            var (text, count) = AssFile.Render(segments, style, c.GetProperty("width").GetInt32(), c.GetProperty("height").GetInt32());
            byte[] got = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text.Replace("\n", "\r\n"))];
            byte[] want = Convert.FromBase64String(GoldenData.Str(c, "bytes"));
            string label = $"write_ass {segments.Count} 句 {c.GetProperty("width")}x{c.GetProperty("height")}";
            bad.Check(got.SequenceEqual(want),
                () => $"{label}\n{GoldenData.FirstDifference(Encoding.UTF8.GetString(want), Encoding.UTF8.GetString(got))}");
            bad.Check(count == c.GetProperty("count").GetInt32(), () => $"{label} 条数应为 {c.GetProperty("count")}，C# 得到 {count}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void TrackChoiceMatchesPythonRandom()
    {
        var bad = new Mismatches("finish/pick_track");
        foreach (JsonElement c in Cases("pick_track"))
        {
            int count = c.GetProperty("count").GetInt32();
            var tracks = Enumerable.Range(0, count).Select(i => $"t{i:000}.mp3").ToList();
            string? pick = BgmMath.PickTrack(tracks, GoldenData.Str(c, "seed"));
            int? got = pick is null ? null : tracks.IndexOf(pick);
            int? want = c.GetProperty("index").ValueKind == JsonValueKind.Number ? c.GetProperty("index").GetInt32() : null;
            bad.Check(got == want, () => $"pick_track(seed={c.GetProperty("seed").GetRawText()}, {count} 首) 应为 {want}，C# 得到 {got}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void LevelCurveAndWindowMatchPython()
    {
        var bad = new Mismatches("finish/analyze");
        foreach (JsonElement c in Cases("analyze"))
        {
            float[] mono = Mono(c.GetProperty("seed").GetInt64(), c.GetProperty("blocks"));
            int repeat = c.GetProperty("repeat").GetInt32();
            float[] samples = mono.SelectMany(v => Enumerable.Repeat(v, repeat)).ToArray();
            BgmLevels? info = BgmMath.Analyze(samples);
            string label = $"analyze seed={c.GetProperty("seed")}";
            if (c.GetProperty("info").ValueKind == JsonValueKind.Null)
            {
                bad.Check(info is null, () => $"{label} 应读不出（不到 3 秒）");
                continue;
            }
            if (info is null)
            {
                bad.Check(false, () => $"{label} C# 读不出");
                continue;
            }
            JsonElement wantInfo = c.GetProperty("info");
            bad.Check(GoldenData.Same(info.Duration, GoldenData.Num(wantInfo, "duration")), () => $"{label} 时长不同");
            List<double> wantDb = GoldenData.Numbers(wantInfo.GetProperty("db"));
            bad.Check(wantDb.Count == info.Db.Length && wantDb.Zip(info.Db).All(p => Math.Abs(p.First - p.Second) <= 1e-4),
                () => $"{label} 每秒电平不同：[{string.Join(", ", wantDb.Take(6))}…] / [{string.Join(", ", info.Db.Take(6))}…]");
            foreach (JsonElement w in c.GetProperty("windows").EnumerateArray())
            {
                double segLen = GoldenData.Number(w[0]);
                var (start, length, steady) = BgmMath.BestWindow(info, segLen);
                bad.Check(GoldenData.Same(start, GoldenData.Number(w[1])) && GoldenData.Same(length, GoldenData.Number(w[2]))
                          && GoldenData.Same(steady, GoldenData.Number(w[3])),
                    () => $"{label} best_window({segLen}) 应为 {w.GetRawText()}，C# 得到 [{start}, {length}, {steady}]");
            }
        }
        bad.AssertNone();
    }

    [Fact]
    public void GainSnapAndDipMatchPython()
    {
        var bad = new Mismatches("finish/dsp");
        foreach (JsonElement c in Cases("dsp"))
        {
            float[] seg = Stereo(c.GetProperty("seed").GetInt64(), c.GetProperty("blocks"));
            int sr = c.GetProperty("sr").GetInt32();
            string label = $"dsp seed={c.GetProperty("seed")} sr={sr}";
            string even = Worst(Floats(c.GetProperty("even")), BgmMath.EvenOut(seg, sr, GoldenData.Num(c, "level")), 2e-6, label + " even_out");
            bad.Check(even.Length == 0, () => even);
            var (snapped, tIn, tOut) = BgmMath.SnapToValleys(seg, sr);
            JsonElement snap = c.GetProperty("snap");
            bad.Check(snapped.Length / 2 == snap[0].GetInt32() && GoldenData.Same(tIn, GoldenData.Number(snap[1])) && GoldenData.Same(tOut, GoldenData.Number(snap[2])),
                () => $"{label} snap 应为 {snap.GetRawText()}，C# 得到 [{snapped.Length / 2}, {tIn}, {tOut}]");
            string dip = Worst(Floats(c.GetProperty("dipped")),
                BgmMath.ApplyDip(seg, sr, GoldenData.Numbers(c.GetProperty("dip_times")), GoldenData.Num(c, "dip_db"), GoldenData.Num(c, "dip_sec")),
                1e-6, label + " apply_dip");
            bad.Check(dip.Length == 0, () => dip);
        }
        bad.AssertNone();
    }

    [Fact]
    public void LoopMatchesPython()
    {
        var bad = new Mismatches("finish/build_loop");
        foreach (JsonElement c in Cases("build_loop"))
        {
            int sr = c.GetProperty("sr").GetInt32();
            float[] full = Stereo(c.GetProperty("seed").GetInt64(), c.GetProperty("blocks"));
            int frames = (int)(sr * GoldenData.Num(c, "seg_seconds"));
            float[] seg = full[..(2 * Math.Min(frames, full.Length / 2))];
            JsonElement o = c.GetProperty("options");
            double? lufs = c.GetProperty("lufs").ValueKind == JsonValueKind.Number ? GoldenData.Num(c, "lufs") : null;
            List<double>? dips = o.GetProperty("dip_times").ValueKind == JsonValueKind.Array ? GoldenData.Numbers(o.GetProperty("dip_times")) : null;
            double level = GoldenData.Num(o, "level_db");
            float[] prepared = BgmMath.PrepareSegment(seg, sr, level, o.GetProperty("loudnorm").GetBoolean(), o.GetProperty("seam_snap").GetBoolean(),
                _ => lufs, dips, GoldenData.Num(o, "dip_db"), GoldenData.Num(o, "dip_sec"));
            short[] got = BgmMath.Calibrate(BgmMath.Loop(prepared, sr, GoldenData.Num(c, "total_sec"),
                GoldenData.Num(o, "xfade"), GoldenData.Num(o, "fade_in"), GoldenData.Num(o, "fade_out")), level);
            short[] want = Shorts(c.GetProperty("samples"));
            string label = $"build_loop seed={c.GetProperty("seed")}";
            int worst = want.Length == got.Length ? want.Zip(got).Max(p => Math.Abs(p.First - p.Second)) : int.MaxValue;
            bad.Check(worst <= 2, () => want.Length != got.Length
                ? $"{label} 采样数应为 {want.Length}，C# 得到 {got.Length}"
                : $"{label} 采样最多差 {worst}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void MixCommandMatchesPython()
    {
        var bad = new Mismatches("finish/mix_into");
        foreach (JsonElement c in Cases("mix_into"))
        {
            var (command, log) = BgmMath.MixCommand("C:\\SmartCut\\bin\\ffmpeg.exe", "D:\\导出\\成片.mp4", "D:\\导出\\mixed.mp4", "D:\\导出\\loop.wav",
                GoldenData.Num(c, "duck"), GoldenData.Num(c, "attack"), GoldenData.Num(c, "release"));
            var want = c.GetProperty("command").EnumerateArray().Select(e => e.GetString()!).ToList();
            var wantLog = c.GetProperty("logs").EnumerateArray().Select(e => e.GetString()!).ToList();
            bad.Check(want.SequenceEqual(command), () => $"mix_into duck={c.GetProperty("duck")}\n{GoldenData.FirstDifference(string.Join(" ", want), string.Join(" ", command))}");
            bad.Check(wantLog.SequenceEqual(log), () => $"mix_into duck={c.GetProperty("duck")} 日志应为 {string.Join(" | ", wantLog)}，C# 得到 {string.Join(" | ", log)}");
        }
        bad.AssertNone();
    }
}
