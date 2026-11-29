using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace SmartCut.Core;

/// <summary>
/// Python's json module and its loose readings of decoded values, where the original
/// code hashes JSON text or reads settings written by hand.
/// </summary>
public static class PyJson
{
    /// <summary>
    /// <c>json.dumps(value, ensure_ascii=True, sort_keys=True, separators=(",", ":"))</c> for
    /// null, bool, numbers, strings, string-keyed dictionaries and sequences.
    /// </summary>
    public static string Dumps(object? value)
    {
        var sb = new StringBuilder();
        Write(sb, value);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case string s:
                WriteString(sb, s);
                break;
            case double d:
                sb.Append(Float(d));
                break;
            case float f:
                sb.Append(Float(f));
                break;
            case int or long or short or sbyte or byte or uint or ulong or ushort or BigInteger:
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
            case IDictionary<string, object?> map:
                sb.Append('{');
                bool firstKey = true;
                foreach (string key in map.Keys.OrderBy(k => k, CodePointComparer.Instance))
                {
                    if (!firstKey)
                    {
                        sb.Append(',');
                    }
                    firstKey = false;
                    WriteString(sb, key);
                    sb.Append(':');
                    Write(sb, map[key]);
                }
                sb.Append('}');
                break;
            case IEnumerable items:
                sb.Append('[');
                bool firstItem = true;
                foreach (object? item in items)
                {
                    if (!firstItem)
                    {
                        sb.Append(',');
                    }
                    firstItem = false;
                    Write(sb, item);
                }
                sb.Append(']');
                break;
            default:
                throw new ArgumentException($"json.dumps 不支持的类型：{value.GetType()}", nameof(value));
        }
    }

    /// <summary>A float as json.dumps writes it: Python's repr, NaN and Infinity spelled the JSON way.</summary>
    public static string Float(double d)
    {
        if (double.IsNaN(d))
        {
            return "NaN";
        }
        if (double.IsInfinity(d))
        {
            return d > 0 ? "Infinity" : "-Infinity";
        }
        return Py.FormatFinite(d);
    }

    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                default:
                    if (c >= ' ' && c <= '~')
                    {
                        sb.Append(c);
                    }
                    else
                    {
                        // ensure_ascii: everything else as \uXXXX, astral characters as their surrogate pair.
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>Python <c>float(v)</c> of a JSON-decoded value; null where float() would raise.</summary>
    public static double? ToFloat(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => double.Parse(value.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture),
        JsonValueKind.String => Py.TryParseFloat(value.GetString()!, out double parsed) ? parsed : (double?)null,
        JsonValueKind.True => 1.0,
        JsonValueKind.False => 0.0,
        _ => null,
    };

    /// <summary>Python truthiness of a JSON-decoded value: null, false, 0, "", [] and {} are false.</summary>
    public static bool Truthy(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => false,
        JsonValueKind.True => true,
        JsonValueKind.Number => double.Parse(value.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture) != 0,
        JsonValueKind.String => value.GetString()!.Length > 0,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => value.EnumerateObject().Any(),
        _ => false,
    };

    /// <summary>
    /// Python <c>str(v)</c> of a JSON-decoded scalar: the string itself, True/False/None,
    /// an int's digits or a float's repr. Arrays and objects come back as their JSON text.
    /// </summary>
    public static string ToStr(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString()!;
            case JsonValueKind.True:
                return "True";
            case JsonValueKind.False:
                return "False";
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return "None";
            case JsonValueKind.Number:
                string raw = value.GetRawText();
                if (raw.IndexOfAny(['.', 'e', 'E']) >= 0)
                {
                    return Py.Repr(double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture));
                }
                return BigInteger.Parse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
                    .ToString(CultureInfo.InvariantCulture);
            default:
                return value.GetRawText();
        }
    }

    /// <summary>Orders strings by Unicode code point, as Python sorts str.</summary>
    private sealed class CodePointComparer : IComparer<string>
    {
        public static readonly CodePointComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }
            if (x is null)
            {
                return -1;
            }
            if (y is null)
            {
                return 1;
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
    }
}
