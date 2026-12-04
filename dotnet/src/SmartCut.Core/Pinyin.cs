using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace SmartCut.Core;

/// <summary>
/// The readings pypinyin gives one character in Style.NORMAL (tone marks removed, ü as v),
/// every heteronym in pypinyin's order. The table (Resources/pinyin.txt.gz) is pypinyin 0.55.0's
/// pinyin_dict (MIT, https://github.com/mozillazg/python-pinyin) converted line by line:
/// "&lt;code point hex&gt;\t&lt;reading,reading,…&gt;".
/// </summary>
public static class Pinyin
{
    private static readonly Lazy<Dictionary<int, string[]>> Table = new(Load);

    private static Dictionary<int, string[]> Load()
    {
        var table = new Dictionary<int, string[]>();
        using Stream? stream = typeof(Pinyin).Assembly.GetManifestResourceStream("SmartCut.Core.pinyin.txt.gz");
        if (stream is null)
        {
            return table;
        }
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }
            int tab = line.IndexOf('\t');
            if (tab > 0 && int.TryParse(line.AsSpan(0, tab), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
            {
                table[code] = line[(tab + 1)..].Split(',');
            }
        }
        return table;
    }

    /// <summary>pinyin(ch, style=NORMAL, heteronym=True)[0]: every reading, or the character itself when unknown.</summary>
    public static IReadOnlyList<string> Readings(int codePoint) =>
        Table.Value.TryGetValue(codePoint, out string[]? readings) ? readings : [char.ConvertFromUtf32(codePoint)];

    /// <summary>The first reading per character (lazy_pinyin without phrase segmentation); unknown characters are dropped as errors="ignore" does.</summary>
    public static List<string> FirstReadings(string text)
    {
        var output = new List<string>();
        foreach (int point in PyText.CodePoints(text))
        {
            if (Table.Value.TryGetValue(point, out string[]? readings))
            {
                output.Add(readings[0]);
            }
        }
        return output;
    }
}
