using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Analysis;

namespace SmartCut.Tests;

/// <summary>
/// AudioAnalysis against index.py on audio both sides build from the same integer recipes.
/// numpy's float32 logarithms may differ from .NET's in the last bit, so levels get a small
/// tolerance; run boundaries, track kinds and the chosen track must match exactly.
/// </summary>
public class AudioGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("audio");
        int index = 0;
        foreach (JsonElement c in GoldenData.Cases("audio"))
        {
            int n = index++;
            if (c.GetProperty("fn").GetString() == "signal")
            {
                CheckSignal(bad, n, c);
            }
            else
            {
                CheckTracks(bad, n, c);
            }
        }
        bad.AssertNone();
    }

    private static void CheckSignal(Mismatches bad, int n, JsonElement c)
    {
        float[] audio = Build(c.GetProperty("recipe"));
        (float[] rms, double hop) = AudioAnalysis.Energy(audio);
        List<double> wantRms = GoldenData.Numbers(c.GetProperty("rms"));
        bad.Check(rms.Length == wantRms.Count && rms.Zip(wantRms).All(p => Math.Abs(p.First - p.Second) <= 2e-7 * Math.Max(1e-3, Math.Abs(p.Second))),
            () => $"第 {n} 例 audio_energy：{rms.Length} 帧 vs Python {wantRms.Count} 帧，首个差异 {FirstGap(rms, wantRms)}");
        float[] db = AudioAnalysis.Db(rms);
        if (c.GetProperty("otsu").ValueKind != JsonValueKind.Null)
        {
            float[] clipped = db.Select(v => Math.Max(v, -100f)).ToArray();
            double want = GoldenData.Number(c.GetProperty("otsu"));
            double got = AudioAnalysis.OtsuThreshold(clipped);
            bad.Check(Math.Abs(got - want) <= 1e-4, () => $"第 {n} 例 _otsu_threshold：Python {Py.Repr(want)}，C# {Py.Repr(got)}");
        }
        string wantRuns = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("runs")));
        string gotRuns = PyJson.Dumps(AudioAnalysis.SpeechRuns(rms, hop).Select(r => (object?)new List<object?> { r.Start, r.End }).ToList());
        bad.Check(gotRuns == wantRuns, () => $"第 {n} 例 speech_runs：Python {wantRuns}，C# {gotRuns}");
        List<double> wantFold = GoldenData.Numbers(c.GetProperty("fold"));
        List<double> gotFold = AudioAnalysis.FoldDb(db, hop);
        bad.Check(gotFold.Count == wantFold.Count && gotFold.Zip(wantFold).All(p => Math.Abs(p.First - p.Second) <= 0.1 + 1e-9),
            () => $"第 {n} 例 _fold_db：Python {PyJson.Dumps(wantFold)}，C# {PyJson.Dumps(gotFold)}");
        foreach (JsonElement peak in c.GetProperty("peaks").EnumerateArray())
        {
            double a = GoldenData.Number(peak[0]);
            double b = GoldenData.Number(peak[1]);
            double want = GoldenData.Number(peak[2]);
            double got = AudioAnalysis.PeakScore(db, a, b, hop);
            bad.Check(Math.Abs(got - want) <= 0.01, () => $"第 {n} 例 peak_score({a}, {b})：Python {Py.Repr(want)}，C# {Py.Repr(got)}");
        }
        JsonElement levelled = c.GetProperty("levelled");
        float[] mine = AudioAnalysis.NormalizeForAsr(audio);
        List<double> head = GoldenData.Numbers(levelled.GetProperty("head"));
        double energy = mine.Sum(v => (double)v * v);
        double wantEnergy = GoldenData.Number(levelled.GetProperty("energy"));
        double peakAbs = mine.Length > 0 ? mine.Max(v => Math.Abs(v)) : 0.0;
        bad.Check(mine.Length == GoldenData.Int(levelled, "n")
                  && head.Select((v, i) => Math.Abs(mine[i] - v) <= 1e-6).All(ok => ok)
                  && Math.Abs(peakAbs - GoldenData.Number(levelled.GetProperty("peak"))) <= 1e-6
                  && Math.Abs(energy - wantEnergy) <= 1e-5 * Math.Max(1.0, wantEnergy),
            () => $"第 {n} 例 normalize_for_asr：长度 {mine.Length}，能量 {energy} vs Python {wantEnergy}，峰值 {peakAbs}");
    }

    private static void CheckTracks(Mismatches bad, int n, JsonElement c)
    {
        var tracks = c.GetProperty("recipes").EnumerateObject()
            .ToDictionary(p => int.Parse(p.Name, System.Globalization.CultureInfo.InvariantCulture), p => Build(p.Value));
        foreach (JsonProperty kind in c.GetProperty("kinds").EnumerateObject())
        {
            float[] audio = tracks[int.Parse(kind.Name, System.Globalization.CultureInfo.InvariantCulture)];
            Dictionary<string, object?> got = AudioAnalysis.TrackKind(audio.AsSpan(0, Math.Min(audio.Length, 180 * 16000)));
            var want = (Dictionary<string, object?>)GoldenData.ToObject(kind.Value)!;
            bool same = Equals(got["kind"], want["kind"])
                        && Math.Abs(Convert.ToDouble(got["voice_ratio"]) - Convert.ToDouble(want["voice_ratio"])) <= 0.0011
                        && (want.ContainsKey("silent_ratio")
                            ? got.ContainsKey("silent_ratio") && Math.Abs(Convert.ToDouble(got["silent_ratio"]) - Convert.ToDouble(want["silent_ratio"])) <= 0.0011
                            : !got.ContainsKey("silent_ratio"));
            bad.Check(same, () => $"第 {n} 例音轨 {kind.Name} 的 probe_tracks：Python {PyJson.Dumps(want)}，C# {PyJson.Dumps(got)}");
        }
        var messages = new List<string>();
        int picked;
        if (tracks.Count <= 1)
        {
            picked = tracks.Keys.First();
        }
        else
        {
            var candidates = new List<StreamCandidate>();
            foreach ((int ordinal, float[] audio) in tracks.OrderBy(t => t.Key))
            {
                StreamCandidate? candidate = AudioAnalysis.StreamStats(ordinal, $"音轨 {ordinal + 1} · aac 立体声 48kHz",
                    audio.AsSpan(0, Math.Min(audio.Length, 180 * 16000)));
                if (candidate is not null)
                {
                    candidates.Add(candidate);
                }
            }
            picked = AudioAnalysis.PickStream(candidates, tracks.Keys.Min(), messages.Add);
        }
        bad.Check(picked == c.GetProperty("picked").GetInt32(), () => $"第 {n} 例 pick_audio_stream：Python 选 {c.GetProperty("picked").GetInt32()}，C# 选 {picked}");
        List<string> wantMessages = c.GetProperty("messages").EnumerateArray().Select(m => m.GetString()!).ToList();
        bad.Check(messages.SequenceEqual(wantMessages), () => $"第 {n} 例 pick_audio_stream 的说明：\n  Python {string.Join(" | ", wantMessages)}\n  C#     {string.Join(" | ", messages)}");
    }

    /// <summary>g_audio.build: the same integer-only recipe, int16 / 32768.</summary>
    internal static float[] Build(JsonElement recipe)
    {
        var samples = new List<short>();
        foreach (JsonElement part in recipe.EnumerateArray())
        {
            int count = part.GetProperty("samples").GetInt32();
            string kind = part.GetProperty("kind").GetString()!;
            int amp = part.TryGetProperty("amp", out JsonElement a) ? a.GetInt32() : 0;
            switch (kind)
            {
                case "silence":
                    samples.AddRange(Enumerable.Repeat((short)0, count));
                    break;
                case "square":
                {
                    int half = Math.Max(1, part.GetProperty("period").GetInt32() / 2);
                    for (int i = 0; i < count; i++)
                    {
                        samples.Add((short)((i / half) % 2 == 0 ? amp : -amp));
                    }
                    break;
                }
                case "noise":
                {
                    ulong x = part.GetProperty("seed").GetUInt64();
                    for (int i = 0; i < count; i++)
                    {
                        x = ((1103515245UL * x) + 12345UL) & 0xFFFFFFFFUL;
                        long v = (long)((x >> 16) & 0xFFFF) - 32768;
                        samples.Add((short)FloorDiv(v * amp, 32768));
                    }
                    break;
                }
                case "burst":
                {
                    int on = part.GetProperty("on").GetInt32();
                    int off = part.GetProperty("off").GetInt32();
                    int half = Math.Max(1, part.GetProperty("period").GetInt32() / 2);
                    for (int i = 0; i < count; i++)
                    {
                        int phase = i % (on + off);
                        samples.Add(phase < on ? (short)((phase / half) % 2 == 0 ? amp : -amp) : (short)0);
                    }
                    break;
                }
            }
        }
        return samples.Select(s => s / 32768f).ToArray();
    }

    private static long FloorDiv(long a, long b) => (a / b) - ((a % b != 0) && ((a < 0) != (b < 0)) ? 1 : 0);

    private static string FirstGap(float[] got, List<double> want)
    {
        for (int i = 0; i < Math.Min(got.Length, want.Count); i++)
        {
            if (Math.Abs(got[i] - want[i]) > 2e-7 * Math.Max(1e-3, Math.Abs(want[i])))
            {
                return $"第 {i} 帧 C# {got[i]:R} / Python {want[i]:R}";
            }
        }
        return "长度不同";
    }
}
