using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Asr;

namespace SmartCut.Tests;

/// <summary>TermRules against index_video's glossary correction block, glossary files and all.</summary>
public class TermsGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("terms");
        foreach (JsonElement c in GoldenData.Cases("terms"))
        {
            if (c.GetProperty("fn").GetString() == "default_terms")
            {
                string want = c.GetProperty("text").GetString()!;
                bad.Check(TermRules.DefaultTerms == want, () => $"DEFAULT_TERMS 不同：{GoldenData.FirstDifference(want, TermRules.DefaultTerms)}");
                continue;
            }
            using var home = new TempFolder();
            foreach (JsonProperty file in c.GetProperty("files").EnumerateObject())
            {
                string path = Path.Combine([home.Path, .. file.Name.Split('/')]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, Convert.FromBase64String(file.Value.GetString()!));
            }
            List<(double Start, double End, string Text)> segs = c.GetProperty("segs").EnumerateArray()
                .Select(s => (GoldenData.Number(s[0]), GoldenData.Number(s[1]), s[2].GetString()!))
                .ToList();
            string wantSegs = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
            string gotSegs = GoldenData.Try(() => PyJson.Dumps(TermRules.Apply(home.Path, segs)
                .Select(s => (object?)new List<object?> { s.Start, s.End, s.Text }).ToList()));
            bad.Check(gotSegs == wantSegs, () => $"纠错结果（文件 {string.Join(",", c.GetProperty("files").EnumerateObject().Select(f => f.Name))}）：{GoldenData.FirstDifference(wantSegs, gotSegs)}");
            string termsPath = TermRules.TermsPath(home.Path);
            string? wantFile = c.GetProperty("terms_file").ValueKind == JsonValueKind.Null ? null : c.GetProperty("terms_file").GetString();
            string? gotFile = File.Exists(termsPath) ? Convert.ToBase64String(File.ReadAllBytes(termsPath)) : null;
            bad.Check(gotFile == wantFile, () => $"conf/terms.txt 之后的内容不同：Python {(wantFile is null ? "没有" : "有")}，C# {(gotFile is null ? "没有" : "有")}");
        }
        bad.AssertNone();
    }
}
