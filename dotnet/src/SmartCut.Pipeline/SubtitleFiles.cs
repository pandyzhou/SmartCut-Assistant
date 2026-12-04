using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Render;
using SmartCut.Core.Subtitles;

namespace SmartCut.Pipeline;

/// <summary>
/// The subtitle files the workflow delivers: the SRT beside a rendered video
/// (autocut.export_subs) and the Simplified/Traditional SRT pair beside a rebuilt Premiere
/// project (pr_subtitles.write_editable_tracks). The model-assisted steps of the Python
/// versions (re-listening to flagged words, context proofreading) are not ported; the ASR
/// text goes out as the index has it.
/// </summary>
public static class SubtitleFiles
{
    /// <summary>subtitles.DEFAULT_STYLE.</summary>
    public static Dictionary<string, object?> DefaultStyle() => new()
    {
        ["font"] = "思源黑体 CN Medium",
        ["size"] = 54L,
        ["color"] = "#FFFFFF",
        ["outline"] = 3L,
        ["outline_color"] = "#101010",
        ["shadow"] = 2L,
        ["shadow_color"] = "#000000",
        ["align"] = 2L,
        ["margin_v"] = 46L,
        ["max_chars"] = 15L,
        ["max_lines"] = 1L,
        ["semantic_target_chars"] = 15L,
        ["semantic_max_chars"] = 15L,
        ["outline_alpha"] = 0.0,
    };

