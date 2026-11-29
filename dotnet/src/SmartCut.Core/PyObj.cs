using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SmartCut.Core;

/// <summary>
/// Python values decoded from JSON (dict, list, str, int, float, bool, None) and the loose
/// ways the original code reads them: dict.get, float(), str(), truthiness. Word and segment
/// evidence travels through the pipeline as such dicts, extra keys and all.
/// </summary>
public static class PyObj
{
    /// <summary>A JSON value as Python's json module decodes it: Dictionary, List, string, long, double, bool or null.</summary>
    public static object? FromJson(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().Aggregate(new Dictionary<string, object?>(), (map, p) =>
        {
            map[p.Name] = FromJson(p.Value);
            return map;
        }),
        JsonValueKind.Array => e.EnumerateArray().Select(FromJson).ToList(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetRawText().IndexOfAny(['.', 'e', 'E']) >= 0
            ? (object)double.Parse(e.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture)
            : (object)long.Parse(e.GetRawText(), CultureInfo.InvariantCulture),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    /// <summary>dict.get(key, fallback).</summary>
    public static object? Get(Dictionary<string, object?> map, string key, object? fallback = null) =>
        map.TryGetValue(key, out object? value) ? value : fallback;

    /// <summary>Python float(v); null where it raises TypeError or ValueError.</summary>
    public static double? Float(object? value) => value switch
    {
        double d => d,
        long l => l,
        int i => i,
        bool b => b ? 1.0 : 0.0,
        string s => Py.TryParseFloat(s, out double parsed) ? parsed : (double?)null,
        _ => null,
    };

    /// <summary>Python truthiness.</summary>
    public static bool Truthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        long l => l != 0,
        int i => i != 0,
        double d => d != 0,
        string s => s.Length > 0,
        ICollection c => c.Count > 0,
        _ => true,
    };

    /// <summary>Python str(v) for scalars; lists and dicts as their JSON text (the original never prints those).</summary>
    public static string Str(object? value) => value switch
    {
        null => "None",
        string s => s,
        bool b => b ? "True" : "False",
        long l => l.ToString(CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        double d => Py.Repr(d),
        _ => PyJson.Dumps(value),
    };

    /// <summary>The usual word text lookup: word.get("word", word.get("text", fallback)).</summary>
    public static object? WordText(Dictionary<string, object?> word, object? fallback = null) =>
        word.TryGetValue("word", out object? w) ? w : word.TryGetValue("text", out object? t) ? t : fallback;

    /// <summary>float(word["start"]), float(word["end"]); false where Python raises KeyError, TypeError or ValueError.</summary>
    public static bool TryTimes(Dictionary<string, object?> word, out double start, out double end)
    {
        start = end = 0;
        if (!word.TryGetValue("start", out object? s) || Float(s) is not double a)
        {
            return false;
        }
        if (!word.TryGetValue("end", out object? e) || Float(e) is not double b)
        {
            return false;
        }
        start = a;
        end = b;
        return true;
    }

    /// <summary>The items of a value that Python would iterate as a list; anything else iterates as nothing useful.</summary>
    public static IReadOnlyList<object?> Items(object? value) => value as IReadOnlyList<object?> ?? Array.Empty<object?>();

    /// <summary>A shallow copy, as dict(d).</summary>
    public static Dictionary<string, object?> Copy(Dictionary<string, object?> map) => new(map);
}

/// <summary>
/// Python str operations that count code points rather than UTF-16 units, and the Unicode
/// character classes of Python's re module (\s, \w).
/// </summary>
public static class PyText
{
    public static int[] CodePoints(string s)
    {
        var points = new List<int>(s.Length);
        foreach (Rune rune in s.EnumerateRunes())
        {
            points.Add(rune.Value);
        }
        return points.ToArray();
    }

    public static string FromCodePoints(IEnumerable<int> points)
    {
        var sb = new StringBuilder();
        foreach (int point in points)
        {
            sb.Append(char.ConvertFromUtf32(point));
        }
        return sb.ToString();
    }

    /// <summary>Python <c>str.split()</c> with no arguments: whitespace runs separate, none kept at the ends.</summary>
    public static List<string> SplitWhitespace(string s)
    {
        var parts = new List<string>();
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && Py.IsSpace(s[i]))
            {
                i++;
            }
            int start = i;
            while (i < s.Length && !Py.IsSpace(s[i]))
            {
                i++;
            }
            if (i > start)
            {
                parts.Add(s[start..i]);
            }
        }
        return parts;
    }

