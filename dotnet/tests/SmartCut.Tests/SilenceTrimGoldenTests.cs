using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Tests;

/// <summary>SilenceTrim against silence_trim.py, on audio both sides rebuild from the same recipe.</summary>
public class SilenceTrimGoldenTests
{
    /// <summary>numpy computes frame levels in float32; these are compared to within this many dB.</summary>
    private const double EnvelopeToleranceDb = 1e-3;

    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("silence_trim");
        foreach (JsonElement c in GoldenData.Cases("silence_trim"))
        {
            string fn = c.GetProperty("fn").GetString()!;
            switch (fn)
            {
                case "find_silence":
                {
                    float[] audio = AudioFrom(c.GetProperty("recipe"));
                    double[] env = SilenceTrim.Envelope(audio);
                    List<double> wantEnv = GoldenData.Numbers(c.GetProperty("env"));
                    int worst = -1;
                    for (int i = 0; i < Math.Min(env.Length, wantEnv.Count); i++)
                    {
                        if (Math.Abs(env[i] - wantEnv[i]) > EnvelopeToleranceDb && worst < 0)
                        {
                            worst = i;
                        }
                    }
                    bad.Check(env.Length == wantEnv.Count && worst < 0,
                        () => $"_env 帧数 Python {wantEnv.Count} / C# {env.Length}" + (worst >= 0 ? $"，第 {worst} 帧 Python {wantEnv[worst]} dB / C# {env[worst]} dB" : ""));
                    List<Interval> got = SilenceTrim.FindSilence(
                        audio, GoldenData.Words(c.GetProperty("words")), minSilence: GoldenData.Number(c.GetProperty("min_silence")));
                    CheckSpans(bad, c, fn, GoldenData.Spans(c.GetProperty("result")), got);
                    break;
                }
                case "trim":
                {
                    float[] audio = AudioFrom(c.GetProperty("recipe"));
                    var (spans, silences) = SilenceTrim.Trim(
                        audio,
                        GoldenData.Spans(c.GetProperty("spans")),
                        GoldenData.Words(c.GetProperty("words")),
                        GoldenData.Number(c.GetProperty("min_silence")),
                        GoldenData.Number(c.GetProperty("pad")));
                    JsonElement result = c.GetProperty("result");
                    CheckSpans(bad, c, fn + " 的 spans", GoldenData.Spans(result.GetProperty("spans")), spans);
                    CheckSpans(bad, c, fn + " 的 silences", GoldenData.Spans(result.GetProperty("silences")), silences);
                    break;
                }
                case "apply":
                    CheckSpans(bad, c, fn, GoldenData.Spans(c.GetProperty("result")), SilenceTrim.Apply(
                        GoldenData.Spans(c.GetProperty("spans")),
                        GoldenData.Spans(c.GetProperty("silences")),
                        GoldenData.Number(c.GetProperty("pad")),
                        GoldenData.Number(c.GetProperty("min_remain"))));
                    break;
                case "speech_intervals":
                    CheckSpans(bad, c, fn, GoldenData.Spans(c.GetProperty("result")), SilenceTrim.SpeechIntervals(
                        GoldenData.Spans(c.GetProperty("segments")), GoldenData.Number(c.GetProperty("bridge"))));
                    break;
                case "find_no_dialogue":
                    CheckSpans(bad, c, fn, GoldenData.Spans(c.GetProperty("result")), SilenceTrim.FindNoDialogue(
                        GoldenData.Spans(c.GetProperty("spans")),
                        GoldenData.Spans(c.GetProperty("segments")),
                        GoldenData.Number(c.GetProperty("min_gap"))));
                    break;
                case "trim_no_dialogue":
                {
                    var (spans, gaps) = SilenceTrim.TrimNoDialogue(
                        GoldenData.Spans(c.GetProperty("spans")),
                        GoldenData.Spans(c.GetProperty("segments")),
                        GoldenData.Number(c.GetProperty("min_gap")),
                        GoldenData.Number(c.GetProperty("pad")));
                    JsonElement result = c.GetProperty("result");
                    CheckSpans(bad, c, fn + " 的 spans", GoldenData.Spans(result.GetProperty("spans")), spans);
                    CheckSpans(bad, c, fn + " 的 gaps", GoldenData.Spans(result.GetProperty("gaps")), gaps);
                    break;
                }
                default:
                    bad.Check(false, () => $"未知函数：{fn}");
                    break;
            }
        }
        bad.AssertNone();
    }

    private static void CheckSpans(Mismatches bad, JsonElement c, string what, List<Interval> want, List<Interval> got)
    {
        bad.Check(GoldenData.SameSpans(got, want), () =>
        {
            string args = string.Join(", ", c.EnumerateObject()
                .Where(p => p.Name is not "fn" and not "result" and not "env")
                .Select(p => $"{p.Name}={p.Value.GetRawText()}"));
            return $"{what}（{args}）应为 {GoldenData.Show(want)}，C# 得到 {GoldenData.Show(got)}";
        });
    }

    /// <summary>The recipe's int16 samples divided by 32768, exactly as g_silence_trim.audio_from builds them.</summary>
    internal static float[] AudioFrom(JsonElement recipe)
    {
        var samples = new List<float>();
        foreach (JsonElement seg in recipe.EnumerateArray())
        {
            int n = seg.GetProperty("samples").GetInt32();
            string kind = seg.GetProperty("kind").GetString()!;
            int amp = seg.TryGetProperty("amp", out JsonElement a) ? a.GetInt32() : 0;
            if (kind == "silence" || amp == 0)
            {
                samples.AddRange(Enumerable.Repeat(0f, n));
            }
            else if (kind == "square")
            {
                int half = seg.GetProperty("half").GetInt32();
                for (int i = 0; i < n; i++)
                {
                    short value = (short)((i / half) % 2 == 0 ? amp : -amp);
                    samples.Add(value / 32768f);
                }
            }
            else if (kind == "noise")
            {
                long state = seg.GetProperty("seed").GetInt64();
                long span = (2L * amp) + 1;
                for (int i = 0; i < n; i++)
                {
                    state = ((state * 1103515245) + 12345) % 2147483648;
                    short value = (short)((state % span) - amp);
                    samples.Add(value / 32768f);
                }
            }
            else
            {
                throw new InvalidDataException($"未知的音频片段：{kind}");
            }
        }
        return samples.ToArray();
    }
}
