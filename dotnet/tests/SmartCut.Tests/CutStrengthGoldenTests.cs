using System.Globalization;
using System.Text.Json;
using SmartCut.Core;

namespace SmartCut.Tests;

/// <summary>CutStrength against cut_strength.py.</summary>
public class CutStrengthGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("cut_strength");
        foreach (JsonElement c in GoldenData.Cases("cut_strength"))
        {
            string fn = c.GetProperty("fn").GetString()!;
            JsonElement result = c.GetProperty("result");
            double? value = c.TryGetProperty("value", out JsonElement v) ? PyJson.ToFloat(v) : null;
            double? fallback = c.TryGetProperty("fallback", out JsonElement f) ? PyJson.ToFloat(f) : null;
            string args = c.TryGetProperty("value", out JsonElement shown) ? shown.GetRawText() : c.GetProperty("settings").GetRawText();
            switch (fn)
            {
                case "normalize_ratio":
                {
                    double got = CutStrength.NormalizeRatio(value, fallback);
                    double want = GoldenData.Number(result);
                    bad.Check(GoldenData.Same(got, want),
                        () => $"normalize_ratio({args}, fallback={f.GetRawText()}) 应为 {Py.Repr(want)}，C# 得到 {Py.Repr(got)}");
                    break;
                }
                case "ratio_from_settings":
                {
                    double got = CutStrength.RatioFromSettings(c.GetProperty("settings"), fallback);
                    double want = GoldenData.Number(result);
                    bad.Check(GoldenData.Same(got, want),
                        () => $"ratio_from_settings({args}, fallback={f.GetRawText()}) 应为 {Py.Repr(want)}，C# 得到 {Py.Repr(got)}");
                    break;
                }
                case "percent":
                {
                    long got = CutStrength.Percent(value);
                    long want = long.Parse(result.GetRawText(), CultureInfo.InvariantCulture);
                    bad.Check(got == want, () => $"percent({args}) 应为 {want}，C# 得到 {got}");
                    break;
                }
                case "level_for_ratio":
                {
                    string got = CutStrength.LevelForRatio(value);
                    string want = result.GetString()!;
                    bad.Check(got == want, () => $"level_for_ratio({args}) 应为 {want}，C# 得到 {got}");
                    break;
                }
                case "no_dialogue_gap_seconds":
                {
                    double got = CutStrength.NoDialogueGapSeconds(value);
                    double want = GoldenData.Number(result);
                    bad.Check(GoldenData.Same(got, want),
                        () => $"no_dialogue_gap_seconds({args}) 应为 {Py.Repr(want)}，C# 得到 {Py.Repr(got)}");
                    break;
                }
                case "describe":
                {
                    string got = CutStrength.Describe(value);
                    string want = result.GetString()!;
                    bad.Check(got == want, () => $"describe({args}) 应为 {want}，C# 得到 {got}");
                    break;
                }
                default:
                    bad.Check(false, () => $"未知函数：{fn}");
                    break;
            }
        }
        bad.AssertNone();
    }
}
