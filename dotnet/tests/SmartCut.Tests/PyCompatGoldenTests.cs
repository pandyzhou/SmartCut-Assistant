using System.Globalization;
using System.Text.Json;
using SmartCut.Core;

namespace SmartCut.Tests;

/// <summary>The Python built-ins in Py, PyJson and NtPath against what Python itself returned.</summary>
public class PyCompatGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("py_compat");
        foreach (JsonElement c in GoldenData.Cases("py_compat"))
        {
            switch (c.GetProperty("kind").GetString())
            {
                case "float":
                    CheckFloat(c, bad);
                    break;
                case "sum":
                {
                    List<double> values = GoldenData.Numbers(c.GetProperty("values"));
                    double want = GoldenData.Number(c.GetProperty("result"));
                    double got = Py.Sum(values);
                    bad.Check(GoldenData.Same(want, got),
                        () => $"sum({c.GetProperty("values").GetRawText()}) 应为 {Py.Repr(want)}，C# 得到 {Py.Repr(got)}");
                    break;
                }
                case "json_string":
                {
                    string s = c.GetProperty("s").GetString()!;
                    string want = c.GetProperty("json").GetString()!;
                    string got = PyJson.Dumps(s);
                    bad.Check(got == want, () => $"json.dumps 应为 {want}，C# 得到 {got}");
                    break;
                }
                case "splitlines":
                {
                    string s = c.GetProperty("s").GetString()!;
                    var want = c.GetProperty("lines").EnumerateArray().Select(x => x.GetString()!).ToList();
                    var got = Py.SplitLines(s);
                    bad.Check(want.SequenceEqual(got),
                        () => $"{PyJson.Dumps(s)}.splitlines() 应为 {PyJson.Dumps(want)}，C# 得到 {PyJson.Dumps(got)}");
                    break;
                }
                case "strip":
                {
                    string s = c.GetProperty("s").GetString()!;
                    string want = c.GetProperty("strip").GetString()!;
                    string got = Py.Strip(s);
                    bad.Check(got == want, () => $"{PyJson.Dumps(s)}.strip() 应为 {PyJson.Dumps(want)}，C# 得到 {PyJson.Dumps(got)}");
                    break;
                }
                case "float_text":
                {
                    string s = c.GetProperty("s").GetString()!;
                    JsonElement value = c.GetProperty("value");
                    string? want = value.ValueKind == JsonValueKind.Null ? null : value.GetString();
                    string? got = Py.TryParseFloat(s, out double parsed) ? Py.Repr(parsed) : null;
                    bad.Check(got == want, () => $"float({PyJson.Dumps(s)}) 应为 {want ?? "ValueError"}，C# 得到 {got ?? "失败"}");
                    break;
                }
                case "int_text":
                {
                    string s = c.GetProperty("s").GetString()!;
                    JsonElement value = c.GetProperty("value");
                    long? want = value.ValueKind == JsonValueKind.Null
                        ? (long?)null
                        : long.Parse(value.GetRawText(), CultureInfo.InvariantCulture);
                    long? got = Py.TryParseInt(s, out long parsed) ? parsed : (long?)null;
                    bad.Check(got == want, () => $"int({PyJson.Dumps(s)}) 应为 {want?.ToString() ?? "ValueError"}，C# 得到 {got?.ToString() ?? "失败"}");
                    break;
                }
                case "path":
                {
                    string p = c.GetProperty("p").GetString()!;
                    string cwd = c.GetProperty("cwd").GetString()!;
                    ComparePath(bad, "normpath", p, c.GetProperty("normpath").GetString()!, () => NtPath.NormPath(p));
                    ComparePath(bad, "abspath", p, c.GetProperty("abspath").GetString()!, () => NtPath.AbsPath(p, cwd));
                    ComparePath(bad, "normcase", p, c.GetProperty("normcase").GetString()!, () => NtPath.NormCase(p));
                    ComparePath(bad, "normcase(abspath)", p, c.GetProperty("norm_key").GetString()!, () => NtPath.NormCaseAbs(p, cwd));
                    break;
                }
                default:
                    bad.Check(false, () => $"未知的用例类型：{c.GetProperty("kind")}");
                    break;
            }
        }
        bad.AssertNone();
    }

    private static void CheckFloat(JsonElement c, Mismatches bad)
    {
        double x = GoldenData.Number(c.GetProperty("x"));
        string repr = c.GetProperty("repr").GetString()!;
        string gotRepr = Py.Repr(x);
        bad.Check(gotRepr == repr, () => $"repr 应为 {repr}，C# 得到 {gotRepr}");
        foreach ((string key, int digits) in new[] { ("round0", 0), ("round3", 3), ("round6", 6) })
        {
            double want = GoldenData.Number(c.GetProperty(key));
            double got = Py.Round(x, digits);
            bad.Check(GoldenData.Same(want, got), () => $"round({repr}, {digits}) 应为 {Py.Repr(want)}，C# 得到 {Py.Repr(got)}");
        }
        foreach ((string key, Func<string> format) in new (string, Func<string>)[]
                 {
                     ("g", () => Py.FormatG(x)),
                     ("f2", () => Py.FormatFixed(x, 2)),
                     ("f6", () => Py.FormatFixed(x, 6)),
                 })
        {
            string want = c.GetProperty(key).GetString()!;
            string got = GoldenData.Try(format);
            bad.Check(got == want, () => $"{key} 格式化 {repr} 应为 {want}，C# 得到 {got}");
        }
        if (c.TryGetProperty("round_int", out JsonElement whole))
        {
            long want = long.Parse(whole.GetRawText(), CultureInfo.InvariantCulture);
            long got = Py.RoundToInteger(x);
            bad.Check(want == got, () => $"round({repr}) 应为 {want}，C# 得到 {got}");
        }
    }

    private static void ComparePath(Mismatches bad, string fn, string path, string want, Func<string> run)
    {
        string got = GoldenData.Try(run);
        bad.Check(got == want, () => $"{fn}({PyJson.Dumps(path)}) 应为 {PyJson.Dumps(want)}，C# 得到 {PyJson.Dumps(got)}");
    }
}