    /// <summary>subtitles.load_style: the defaults with conf\subtitle_style.json laid over them.</summary>
    public static Dictionary<string, object?> LoadStyle(string home)
    {
        Dictionary<string, object?> style = DefaultStyle();
        string path = Path.Combine(home, "conf", "subtitle_style.json");
        try
        {
            if (File.Exists(path))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
                if (PyObj.FromJson(doc.RootElement) is Dictionary<string, object?> user)
                {
                    foreach (var (key, value) in user)
                    {
                        style[key] = value;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return style;
    }

    /// <summary>
    /// subtitles.get_segments without the audio-refined bounds: the sentences, with the
    /// proofread text where a parallel segments_proofread row has the same times.
    /// </summary>
    public static List<Caption> SourceSegments(IndexData data)
    {
        IReadOnlyList<object?> segments = PyObj.Items(data["segments"]);
        IReadOnlyList<object?> corrected = PyObj.Truthy(data["segments_proofread"]) ? PyObj.Items(data["segments_proofread"]) : [];
        var rows = new List<Caption>();
        for (int i = 0; i < segments.Count; i++)
        {
            if (segments[i] is not List<object?> { Count: >= 3 } seg || PyObj.Float(seg[0]) is not double a || PyObj.Float(seg[1]) is not double b)
            {
                continue;
            }
            string text = PyObj.Str(seg[2]);
            if (corrected.Count == segments.Count && corrected[i] is List<object?> { Count: >= 3 } fixedRow
                && PyObj.Float(fixedRow[0]) == a && PyObj.Float(fixedRow[1]) == b && Py.Strip(PyObj.Str(fixedRow[2])).Length > 0)
            {
                text = PyObj.Str(fixedRow[2]);
            }
            rows.Add(new Caption(a, b, text));
        }
        return rows;
    }

    private static int StyleInt(Dictionary<string, object?> style, string key, int fallback) =>
        style.TryGetValue(key, out object? value) && PyObj.Float(value) is double d ? (int)Math.Truncate(d) : fallback;

    /// <summary>
    /// export_subs: the sentences remapped onto the rendered timeline, paginated with the caption
    /// style, written as &lt;video stem&gt;_字幕.srt (for platforms) and _字幕.ass (for
    /// post-production, at the video's size). Null when nothing lands in the video.
    /// </summary>
    public static (string Srt, string Ass, int Count)? WriteRenderSubtitles(IndexData data, string video, SequenceTimeline timeline, string home,
        (int Width, int Height) size)
    {
        List<Caption> segments = SourceSegments(data);
        var (mapped, _) = Remap.RemapSegments(segments, Remap.RowsOf(timeline));
        if (mapped.Count == 0)
        {
            return null;
        }
        Dictionary<string, object?> style = LoadStyle(home);
        string stem = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(video))!, Path.GetFileNameWithoutExtension(video));
        string srt = stem + "_字幕.srt";
        string ass = stem + "_字幕.ass";
        int count = Captions.WriteSrt(srt, mapped, StyleInt(style, "max_chars", 18), StyleInt(style, "max_lines", 2));
        AssFile.Write(ass, mapped, style, size.Width, size.Height);
        return (srt, ass, count);
    }

    /// <summary>
    /// write_editable_tracks: the sentences remapped onto the compact Premiere sequence,
    /// split into semantic cues, paginated, overlaps repaired, then written once in
    /// Simplified and once in Traditional Chinese with identical timing, beside the project.
    /// </summary>
    public static Dictionary<string, object?> WriteEditableTracks(IndexData data, IReadOnlyList<Interval> keepSpans, string projectPath, string home, Action<string>? log = null)
    {
        var warnings = new List<string>();
        List<Caption> source = SourceSegments(data);
        IReadOnlyList<object?>? evidence = data["segment_evidence"] as List<object?>;
        var (rows, mappedEvidence, blocked) = Remap.MappedSegments(source, evidence, keepSpans);
        var quality = new Dictionary<string, object?>
        {
            ["timing_rows_blocked"] = (long)blocked.Count,
            ["blocked_rows"] = blocked.Select(b => (object?)b.ToPython()).ToList(),
        };
        if (blocked.Count > 0)
        {
            string examples = string.Join("、", blocked.Take(3).Select(b => $"{Py.FormatFixed(b.Start, 2)}~{Py.FormatFixed(b.End, 2)}秒 {b.Reason}"));
            string warning = $"已跳过 {blocked.Count} 条时间证据异常的字幕（{examples}）；视频与 PR 工程继续生成。";
            warnings.Add(warning);
            log?.Invoke("  " + warning);
        }
        if (rows.Count == 0)
        {
            warnings.Add("定稿时间轴没有可安全写入的台词，已跳过字幕轨，不影响工程。");
            quality["delivery_mode"] = "best_effort_nonblocking";
            return new Dictionary<string, object?>
            {
                ["tracks"] = new List<object?>(),
                ["count"] = 0L,
                ["quality"] = quality,
                ["warning"] = string.Join("; ", warnings.Distinct()),
            };
        }

        string directory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        Directory.CreateDirectory(directory);
        string stem = Path.GetFileNameWithoutExtension(projectPath);
        string simplifiedPath = Path.Combine(directory, stem + "_简体中文字幕.srt");
        string traditionalPath = Path.Combine(directory, stem + "_繁体中文字幕.srt");
        Dictionary<string, object?> style = LoadStyle(home);

        List<Caption> simplified = rows.Select(r => r with { Text = OpenCcConverter.ToSimplified(r.Text) }).ToList();
        int mappedCount = simplified.Count;
        var (cues, cueEvidence) = SemanticCues.Build(
            simplified, mappedEvidence.Cast<object?>().ToList(),
            targetChars: StyleInt(style, "semantic_target_chars", 15),
            maxChars: StyleInt(style, "semantic_max_chars", 15));
        quality["semantic_caption_source_rows"] = (long)mappedCount;
        quality["semantic_caption_rows"] = (long)cues.Count;
        quality["semantic_caption_splits"] = (long)Math.Max(0, cues.Count - mappedCount);
        quality["delivery_mode"] = "best_effort_nonblocking";
        quality["delivery_warnings"] = warnings.Distinct().Select(w => (object?)w).ToList();
        List<Caption> pages = Captions.Paginate(cues, StyleInt(style, "max_chars", 18), StyleInt(style, "max_lines", 2), cueEvidence.Cast<object?>().ToList());
        var (normalized, repairs) = Captions.NormalizeOverlaps(pages);
        quality["caption_overlap_repairs"] = (long)repairs;
        List<Caption> traditional = normalized.Select(r => r with { Text = OpenCcConverter.ToTraditional(r.Text) }).ToList();
        int maxChars = StyleInt(style, "max_chars", 18);
        int maxLines = StyleInt(style, "max_lines", 2);
        int simplifiedCount = Captions.WriteSrt(simplifiedPath, normalized, maxChars, maxLines, paginated: true);
        int traditionalCount = Captions.WriteSrt(traditionalPath, traditional, maxChars, maxLines, paginated: true);
        if (simplifiedCount != traditionalCount)
        {
            throw new InvalidOperationException("简体和繁体字幕条数不一致");
        }
        return new Dictionary<string, object?>
        {
            ["count"] = (long)simplifiedCount,
            ["converter"] = "opencc-s2t",
            ["quality"] = quality,
            ["warning"] = string.Join("; ", warnings.Distinct()),
            ["tracks"] = new List<object?>
            {
                new Dictionary<string, object?> { ["name"] = "简体中文", ["language"] = "zh-Hans", ["path"] = simplifiedPath, ["count"] = (long)simplifiedCount },
                new Dictionary<string, object?> { ["name"] = "繁体中文", ["language"] = "zh-Hant", ["path"] = traditionalPath, ["count"] = (long)traditionalCount },
            },
        };
    }
}
