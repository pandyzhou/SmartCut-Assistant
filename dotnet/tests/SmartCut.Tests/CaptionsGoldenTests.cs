using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Subtitles;

namespace SmartCut.Tests;

/// <summary>CaptionText and Captions against subtitles.py.</summary>
public class CaptionsGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("captions");
        foreach (JsonElement c in GoldenData.Cases("captions"))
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
            case "clean_caption_text":
                return CaptionText.Clean(c.GetProperty("text").GetString());
            case "semantic_caption_chunks":
                return Strings(CaptionText.SemanticChunks(
                    c.GetProperty("text").GetString(),
                    c.GetProperty("target").GetInt32(),
                    c.GetProperty("max").GetInt32(),
                    c.GetProperty("min").GetInt32()));
            case "_wrap":
                return Strings(CaptionText.Wrap(c.GetProperty("text").GetString(), c.GetProperty("max_chars").GetInt32(), c.GetProperty("max_lines").GetInt32()));
            case "_balanced_pages":
                return Strings(CaptionText.BalancedPages(c.GetProperty("text").GetString(), c.GetProperty("max_chars").GetInt32(), c.GetProperty("max_lines").GetInt32()));
            case "_word_boundary_times":
            {
                var words = PyObj.Items(PyObj.FromJson(c.GetProperty("words")));
                Dictionary<int, double>? times = Captions.WordBoundaryTimes(
                    c.GetProperty("text").GetString()!, words,
                    GoldenData.Number(c.GetProperty("start")), GoldenData.Number(c.GetProperty("end")));
                return times?.OrderBy(p => p.Key).Select(p => (object?)new List<object?> { (long)p.Key, p.Value }).ToList();
            }
            case "paginate_segments":
                return CaptionRows(Captions.Paginate(
                    Segments(c.GetProperty("segments")),
                    c.GetProperty("max_chars").GetInt32(),
                    c.GetProperty("max_lines").GetInt32(),
                    WordSegments(c.GetProperty("word_segments"))));
            case "normalize_caption_overlaps":
            {
                var (captions, repairs) = Captions.NormalizeOverlaps(Segments(c.GetProperty("segments")));
                return new Dictionary<string, object?> { ["segments"] = CaptionRows(captions), ["repairs"] = (long)repairs };
            }
            case "write_srt":
            {
                var (text, count) = Captions.RenderSrt(
                    Segments(c.GetProperty("segments")),
                    c.GetProperty("max_chars").GetInt32(),
                    c.GetProperty("max_lines").GetInt32(),
                    WordSegments(c.GetProperty("word_segments")),
                    c.GetProperty("paginated").GetBoolean());
                return new Dictionary<string, object?> { ["text"] = text.Replace("\n", "\r\n"), ["count"] = (long)count };
            }
            case "_tc_srt":
                return Captions.TimestampSrt(GoldenData.Number(c.GetProperty("t")));
            default:
                throw new InvalidDataException($"未知函数：{fn}");
        }
    }

    private static List<object?> Strings(IEnumerable<string> items) => items.Select(s => (object?)s).ToList();

    private static List<Caption> Segments(JsonElement rows) => rows.EnumerateArray()
        .Select(r => new Caption(GoldenData.Number(r[0]), GoldenData.Number(r[1]), r[2].GetString()!))
        .ToList();

    private static IReadOnlyList<object?>? WordSegments(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : PyObj.Items(PyObj.FromJson(value));

    private static List<object?> CaptionRows(IEnumerable<Caption> captions) =>
        captions.Select(cap => (object?)new List<object?> { cap.Start, cap.End, cap.Text }).ToList();

    private static string Inputs(JsonElement c)
    {
        string text = string.Join(", ", c.EnumerateObject()
            .Where(p => p.Name is not "fn" and not "result")
            .Select(p => $"{p.Name}={p.Value.GetRawText()}"));
        return text.Length > 600 ? text[..600] + "…" : text;
    }
}
