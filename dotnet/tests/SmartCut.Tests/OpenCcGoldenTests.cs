using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Subtitles;

namespace SmartCut.Tests;

/// <summary>OpenCcConverter against pr_subtitles.to_traditional / to_simplified with OpenCC.</summary>
public class OpenCcGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("opencc");
        foreach (JsonElement c in GoldenData.Cases("opencc"))
        {
            string fn = c.GetProperty("fn").GetString()!;
            string text = c.GetProperty("text").GetString()!;
            string want = c.GetProperty("result").GetString()!;
            string got = fn == "to_traditional" ? OpenCcConverter.ToTraditional(text) : OpenCcConverter.ToSimplified(text);
            bad.Check(got == want, () => $"{fn}({PyJson.Dumps(text)}) 应为 {PyJson.Dumps(want)}，C# 得到 {PyJson.Dumps(got)}");
        }
        bad.AssertNone();
    }

    [Theory]
    [InlineData("后台开发", "後臺開發")]
    [InlineData("发型设计", "髮型設計")]
    public void KnownTraditional(string simplified, string traditional) =>
        Assert.Equal(traditional, OpenCcConverter.ToTraditional(simplified));
}
