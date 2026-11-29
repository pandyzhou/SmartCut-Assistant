using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Render;
using SmartCut.Core.Subtitles;

namespace SmartCut.Tests;

/// <summary>Remap, SemanticCues and SequenceMatcher against subtitles.py, pr_subtitles.py and difflib.</summary>
public class RemapGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("remap");
        foreach (JsonElement c in GoldenData.Cases("remap"))
        {
            string fn = c.GetProperty("fn").GetString()!;
            object? got;
            try
            {
                got = Run(fn, c);
            }
            catch (Exception ex)
            {
                got = $"<{ex.GetType().Name}: {ex.Message}>";
            }
            string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
            string actual = PyJson.Dumps(got);
            bad.Check(want == actual, () => $"{fn}：{GoldenData.FirstDifference(want, actual)}\n  输入：{Inputs(c)}");
        }
        bad.AssertNone();
    }

    private static object? Run(string fn, JsonElement c)
    {
        switch (fn)
        {
            case "sequence_matcher":
            {
                var matcher = new SequenceMatcher(
                    PyText.CodePoints(c.GetProperty("a").GetString()!),
                    PyText.CodePoints(c.GetProperty("b").GetString()!));
                return matcher.GetOpcodes()
                    .Select(op => (object?)new List<object?> { op.Tag, (long)op.I1, (long)op.I2, (long)op.J1, (long)op.J2 })
                    .ToList();
            }
            case "timing_alignment_issue":
                return Remap.TimingAlignmentIssue(
                    GoldenData.Number(c.GetProperty("start")),
                    GoldenData.Number(c.GetProperty("end")),
                    c.GetProperty("text").GetString(),
                    PyObj.FromJson(c.GetProperty("evidence")));
            case "sanitize_source_segments":
            {
                var (kept, keptEvidence, blocked) = Remap.SanitizeSourceSegments(
                    Segments(c.GetProperty("segments")), WordSegments(c.GetProperty("word_segments")));
                return new Dictionary<string, object?>
                {
                    ["kept"] = Rows(kept),
                    ["kept_evidence"] = keptEvidence,
                    ["blocked"] = blocked.Select(b => (object?)b.ToPython()).ToList(),
                };
            }
            case "_crop_text_to_window":
            {
                JsonElement window = c.GetProperty("window");
                JsonElement segment = c.GetProperty("segment");
                return Remap.CropTextToWindow(
                    c.GetProperty("text").GetString(), PyObj.FromJson(c.GetProperty("evidence")),
                    GoldenData.Number(window[0]), GoldenData.Number(window[1]),
                    GoldenData.Number(segment[0]), GoldenData.Number(segment[1]));
            }
            case "_corrected_char_words":
                return Remap.CorrectedCharWords(c.GetProperty("text").GetString(), PyObj.FromJson(c.GetProperty("evidence")))
                    .Select(d => (object?)d).ToList();
            case "remap":
            {
                var (timeline, total) = Remap.KeepTimeline(GoldenData.Spans(c.GetProperty("keep")));
                var (rows, evidence) = Remap.RemapSegments(Segments(c.GetProperty("segments")), timeline, WordSegments(c.GetProperty("word_segments")));
                return new Dictionary<string, object?>
                {
                    ["rows"] = Rows(rows),
                    ["evidence"] = evidence.Select(d => (object?)d).ToList(),
                    ["timeline"] = timeline.Select(t => (object?)new List<object?> { t.OutputStart, t.SourceStart, t.Duration }).ToList(),
                    ["total"] = total,
                };
            }
            case "remap_sequence":
            {
                var pieces = c.GetProperty("pieces").EnumerateArray().Select(Piece).ToList();
                var tracks = c.GetProperty("tracks").EnumerateArray().Select(t => t.GetInt32()).ToList();
                SequenceTimeline sequence = SequenceTimeline.Build(pieces, tracks);
                var (rows, evidence) = Remap.RemapSegments(Segments(c.GetProperty("segments")), Remap.RowsOf(sequence), WordSegments(c.GetProperty("word_segments")));
                return new Dictionary<string, object?>
                {
                    ["rows"] = Rows(rows),
                    ["evidence"] = evidence.Select(d => (object?)d).ToList(),
                };
            }
            case "mapped_segments":
            {
                var (rows, evidence, blocked) = Remap.MappedSegments(
                    Segments(c.GetProperty("segments")), WordSegments(c.GetProperty("word_segments")), GoldenData.Spans(c.GetProperty("keep")));
                return new Dictionary<string, object?>
                {
                    ["rows"] = Rows(rows),
                    ["evidence"] = evidence.Select(d => (object?)d).ToList(),
                    ["blocked"] = blocked.Select(b => (object?)b.ToPython()).ToList(),
                };
            }
            case "semantic_segment_cues":
            {
                var (rows, evidence) = SemanticCues.Build(
                    Segments(c.GetProperty("segments")), WordSegments(c.GetProperty("word_segments")),
                    c.GetProperty("target").GetInt32(), c.GetProperty("max").GetInt32(), c.GetProperty("min").GetInt32());
                return new Dictionary<string, object?>
                {
                    ["rows"] = Rows(rows),
                    ["evidence"] = evidence.Select(d => (object?)d).ToList(),
                };
            }
            default:
                throw new InvalidDataException($"未知函数：{fn}");
        }
    }

    private static RenderPiece? Piece(JsonElement p) => p[0].GetString() switch
    {
        "trim" => (RenderPiece)new TrimPiece(GoldenData.Number(p[1]), GoldenData.Number(p[2])),
        "bridge" => new BridgePiece(Pair(p[1]), Pair(p[2])),
        "audio_bridge" => new AudioBridgePiece(Pair(p[1]), Pair(p[2])),
        "chapter" => new ChapterPiece(GoldenData.Number(p[1])),
        _ => throw new InvalidDataException(p.GetRawText()),
    };

    private static Interval Pair(JsonElement pair) => new(GoldenData.Number(pair[0]), GoldenData.Number(pair[1]));

    private static List<Caption> Segments(JsonElement rows) => rows.EnumerateArray()
        .Select(r => new Caption(GoldenData.Number(r[0]), GoldenData.Number(r[1]), r[2].GetString()!))
        .ToList();

    private static IReadOnlyList<object?>? WordSegments(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : PyObj.Items(PyObj.FromJson(value));

    private static List<object?> Rows(IEnumerable<Caption> captions) =>
        captions.Select(cap => (object?)new List<object?> { cap.Start, cap.End, cap.Text }).ToList();

    private static string Inputs(JsonElement c)
    {
        string text = string.Join(", ", c.EnumerateObject()
            .Where(p => p.Name is not "fn" and not "result")
            .Select(p => $"{p.Name}={p.Value.GetRawText()}"));
        return text.Length > 700 ? text[..700] + "…" : text;
    }
}
