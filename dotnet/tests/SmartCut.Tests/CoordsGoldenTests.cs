using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Tests;

/// <summary>Coords against coords.py, judged with the matrix rows Python read from conf/coords_matrix.json.</summary>
public class CoordsGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("coords");
        IReadOnlyList<JsonElement> cases = GoldenData.Cases("coords");
        IReadOnlyList<object?> rows = PyObj.Items(PyObj.FromJson(cases.First(c => c.GetProperty("fn").GetString() == "matrix_rows").GetProperty("result")));
        Assert.NotEmpty(rows);
        foreach (JsonElement c in cases)
        {
            string fn = c.GetProperty("fn").GetString()!;
            object? got;
            switch (fn)
            {
                case "matrix_rows":
                    continue;
                case "thresholds":
                    got = Coords.Thresholds().ToDictionary(p => p.Key, p => (object?)p.Value);
                    break;
                case "grade":
                    got = Coords.Grade(
                        PyObj.FromJson(c.GetProperty("value")),
                        GoldenData.Number(c.GetProperty("center")),
                        c.GetProperty("edge_factor").ValueKind == JsonValueKind.Null ? null : GoldenData.Number(c.GetProperty("edge_factor")));
                    break;
                case "jump_grade":
                    got = Coords.JumpGrade(
                        PyObj.FromJson(c.GetProperty("value")),
                        c.GetProperty("p90").ValueKind == JsonValueKind.Null ? null : GoldenData.Number(c.GetProperty("p90")));
                    break;
                case "combine":
                    got = Coords.Combine(c.GetProperty("grades").EnumerateArray().Select(g => g.ValueKind == JsonValueKind.Null ? null : g.GetString()).ToArray());
                    break;
                case "grade_seam":
                {
                    JsonElement args = c.GetProperty("args");
                    var (grade, note) = Coords.GradeSeam(
                        PyObj.FromJson(args[0]), PyObj.FromJson(args[1]), PyObj.FromJson(args[2]),
                        c.GetProperty("left").GetBoolean(), c.GetProperty("right").GetBoolean());
                    got = new List<object?> { grade, note };
                    break;
                }
                case "label":
                    got = Coords.Label(NullableText(c.GetProperty("grade")));
                    break;
                case "score_of":
                    got = Coords.ScoreOf(NullableText(c.GetProperty("grade")));
                    break;
                case "judge":
                    got = Coords.Judge((Dictionary<string, object?>)PyObj.FromJson(c.GetProperty("state"))!, rows);
                    break;
                default:
                    bad.Check(false, () => $"未知函数：{fn}");
                    continue;
            }
            string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
            string actual = PyJson.Dumps(got);
            bad.Check(want == actual, () => $"{fn}：{GoldenData.FirstDifference(want, actual)}\n  输入：{c.GetRawText()[..Math.Min(500, c.GetRawText().Length)]}");
        }
        bad.AssertNone();
    }

    private static string? NullableText(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : e.GetString();
}
