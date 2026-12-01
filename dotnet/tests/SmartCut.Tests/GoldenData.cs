using System.Globalization;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Premiere;

namespace SmartCut.Tests;

/// <summary>
/// The reference outputs tools/golden/run_all.py took from the Python code, kept in the
/// repository (tests\SmartCut.Tests\Golden) and copied next to the test assembly.
/// </summary>
internal static class GoldenData
{
    /// <summary>
    /// The folder with the reference outputs (the media files run_all.py made sit in its media
    /// subfolder). SMARTCUT_GOLDEN_DIR names another one: ci.yml compares C# with a fresh run of
    /// the Python code that way.
    /// </summary>
    public static string Dir => Environment.GetEnvironmentVariable("SMARTCUT_GOLDEN_DIR") is { Length: > 0 } dir && !string.IsNullOrWhiteSpace(dir)
        ? dir
        : Path.Combine(AppContext.BaseDirectory, "Golden");

    /// <summary>
    /// Reference outputs frozen into the repository (tests\SmartCut.Tests\Fixed) for Python modules
    /// that were deleted once C# took them over: the last output the Python code gave.
    /// </summary>
    public static IReadOnlyList<JsonElement> FixedCases(string module)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixed", module + ".json")));
        return doc.RootElement.GetProperty("cases").EnumerateArray().Select(c => c.Clone()).ToList();
    }

    public static IReadOnlyList<JsonElement> Cases(string module)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Dir, module + ".json")));
        return doc.RootElement.GetProperty("cases").EnumerateArray().Select(c => c.Clone()).ToList();
    }

    /// <summary>A JSON number exactly as Python wrote it (Python writes the shortest repr, which reads back exactly).</summary>
    public static double Number(JsonElement e) =>
        double.Parse(e.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>Bit-for-bit the same double, so 0.0 and -0.0 count as different.</summary>
    public static bool Same(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

    public static bool Same(double? a, double? b) => a is null ? b is null : b is not null && Same(a.Value, b.Value);

    /// <summary>Runs a conversion, turning an exception into text that shows up in the mismatch.</summary>
    public static string Try(Func<string> run)
    {
        try
        {
            return run();
        }
        catch (Exception ex)
        {
            return $"<{ex.GetType().Name}: {ex.Message}>";
        }
    }

    public static string Str(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    /// <summary>Python's _number(row.get(key)): float() of the value, 0.0 where that fails.</summary>
    public static double Num(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement v) ? PyJson.ToFloat(v) ?? 0.0 : 0.0;

    /// <summary>Python's int(row.get(key) or 0) for the integer values the golden data uses.</summary>
    public static long Int(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.Number
            ? (long)Math.Truncate(Number(v))
            : 0;

    public static bool? Bool(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : (bool?)null;

    public static PrClip Clip(JsonElement c) => new(
        Str(c, "kind"), Int(c, "track"), Num(c, "start"), Num(c, "end"), Num(c, "in"), Num(c, "out"),
        Str(c, "name"), Str(c, "path"));

    public static List<PrClip> Clips(JsonElement array) => array.EnumerateArray().Select(Clip).ToList();

    /// <summary>Spans from [[a, b], ...] rows; rows with fewer than two numbers are skipped, as Python's IndexError does.</summary>
    public static List<Interval> Spans(JsonElement rows) => rows.EnumerateArray()
        .Select(row => row.EnumerateArray().Select(Number).ToArray())
        .Where(row => row.Length >= 2)
        .Select(row => new Interval(row[0], row[1]))
        .ToList();

    /// <summary>A sequence dict as sequence_fingerprint reads it: None and {} both mean nothing.</summary>
    public static PrSequence? Sequence(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var tracks = e.TryGetProperty("tracks", out JsonElement t) && t.ValueKind == JsonValueKind.Array
            ? t.EnumerateArray().Select(x => new PrTrack(Str(x, "kind"), Int(x, "track"), Bool(x, "muted"))).ToList()
            : new List<PrTrack>();
        var clips = e.TryGetProperty("clips", out JsonElement c) && c.ValueKind == JsonValueKind.Array
            ? Clips(c)
            : new List<PrClip>();
        return new PrSequence(Array.Empty<string>(), Str(e, "name"), Str(e, "project_path"), clips, tracks);
    }

    public static string Show(IEnumerable<Interval> spans) =>
        "[" + string.Join(", ", spans.Select(s => $"[{Py.Repr(s.Start)}, {Py.Repr(s.End)}]")) + "]";

    public static bool SameSpans(IReadOnlyList<Interval> a, IReadOnlyList<Interval> b) =>
        a.Count == b.Count && a.Zip(b).All(p => Same(p.First.Start, p.Second.Start) && Same(p.First.End, p.Second.End));

    public static List<double> Numbers(JsonElement array) => array.EnumerateArray().Select(Number).ToList();

    /// <summary>[{"start": s, "end": e}, ...] word dicts as spans; a missing key is 0.0, as word.get("start", 0.0).</summary>
    public static List<Interval> Words(JsonElement array) => array.EnumerateArray()
        .Select(w => new Interval(Num(w, "start"), Num(w, "end")))
        .ToList();

    /// <summary>
    /// A JSON value as the objects Python's json module decodes it into (dict, list, str,
    /// int, float, bool, None), so PyJson.Dumps can write Python's canonical text for it.
    /// </summary>
    public static object? ToObject(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => ToObject(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().Select(ToObject).ToList(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetRawText().IndexOfAny(['.', 'e', 'E']) >= 0
            ? (object)Number(e)
            : (object)long.Parse(e.GetRawText(), CultureInfo.InvariantCulture),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    /// <summary>Where two texts first differ, with some context, for mismatch messages.</summary>
    public static string FirstDifference(string want, string got)
    {
        int i = 0;
        while (i < want.Length && i < got.Length && want[i] == got[i])
        {
            i++;
        }
        int from = Math.Max(0, i - 60);
        string Cut(string s) => s.Substring(from, Math.Min(s.Length - from, 160));
        return $"第 {i} 个字符起不同：\n  Python：{Cut(want)}\n  C#    ：{Cut(got)}";
    }
}

/// <summary>
/// The Python edition as a second opinion: some tests hand what C# wrote to the real Python code.
/// They do so only where SMARTCUT_PYTHON names an interpreter that has the Python requirements
/// (the reference job in ci.yml); the dotnet workflow runs without Python.
/// </summary>
internal static class PythonEdition
{
    public static bool TryGet(out string python)
    {
        python = Environment.GetEnvironmentVariable("SMARTCUT_PYTHON") ?? "";
        return python.Length > 0;
    }
}

/// <summary>Collects every difference from Python so one run shows them all.</summary>
internal sealed class Mismatches(string module)
{
    private readonly List<string> _failures = [];
    private int _checked;

    public void Check(bool ok, Func<string> describe)
    {
        _checked++;
        if (!ok)
        {
            _failures.Add(describe());
        }
    }

    public void AssertNone()
    {
        Assert.True(_checked > 0, $"{module}：没有读到任何用例");
        Assert.True(
            _failures.Count == 0,
            $"{module}：{_failures.Count}/{_checked} 项和 Python 不一致：\n" + string.Join("\n", _failures.Take(30)));
    }
}
