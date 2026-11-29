using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Analysis;

namespace SmartCut.Tests;

/// <summary>SegmentFeatures against completeness.py and index.seg_feature_rows.</summary>
public class FeaturesGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("features");
        foreach (JsonElement c in GoldenData.Cases("features"))
        {
            if (c.GetProperty("fn").GetString() == "complete")
            {
                List<string> texts = c.GetProperty("texts").EnumerateArray().Select(t => t.GetString()!).ToList();
                (List<double> scores, List<bool> flags) = SegmentFeatures.Completeness(texts);
                List<double> raw = texts.Select((t, i) => SegmentFeatures.ScoreSentence(t, i + 1 < texts.Count ? texts[i + 1] : "")).ToList();
                string want = PyJson.Dumps(new List<object?> { GoldenData.ToObject(c.GetProperty("scores")), GoldenData.ToObject(c.GetProperty("flags")), GoldenData.ToObject(c.GetProperty("raw")) });
                string got = PyJson.Dumps(new List<object?> { scores.Cast<object?>().ToList(), flags.Cast<object?>().ToList(), raw.Cast<object?>().ToList() });
                bad.Check(got == want, () => $"completeness（{PyJson.Dumps(texts.Cast<object?>().ToList())}）：{GoldenData.FirstDifference(want, got)}");
            }
            else
            {
                List<(double Start, double End)> segs = c.GetProperty("segs").EnumerateArray()
                    .Select(s => (GoldenData.Number(s[0]), GoldenData.Number(s[1]))).ToList();
                string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
                string got = PyJson.Dumps(SegmentFeatures.FeatureRows(segs, GoldenData.Numbers(c.GetProperty("diffs")),
                        GoldenData.Numbers(c.GetProperty("audio")), GoldenData.Number(c.GetProperty("duration")))
                    .Select(r => (object?)r.Cast<object?>().ToList()).ToList());
                bad.Check(got == want, () => $"seg_feature_rows：{GoldenData.FirstDifference(want, got)}");
            }
        }
        bad.AssertNone();
    }
}
