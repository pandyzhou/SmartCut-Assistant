using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Premiere;

namespace SmartCut.Tests;

/// <summary>PrWorkflow and SequenceText against pr_workflow.py and sync_server.load_sequence.</summary>
public class PrWorkflowGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("pr_workflow");
        foreach (JsonElement c in GoldenData.Cases("pr_workflow"))
        {
            switch (c.GetProperty("fn").GetString())
            {
                case "canonical_keep_spans":
                    CheckSpans(bad, c);
                    break;
                case "delete_ranges_from_keep":
                    CheckDeletes(bad, c);
                    break;
                case "operations_for_ranges":
                    CheckOperations(bad, c);
                    break;
                case "sequence_fingerprint":
                {
                    PrSequence? sequence = GoldenData.Sequence(c.GetProperty("sequence"));
                    string cwd = c.GetProperty("cwd").GetString()!;
                    string want = c.GetProperty("result").GetString()!;
                    string got = GoldenData.Try(() => PrWorkflow.SequenceFingerprint(sequence, cwd));
                    bad.Check(got == want, () => $"sequence_fingerprint({c.GetProperty("sequence").GetRawText()}) 应为 {want}，C# 得到 {got}");
                    break;
                }
                case "load_sequence":
                    CheckSequenceText(bad, c);
                    break;
                default:
                    bad.Check(false, () => $"未知函数：{c.GetProperty("fn")}");
                    break;
            }
        }
        bad.AssertNone();
    }

    private static void CheckSpans(Mismatches bad, JsonElement c)
    {
        List<Interval> rows = GoldenData.Spans(c.GetProperty("rows"));
        List<Interval> wantNormalized = GoldenData.Spans(c.GetProperty("normalized"));
        List<Interval> want = GoldenData.Spans(c.GetProperty("result"));
        List<Interval> gotNormalized = PrWorkflow.NormalizedSpans(rows);
        List<Interval> got = PrWorkflow.CanonicalKeepSpans(rows);
        string input = c.GetProperty("rows").GetRawText();
        bad.Check(SameSpans(gotNormalized, wantNormalized),
            () => $"_normalized_spans({input}) 应为 {GoldenData.Show(wantNormalized)}，C# 得到 {GoldenData.Show(gotNormalized)}");
        bad.Check(SameSpans(got, want),
            () => $"canonical_keep_spans({input}) 应为 {GoldenData.Show(want)}，C# 得到 {GoldenData.Show(got)}");
    }

    private static void CheckDeletes(Mismatches bad, JsonElement c)
    {
        List<PrClip> clips = GoldenData.Clips(c.GetProperty("clips"));
        List<Interval> keep = GoldenData.Spans(c.GetProperty("keep"));
        List<PrDeleteRange> want = Ranges(c.GetProperty("result"));
        List<PrDeleteRange> got = PrWorkflow.DeleteRangesFromKeep(clips, keep);
        bad.Check(
            got.Count == want.Count && got.Zip(want).All(p => SameRange(p.First, p.Second)),
            () => $"delete_ranges_from_keep({c.GetProperty("clips").GetRawText()}, {c.GetProperty("keep").GetRawText()}) 应为 {Show(want)}，C# 得到 {Show(got)}");
    }

    private static void CheckOperations(Mismatches bad, JsonElement c)
    {
        List<PrClip> clips = GoldenData.Clips(c.GetProperty("clips"));
        List<PrDeleteRange> ranges = Ranges(c.GetProperty("ranges"));
        List<PrOperation> got = PrWorkflow.OperationsForRanges(ranges, clips);
        var want = c.GetProperty("result").EnumerateArray().Select(op => new PrOperation(
            op.GetProperty("op").GetString()!,
            op.TryGetProperty("t", out JsonElement t) ? GoldenData.Number(t) : (double?)null,
            op.TryGetProperty("k", out JsonElement k) ? k.GetString() : null,
            op.TryGetProperty("expected", out JsonElement e) ? GoldenData.Number(e) : (double?)null)).ToList();
        bad.Check(
            got.Count == want.Count && got.Zip(want).All(p => SameOperation(p.First, p.Second)),
            () => $"operations_for_ranges({c.GetProperty("ranges").GetRawText()}) 应为 {c.GetProperty("result").GetRawText()}，C# 得到 {string.Join(", ", got)}");
    }

    private static void CheckSequenceText(Mismatches bad, JsonElement c)
    {
        string text = c.GetProperty("text").GetString()!;
        string cwd = c.GetProperty("cwd").GetString()!;
        JsonElement want = c.GetProperty("result");
        PrSequence? got = SequenceText.Parse(text);
        string input = PyJson.Dumps(text);
        if (want.ValueKind == JsonValueKind.Null || got is null)
        {
            bad.Check(want.ValueKind == JsonValueKind.Null && got is null,
                () => $"load_sequence({input}) 应为 {want.GetRawText()}，C# 得到 {(got is null ? "null" : "一个序列")}");
            return;
        }
        var head = want.GetProperty("head").EnumerateArray().Select(x => x.GetString()!).ToList();
        bad.Check(head.SequenceEqual(got.Head), () => $"load_sequence({input}) 的 head 应为 {PyJson.Dumps(head)}，C# 得到 {PyJson.Dumps(got.Head)}");
        bad.Check(GoldenData.Str(want, "name") == got.Name, () => $"load_sequence({input}) 的 name 应为 {GoldenData.Str(want, "name")}，C# 得到 {got.Name}");
        bad.Check(GoldenData.Str(want, "project_path") == got.ProjectPath,
            () => $"load_sequence({input}) 的 project_path 应为 {GoldenData.Str(want, "project_path")}，C# 得到 {got.ProjectPath}");

        var tracks = want.GetProperty("tracks").EnumerateArray()
            .Select(x => new PrTrack(GoldenData.Str(x, "kind"), GoldenData.Int(x, "track"), GoldenData.Bool(x, "muted"))).ToList();
        bad.Check(tracks.SequenceEqual(got.Tracks),
            () => $"load_sequence({input}) 的 tracks 应为 {string.Join(", ", tracks)}，C# 得到 {string.Join(", ", got.Tracks)}");

        CheckClips(bad, input, "clips", GoldenData.Clips(want.GetProperty("clips")), got.Clips);
        CheckClips(bad, input, "video", GoldenData.Clips(want.GetProperty("video")), got.Video);
        CheckClips(bad, input, "audio", GoldenData.Clips(want.GetProperty("audio")), got.Audio);

        string wantFingerprint = c.GetProperty("fingerprint").GetString()!;
        string gotFingerprint = GoldenData.Try(() => PrWorkflow.SequenceFingerprint(got, cwd));
        bad.Check(gotFingerprint == wantFingerprint,
            () => $"load_sequence({input}) 之后的 sequence_fingerprint 应为 {wantFingerprint}，C# 得到 {gotFingerprint}");
    }

    private static void CheckClips(Mismatches bad, string input, string field, List<PrClip> want, IReadOnlyList<PrClip> got)
    {
        bad.Check(
            want.Count == got.Count && want.Zip(got).All(p => SameClip(p.First, p.Second)),
            () => $"load_sequence({input}) 的 {field} 应为 {string.Join(", ", want)}，C# 得到 {string.Join(", ", got)}");
    }

    private static List<PrDeleteRange> Ranges(JsonElement array) => array.EnumerateArray()
        .Select(r => new PrDeleteRange(
            GoldenData.Number(r.GetProperty("start")),
            GoldenData.Number(r.GetProperty("end")),
            GoldenData.Number(r.GetProperty("expected")),
            r.GetProperty("clip").GetInt32()))
        .ToList();

    private static bool SameSpans(List<Interval> a, List<Interval> b) =>
        a.Count == b.Count && a.Zip(b).All(p => GoldenData.Same(p.First.Start, p.Second.Start) && GoldenData.Same(p.First.End, p.Second.End));

    private static bool SameRange(PrDeleteRange a, PrDeleteRange b) =>
        GoldenData.Same(a.Start, b.Start) && GoldenData.Same(a.End, b.End) && GoldenData.Same(a.Expected, b.Expected) && a.Clip == b.Clip;

    private static bool SameOperation(PrOperation a, PrOperation b) =>
        a.Op == b.Op && GoldenData.Same(a.T, b.T) && a.K == b.K && GoldenData.Same(a.Expected, b.Expected);

    private static bool SameClip(PrClip a, PrClip b) =>
        a.Kind == b.Kind && a.Track == b.Track && a.Name == b.Name && a.Path == b.Path
        && GoldenData.Same(a.Start, b.Start) && GoldenData.Same(a.End, b.End)
        && GoldenData.Same(a.In, b.In) && GoldenData.Same(a.Out, b.Out);

    private static string Show(IEnumerable<PrDeleteRange> ranges) =>
        "[" + string.Join(", ", ranges.Select(r => $"({Py.Repr(r.Start)}, {Py.Repr(r.End)}, {Py.Repr(r.Expected)}, clip {r.Clip})")) + "]";
}
