using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Asr;

namespace SmartCut.Tests;

/// <summary>AsrProfile against index.asr_profile: same dict, same signature, so Python accepts C#-made indexes as fresh.</summary>
public class AsrProfileGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("asr_profile");
        foreach (JsonElement c in GoldenData.Cases("asr_profile"))
        {
            var env = c.GetProperty("env").EnumerateObject()
                .ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.GetString());
            string? GetEnv(string key) => env.TryGetValue(key, out string? value) ? value : null;
            string? model = c.GetProperty("model").ValueKind == JsonValueKind.Null ? null : c.GetProperty("model").GetString();
            string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
            if (c.TryGetProperty("repo", out _))
            {
                string? repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO");
                if (string.IsNullOrEmpty(repo))
                {
                    Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_REPO");
                    continue;
                }
                string got = GoldenData.Try(() => PyJson.Dumps(AsrProfile.Compute(repo, model, GetEnv)));
                bad.Check(got == want, () => $"仓库自带配置的 asr_profile：{GoldenData.FirstDifference(want, got)}");
                continue;
            }
            using var home = new TempFolder();
            foreach (JsonProperty file in c.GetProperty("files").EnumerateObject())
            {
                string path = Path.Combine([home.Path, .. file.Name.Split('/')]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, Convert.FromBase64String(file.Value.GetString()!));
            }
            string gotText = GoldenData.Try(() => PyJson.Dumps(AsrProfile.Compute(home.Path, model, GetEnv)));
            bad.Check(gotText == want, () =>
                $"asr_profile（文件 {string.Join(",", c.GetProperty("files").EnumerateObject().Select(f => f.Name))}，环境 {c.GetProperty("env").GetRawText()}，模型 {model ?? "None"}）：{GoldenData.FirstDifference(want, gotText)}");
        }
        bad.AssertNone();
    }
}
