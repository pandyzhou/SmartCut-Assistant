using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Asr;

namespace SmartCut.Tests;

/// <summary>SegmentEvidence against index.py: long-segment splitting with its evidence rows, loop detection, re-alignment.</summary>
public class EvidenceGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("evidence");
        foreach (JsonElement c in GoldenData.Cases("evidence"))
        {
            switch (c.GetProperty("fn").GetString())
            {
                case "split":
                {
                    AsrSegment seg = Segment(c.GetProperty("seg"));
                    string text = c.GetProperty("text").GetString()!;
                    List<long> tracks = c.GetProperty("tracks").EnumerateArray().Select(t => t.GetInt64()).ToList();
                    var evidence = new List<Dictionary<string, object?>>();
                    string got = GoldenData.Try(() =>
                    {
                        List<(double Start, double End, string Text)> pieces = SegmentEvidence.SplitLongSegment(seg, text,
                            GoldenData.Number(c.GetProperty("max_len")), GoldenData.Number(c.GetProperty("prefer_gap")), evidence, tracks);
                        return PyJson.Dumps(new List<object?>
                        {
                            pieces.Select(p => (object?)new List<object?> { p.Start, p.End, p.Text }).ToList(),
                            evidence.Cast<object?>().ToList(),
                        });
                    });
                    string want = PyJson.Dumps(new List<object?> { GoldenData.ToObject(c.GetProperty("result")), GoldenData.ToObject(c.GetProperty("evidence")) });
                    bad.Check(got == want, () =>
                    {
                        string shown = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("seg")));
                        return $"_split_long_segment({shown[..Math.Min(160, shown.Length)]}…)：{GoldenData.FirstDifference(want, got)}";
                    });
                    break;
                }
                case "loop":
                {
                    string text = c.GetProperty("text").GetString()!;
                    bool want = c.GetProperty("result").GetBoolean();
                    bool got = SegmentEvidence.LooksLikeLoop(text);
                    bad.Check(got == want, () => $"looks_like_loop({PyJson.Dumps(text)}) 应为 {want}，C# 得到 {got}");
                    break;
                }
                case "sort":
                {
                    List<(double Start, double End, string Text)> segs = c.GetProperty("segs").EnumerateArray()
                        .Select(s => (GoldenData.Number(s[0]), GoldenData.Number(s[1]), s[2].GetString()!))
                        .ToList();
                    List<Dictionary<string, object?>> rows = c.GetProperty("rows").EnumerateArray()
                        .Select(row => (Dictionary<string, object?>)PyObj.FromJson(row)!)
                        .ToList();
                    string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
                    string got = GoldenData.Try(() =>
                    {
                        var (sortedSegs, sortedRows, issues) = SegmentEvidence.SortPairs(segs, rows);
                        return PyJson.Dumps(new List<object?>
                        {
                            sortedSegs.Select(s => (object?)new List<object?> { s.Start, s.End, s.Text }).ToList(),
                            sortedRows.Cast<object?>().ToList(),
                            issues.Cast<object?>().ToList(),
                        });
                    });
                    bad.Check(got == want, () => $"sort_segment_evidence_pairs：{GoldenData.FirstDifference(want, got)}");
                    break;
                }
                case "align":
                {
                    List<(double Start, double End, string Text)> segs = c.GetProperty("segs").EnumerateArray()
                        .Select(s => (GoldenData.Number(s[0]), GoldenData.Number(s[1]), s[2].GetString()!))
                        .ToList();
                    List<Dictionary<string, object?>> evidence = c.GetProperty("evidence").EnumerateArray()
                        .Select(row => (Dictionary<string, object?>)PyObj.FromJson(row)!)
                        .ToList();
                    List<long> tracks = c.GetProperty("tracks").EnumerateArray().Select(t => t.GetInt64()).ToList();
                    string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
                    string got = GoldenData.Try(() => PyJson.Dumps(SegmentEvidence.Align(segs, evidence, tracks).Cast<object?>().ToList()));
                    bad.Check(got == want, () => $"align_segment_evidence：{GoldenData.FirstDifference(want, got)}");
                    break;
                }
            }
        }
        bad.AssertNone();
    }

    private static AsrSegment Segment(JsonElement s) => new(
        GoldenData.Number(s.GetProperty("start")),
        GoldenData.Number(s.GetProperty("end")),
        s.GetProperty("text").GetString(),
        s.GetProperty("words").EnumerateArray().Select(w => new AsrWord(
            GoldenData.Number(w.GetProperty("start")),
            GoldenData.Number(w.GetProperty("end")),
            w.GetProperty("word").ValueKind == JsonValueKind.Null ? null : w.GetProperty("word").GetString(),
            Optional(w.GetProperty("probability")))).ToList(),
        Optional(s.GetProperty("avg_logprob")),
        Optional(s.GetProperty("no_speech_prob")));

    private static double? Optional(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : GoldenData.Number(e);
}
