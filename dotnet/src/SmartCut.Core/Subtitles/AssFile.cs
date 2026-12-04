using System.Globalization;
using System.Text;

namespace SmartCut.Core.Subtitles;

/// <summary>
/// subtitles.write_ass: the ASS file for post-production and burning, with the caption style's
/// font, size, colours, outline, shadow, alignment and bottom margin, the captions paginated
/// like the SRT (but overlaps left as they are, as Python does).
/// </summary>
public static class AssFile
{
    /// <summary>_tc_ass: H:MM:SS.cc.</summary>
    public static string Timestamp(double t)
    {
        if (t < 0)
        {
            t = 0;
        }
        long h = (long)Py.FloorDiv(t, 3600);
        long m = (long)Py.FloorDiv(Py.Mod(t, 3600), 60);
        long s = (long)Py.Mod(t, 60);
        long cs = Py.RoundToInteger((t - Math.Truncate(t)) * 100);
        if (cs >= 100)
        {
            cs = 99;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{h}:{m:00}:{s:00}.{cs:00}");
    }

    /// <summary>_hex_to_ass: #RRGGBB (or #RGB) to &amp;HAABBGGRR, AA = round((1 − alpha) · 255) with alpha clamped to 0..1.</summary>
    public static string Colour(object? colour, object? alpha)
    {
        string c = PyObj.Truthy(colour) ? PyObj.Str(colour) : "#FFFFFF";
        c = c.TrimStart('#');
        if (c.Length == 3)
        {
            c = string.Concat(c.Select(ch => new string(ch, 2)));
        }
        string Part(int start) => start >= c.Length ? "" : c.Substring(start, Math.Min(2, c.Length - start));
        double a = PyObj.Float(alpha) ?? throw new FormatException("alpha 不是数字");
        long aa = Py.RoundToInteger(Py.Max(0.0, Py.Min(1.0, 1.0 - a)) * 255);
        return $"&H{aa:X2}{Part(4).ToUpperInvariant()}{Part(2).ToUpperInvariant()}{Part(0).ToUpperInvariant()}";
    }

    private static object? Get(IReadOnlyDictionary<string, object?> style, string key, object? fallback) =>
        style.TryGetValue(key, out object? value) ? value : fallback;

    /// <summary>Python int(value) for a style number: floats truncate, numeric strings parse.</summary>
    private static long Int(object? value) => value switch
    {
        long l => l,
        int i => i,
        bool b => b ? 1 : 0,
        double d => (long)Math.Truncate(d),
        string s when Py.TryParseInt(s, out long parsed) => parsed,
        _ => throw new FormatException($"invalid literal for int(): {PyObj.Str(value)}"),
    };

    /// <summary>The file text (lines ending in "\n") and how many dialogue lines it has.</summary>
    public static (string Text, int Count) Render(IReadOnlyList<Caption> segments, IReadOnlyDictionary<string, object?> style, int width, int height)
    {
        // paginate_segments: max(1, int(max_chars or style["max_chars"])) with max_chars = style.get("max_chars", 18).
        int mc = (int)Math.Max(1, Int(Get(style, "max_chars", 18L)));
        int ml = (int)Math.Max(1, Int(Get(style, "max_lines", 2L)));
        List<Caption> pages = Captions.Paginate(segments, mc, ml);
        var text = new StringBuilder();
        text.Append("[Script Info]\nScriptType: v4.00+\n")
            .Append(CultureInfo.InvariantCulture, $"PlayResX: {width}\nPlayResY: {height}\n")
            .Append("WrapStyle: 2\nScaledBorderAndShadow: yes\n\n[V4+ Styles]\n")
            .Append("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n")
            .Append("Style: Default,")
            .Append(PyObj.Str(Get(style, "font", "微软雅黑"))).Append(',')
            .Append(Int(Get(style, "size", 54L))).Append(',')
            .Append(Colour(Get(style, "color", "#FFFFFF"), 0.0)).Append(",&H00FFFFFF,")
            .Append(Colour(Get(style, "outline_color", "#101010"), 0.0)).Append(',')
            .Append(Colour(Get(style, "shadow_color", "#000000"), 1.0)).Append(",0,0,0,0,100,100,0,0,1,")
            .Append(PyObj.Str(Get(style, "outline", 3L))).Append(',')
            .Append(PyObj.Str(Get(style, "shadow", 2L))).Append(',')
            .Append(Int(Get(style, "align", 2L))).Append(",40,40,")
            .Append(Int(Get(style, "margin_v", 46L))).Append(",1\n\n")
            .Append("[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");
        int count = 0;
        foreach (var (a, b, caption) in pages)
        {
            List<string> lines = Py.SplitLines(CaptionText.Clean(caption));
            if (lines.Count == 0)
            {
                continue;
            }
            text.Append($"Dialogue: 0,{Timestamp(a)},{Timestamp(b)},Default,,0,0,0,,{string.Join("\\N", lines)}\n");
            count++;
        }
        return (text.ToString(), count);
    }

    /// <summary>Writes the file as Python's utf-8-sig text mode does on Windows: a BOM and CRLF line ends.</summary>
    public static int Write(string path, IReadOnlyList<Caption> segments, IReadOnlyDictionary<string, object?> style, int width, int height)
    {
        var (text, count) = Render(segments, style, width, height);
        File.WriteAllText(path, text.Replace("\n", "\r\n"), new UTF8Encoding(true));
        return count;
    }
}