    /// <summary>
    /// Python <c>str.casefold()</c> for the text SmartCut's glossaries hold: lower case, plus
    /// the full foldings Python applies to sharp s, final sigma, micro, long s and the Latin
    /// ligatures. (Python folds a few more scripts specially; glossaries do not use them.)
    /// </summary>
    public static string CaseFold(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            switch ((int)c)
            {
                case 0x00DF or 0x1E9E:
                    sb.Append("ss");
                    break;
                case 0x03C2:
                    sb.Append((char)0x03C3);
                    break;
                case 0x00B5:
                    sb.Append((char)0x03BC);
                    break;
                case 0x017F:
                    sb.Append('s');
                    break;
                case 0x0130:
                    sb.Append('i').Append((char)0x0307);
                    break;
                case 0xFB00:
                    sb.Append("ff");
                    break;
                case 0xFB01:
                    sb.Append("fi");
                    break;
                case 0xFB02:
                    sb.Append("fl");
                    break;
                case 0xFB03:
                    sb.Append("ffi");
                    break;
                case 0xFB04:
                    sb.Append("ffl");
                    break;
                case 0xFB05 or 0xFB06:
                    sb.Append("st");
                    break;
                default:
                    sb.Append(char.ToLowerInvariant(c));
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>len(s).</summary>
    public static int Length(string s)
    {
        int count = 0;
        foreach (Rune _ in s.EnumerateRunes())
        {
            count++;
        }
        return count;
    }

    /// <summary>s[start:end] with Python's clamping and negative indices.</summary>
    public static string Slice(string s, int? start = null, int? end = null)
    {
        int[] points = CodePoints(s);
        int n = points.Length;
        int from = Clamp(start ?? 0, n);
        int to = Clamp(end ?? n, n);
        return to <= from ? "" : FromCodePoints(points[from..to]);
    }

    private static int Clamp(int index, int n)
    {
        if (index < 0)
        {
            index += n;
        }
        return Math.Max(0, Math.Min(n, index));
    }

    /// <summary>s.find(sub, start) in code points.</summary>
    public static int Find(int[] s, int[] sub, int start)
    {
        for (int i = Math.Max(0, start); i + sub.Length <= s.Length; i++)
        {
            bool match = true;
            for (int k = 0; k < sub.Length; k++)
            {
                if (s[i + k] != sub[k])
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Python's \s and str.isspace() for one code point.</summary>
    public static bool IsSpace(int point) => point <= 0xFFFF && Py.IsSpace((char)point);

    /// <summary>str.isalnum() for one code point: letters (L*) and numbers (N*).</summary>
    public static bool IsAlnum(int point) => CharUnicodeInfo.GetUnicodeCategory(point) switch
    {
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
            or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => true,
        _ => false,
    };

    /// <summary>ASCII letter or digit (c.isascii() and c.isalnum()).</summary>
    public static bool IsAsciiAlnum(int point) => point is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    /// <summary>re.sub(r"\s+", replacement, s).</summary>
    public static string CollapseSpace(string s, string replacement)
    {
        var sb = new StringBuilder(s.Length);
        bool inSpace = false;
        foreach (Rune rune in s.EnumerateRunes())
        {
            if (IsSpace(rune.Value))
            {
                if (!inSpace)
                {
                    sb.Append(replacement);
                }
                inSpace = true;
            }
            else
            {
                sb.Append(rune.ToString());
                inSpace = false;
            }
        }
        return sb.ToString();
    }

    /// <summary>re.sub(r"\s+", "", str(value or "")): the text without any whitespace.</summary>
    public static string Compact(object? value) => CollapseSpace(PyObj.Truthy(value) ? PyObj.Str(value) : "", "");

    /// <summary>len(re.sub(r"[\s\W_]+", "", s)): how many letters and digits the text has.</summary>
    public static int VisibleLength(string s) => s.EnumerateRunes().Count(r => IsAlnum(r.Value));

    /// <summary>str.strip().</summary>
    public static string Strip(string s) => Py.Strip(s);

    /// <summary>str.lstrip().</summary>
    public static string LStrip(string s)
    {
        int i = 0;
        while (i < s.Length && Py.IsSpace(s[i]))
        {
            i++;
        }
        return s[i..];
    }

    /// <summary>str.rstrip().</summary>
    public static string RStrip(string s)
    {
        int end = s.Length;
        while (end > 0 && Py.IsSpace(s[end - 1]))
        {
            end--;
        }
        return s[..end];
    }

    /// <summary>The last code point of a non-empty string, as a string (s[-1]).</summary>
    public static string Last(string s) => Slice(s, -1);

    /// <summary>The first code point of a non-empty string, as a string (s[0]).</summary>
    public static string First(string s) => Slice(s, 0, 1);

    /// <summary>Orders strings by code point, as Python compares str.</summary>
    public static int Compare(string? x, string? y)
    {
        if (x is null || y is null)
        {
            return (x is null ? 0 : 1) - (y is null ? 0 : 1);
        }
        var left = x.EnumerateRunes().GetEnumerator();
        var right = y.EnumerateRunes().GetEnumerator();
        while (true)
        {
            bool hasLeft = left.MoveNext();
            bool hasRight = right.MoveNext();
            if (!hasLeft || !hasRight)
            {
                return hasLeft.CompareTo(hasRight);
            }
            int order = left.Current.Value.CompareTo(right.Current.Value);
            if (order != 0)
            {
                return order;
            }
        }
    }

    /// <summary>A comparer that orders strings by code point.</summary>
    public static readonly IComparer<string> CodePointOrder = Comparer<string>.Create(Compare);
}
