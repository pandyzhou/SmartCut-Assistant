using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Core.Render;

namespace SmartCut.Tests;

/// <summary>AutoCut and SequenceTimeline against autocut.py.</summary>
public class AutoCutGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("autocut");
        foreach (JsonElement c in GoldenData.Cases("autocut"))
        {
            string fn = c.GetProperty("fn").GetString()!;
            switch (fn)
            {
                case "_merge":
                    CheckSpans(bad, c, fn, AutoCut.Merge(GoldenData.Spans(c.GetProperty("spans")), GoldenData.Number(c.GetProperty("gap"))));
                    break;
                case "subtract":
                    CheckSpans(bad, c, fn, AutoCut.Subtract(GoldenData.Spans(c.GetProperty("segments")), GoldenData.Spans(c.GetProperty("remove"))));
                    break;
                case "intersect":
                    CheckSpans(bad, c, fn, AutoCut.Intersect(GoldenData.Spans(c.GetProperty("segments")), GoldenData.Spans(c.GetProperty("keep"))));
                    break;
                case "keep_segments":
                    CheckSpans(bad, c, fn, AutoCut.KeepSegments(GoldenData.Spans(c.GetProperty("cuts")), GoldenData.Number(c.GetProperty("duration"))));
                    break;
                case "seam_out_times":
                {
                    List<double> want = GoldenData.Numbers(c.GetProperty("result"));
                    List<double> got = SequenceTimeline.SeamOutTimes(Pieces(c.GetProperty("pieces")).Select(p => p!));
                    bad.Check(want.Count == got.Count && want.Zip(got).All(p => GoldenData.Same(p.First, p.Second)),
                        () => $"seam_out_times({c.GetProperty("pieces").GetRawText()}) 应为 [{string.Join(", ", want.Select(Py.Repr))}]，C# 得到 [{string.Join(", ", got.Select(Py.Repr))}]");
                    break;
                }
                case "build_sequence_timeline":
                    CheckTimeline(bad, c);
                    break;
                default:
                    bad.Check(false, () => $"未知函数：{fn}");
                    break;
            }
        }
        bad.AssertNone();
    }

    private static void CheckSpans(Mismatches bad, JsonElement c, string fn, List<Interval> got)
    {
        List<Interval> want = GoldenData.Spans(c.GetProperty("result"));
        bad.Check(GoldenData.SameSpans(got, want), () => $"{fn}({Arguments(c)}) 应为 {GoldenData.Show(want)}，C# 得到 {GoldenData.Show(got)}");
    }

    private static void CheckTimeline(Mismatches bad, JsonElement c)
    {
        var timeline = SequenceTimeline.Build(
            Pieces(c.GetProperty("pieces")),
            Ints(c.GetProperty("tracks")),
            Ints(c.GetProperty("fixed_tracks")),
            Ints(c.GetProperty("free_tracks")),
            c.GetProperty("piece_offsets").ValueKind == JsonValueKind.Array ? GoldenData.Numbers(c.GetProperty("piece_offsets")) : null);
        JsonElement result = c.GetProperty("result");
        var wantPayload = (Dictionary<string, object?>)GoldenData.ToObject(result)!;
        wantPayload.Remove("sequence_revision");
        string want = PyJson.Dumps(wantPayload);
        string got = PyJson.Dumps(timeline.ToPython(includeRevision: false));
        string wantRevision = result.GetProperty("sequence_revision").GetString()!;
        bad.Check(want == got && wantRevision == timeline.SequenceRevision,
            () => $"build_sequence_timeline({Arguments(c)})：修订号 Python {wantRevision} / C# {timeline.SequenceRevision}；{GoldenData.FirstDifference(want, got)}");
    }

    /// <summary>Pieces as Python writes them: ["trim", a, b], ["bridge"|"audio_bridge", [a, b], [c, d]], ["chapter", seconds].</summary>
    private static List<RenderPiece?> Pieces(JsonElement array) => array.EnumerateArray().Select(Piece).ToList();

    private static RenderPiece? Piece(JsonElement p)
    {
        switch (p[0].GetString())
        {
            case "trim":
                return new TrimPiece(GoldenData.Number(p[1]), GoldenData.Number(p[2]));
            case "bridge":
                return new BridgePiece(Pair(p[1]), Pair(p[2]));
            case "audio_bridge":
                return new AudioBridgePiece(Pair(p[1]), Pair(p[2]));
            case "chapter":
                return new ChapterPiece(GoldenData.Number(p[1]));
            default:
                throw new InvalidDataException($"未知片段：{p.GetRawText()}");
        }
    }

    private static Interval Pair(JsonElement pair) => new(GoldenData.Number(pair[0]), GoldenData.Number(pair[1]));

    private static List<int>? Ints(JsonElement e) =>
        e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(x => x.GetInt32()).ToList() : null;

    private static string Arguments(JsonElement c) => string.Join(", ", c.EnumerateObject()
        .Where(p => p.Name is not "fn" and not "result")
        .Select(p => $"{p.Name}={p.Value.GetRawText()}"));
}
