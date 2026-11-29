using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SmartCut.Core.Editing;

/// <summary>
/// edit_plan.py: one immutable, content-addressed JSON artifact per planning stage. Volatile
/// fields (task id, creation time) stay out of the hash, so the same inputs and settings give the
/// same task seed and plan SHA-256 on a later run, in Python and in C# alike.
/// </summary>
public static class EditPlan
{
    public const string Schema = "smartcut.edit-plan";
    public const int SchemaVersion = 1;
    public const string HashAlgorithm = "sha256";

    /// <summary>The fields extend_plan may change; everything else carries over from the previous plan.</summary>
    public static readonly IReadOnlyList<string> ExtendableFields =
        ["semantic_spans", "refined_spans", "director_modifications", "final_render_spans", "evidence", "versions"];

    /// <summary>
    /// _normalise: dictionaries with their keys sorted (as str), sequences as lists, floats rounded
    /// to nine decimals, null, strings, integers and booleans as they are, anything else as text.
    /// </summary>
    public static object? Normalise(object? value)
    {
        switch (value)
        {
            case null:
            case string:
            case bool:
                return value;
            case double d:
                return Py.Round(d, 9);
            case float f:
                return Py.Round(f, 9);
            case int or long or short or byte or sbyte or uint or ushort:
                return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
            case Interval span:
                return new List<object?> { Py.Round(span.Start, 9), Py.Round(span.End, 9) };
            case IDictionary<string, object?> map:
            {
                var sorted = new Dictionary<string, object?>();
                foreach (string key in map.Keys.OrderBy(k => k, PyText.CodePointOrder))
                {
                    sorted[key] = Normalise(map[key]);
                }
                return sorted;
            }
            case IDictionary map:
            {
                var sorted = new Dictionary<string, object?>();
                foreach (var key in map.Keys.Cast<object>().Select(k => Convert.ToString(k, System.Globalization.CultureInfo.InvariantCulture) ?? "")
                             .OrderBy(k => k, PyText.CodePointOrder))
                {
                    sorted[key] = Normalise(map[key]);
                }
                return sorted;
            }
            case IEnumerable items:
                return items.Cast<object?>().Select(Normalise).ToList();
            default:
                return value.ToString();
        }
    }

    /// <summary>canonical_bytes: json.dumps(normalised, ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False) as UTF-8.</summary>
    public static byte[] CanonicalBytes(object? value) => Encoding.UTF8.GetBytes(CanonicalText(value));

    public static string CanonicalText(object? value)
    {
        object? normalised = Normalise(value);
        RejectNonFinite(normalised);
        return PyJson.DumpsCanonical(normalised);
    }

    /// <summary>sha256_value: the lowercase hex SHA-256 of the canonical bytes.</summary>
    public static string Sha256Value(object? value) => Convert.ToHexStringLower(SHA256.HashData(CanonicalBytes(value)));

    /// <summary>config_fingerprint: the hash of the settings (an empty dictionary when there are none).</summary>
    public static string ConfigFingerprint(object? config) => Sha256Value(PyObj.Truthy(config) ? config : new Dictionary<string, object?>());

    /// <summary>_span_rows: [start, end] rounded to nine decimals; rows with fewer than two values are skipped.</summary>
    public static List<object?> SpanRows(object? rows)
    {
        var result = new List<object?>();
        switch (rows)
        {
            case null:
                return result;
            case IEnumerable<Interval> spans:
                foreach (Interval span in spans)
                {
                    result.Add(new List<object?> { Py.Round(span.Start, 9), Py.Round(span.End, 9) });
                }
                return result;
            case IEnumerable items:
                foreach (object? row in items)
                {
                    if (row is Interval span)
                    {
                        result.Add(new List<object?> { Py.Round(span.Start, 9), Py.Round(span.End, 9) });
                        continue;
                    }
                    var values = (row as IEnumerable)?.Cast<object?>().ToList();
                    if (values is null || row is string || values.Count < 2)
                    {
                        continue;
                    }
                    result.Add(new List<object?> { Py.Round(Number(values[0]), 9), Py.Round(Number(values[1]), 9) });
                }
                return result;
            default:
                return result;
        }
    }

    /// <summary>build_plan: the deterministic core, its task seed (the hash of the core) and the plan SHA-256.</summary>
    public static Dictionary<string, object?> Build(
        IDictionary<string, object?> source,
        string mode,
        string level,
        object? config = null,
        object? semanticSpans = null,
        object? refinedSpans = null,
        object? directorModifications = null,
        object? finalRenderSpans = null,
        object? evidence = null,
        object? versions = null)
    {
        var core = new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["schema_version"] = (long)SchemaVersion,
            ["source"] = Normalise(source),
            ["mode"] = mode,
            ["level"] = level,
            ["config_fingerprint"] = ConfigFingerprint(config),
            ["versions"] = Normalise(versions ?? new Dictionary<string, object?>()),
            ["semantic_spans"] = SpanRows(semanticSpans),
            ["refined_spans"] = SpanRows(refinedSpans),
            ["director_modifications"] = Normalise(directorModifications ?? new List<object?>()),
            ["final_render_spans"] = SpanRows(finalRenderSpans),
            ["evidence"] = Normalise(evidence ?? new Dictionary<string, object?>()),
        };
        return Seal(core);
    }

    /// <summary>
    /// extend_plan: the next immutable version of a plan. Only <see cref="ExtendableFields"/> may
    /// change; the source, mode, level and config fingerprint carry over as they were.
    /// </summary>
    public static Dictionary<string, object?> Extend(IDictionary<string, object?> plan, IDictionary<string, object?> changes)
    {
        var unknown = changes.Keys.Where(k => !ExtendableFields.Contains(k)).OrderBy(k => k, PyText.CodePointOrder).ToList();
        if (unknown.Count > 0)
        {
            throw new ArgumentException("unsupported plan fields: " + string.Join(", ", unknown));
        }
        var values = ExtendableFields.ToDictionary(k => k, k => plan.TryGetValue(k, out object? v) ? v : null);
        foreach (var (key, value) in changes)
        {
            values[key] = value;
        }
        var core = new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["schema_version"] = (long)SchemaVersion,
            ["source"] = Normalise(OrEmptyMap(Get(plan, "source"))),
            ["mode"] = OrEmptyText(Get(plan, "mode")),
            ["level"] = OrEmptyText(Get(plan, "level")),
            ["config_fingerprint"] = OrEmptyText(Get(plan, "config_fingerprint")),
            ["versions"] = Normalise(OrEmptyMap(values["versions"])),
            ["semantic_spans"] = SpanRows(values["semantic_spans"]),
            ["refined_spans"] = SpanRows(values["refined_spans"]),
            ["director_modifications"] = Normalise(PyObj.Truthy(values["director_modifications"]) ? values["director_modifications"] : new List<object?>()),
            ["final_render_spans"] = SpanRows(values["final_render_spans"]),
            ["evidence"] = Normalise(OrEmptyMap(values["evidence"])),
        };
        return Seal(core);
    }

    /// <summary>artifact_path: index_dir\plans\&lt;stage&gt;-&lt;first 16 hex of plan_sha256&gt;.json, the stage made file-name safe.</summary>
    public static string ArtifactPath(string indexDir, string stage, IDictionary<string, object?> plan)
    {
        string digest = PyObj.Str(Get(plan, "plan_sha256") ?? "");
        if (PyText.Length(digest) != 64)
        {
            throw new ArgumentException("plan_sha256 is missing or invalid");
        }
        var safe = new StringBuilder();
        foreach (Rune rune in (string.IsNullOrEmpty(stage) ? "plan" : stage).EnumerateRunes())
        {
            safe.Append(PyText.IsAlnum(rune.Value) || rune.Value is '-' or '_' ? rune.ToString() : "_");
        }
        return Path.Combine(NtPath.AbsPath(indexDir), "plans", $"{safe}-{digest[..16]}.json");
    }

    /// <summary>The artifact document write_artifact stores: when and by which task/stage, then the normalised plan.</summary>
    public static Dictionary<string, object?> ArtifactDocument(string stage, IDictionary<string, object?> plan, string? taskId, double createdAtUnix) => new()
    {
        ["artifact"] = new Dictionary<string, object?>
        {
            ["created_at_unix"] = Py.Round(createdAtUnix, 6),
            ["stage"] = stage,
            ["task_id"] = taskId ?? "",
        },
        ["plan"] = Normalise(plan),
    };

    /// <summary>
    /// write_artifact: the plan at its content address. An existing file must hold the same plan
    /// (otherwise it is a hash collision and an error); it is never overwritten.
    /// </summary>
    public static string WriteArtifact(string indexDir, string stage, IDictionary<string, object?> plan, string? taskId = null, double? createdAtUnix = null)
    {
        string path = ArtifactPath(indexDir, stage, plan);
        Dictionary<string, object?> document = ArtifactDocument(
            stage, plan, taskId, createdAtUnix ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        if (File.Exists(path))
        {
            using JsonDocument existing = JsonDocument.Parse(File.ReadAllBytes(path));
            object? saved = existing.RootElement.TryGetProperty("plan", out JsonElement p) ? PyObj.FromJson(p) : null;
            if (!PyEquals(PyObj.Truthy(saved) ? saved : new Dictionary<string, object?>(), document["plan"]))
            {
                throw new InvalidOperationException("content-addressed plan collision: " + path);
            }
            return path;
        }
        WriteJson(path, document, replace: false);
        return path;
    }

    /// <summary>
    /// source_fingerprint: path, size, nanosecond mtime and the full-file SHA-256 of the source,
    /// reusing plans\source.sha256.json when size and mtime still match.
    /// </summary>
    public static Dictionary<string, object?> SourceFingerprint(string path, string? cacheDir = null)
    {
        string full = NtPath.AbsPath(path);
        var info = new FileInfo(full);
        if (!info.Exists)
        {
            throw new FileNotFoundException("素材不存在", full);
        }
        var marker = new Dictionary<string, object?>
        {
            ["path"] = full,
            ["size"] = info.Length,
            ["mtime_ns"] = (info.LastWriteTimeUtc.ToFileTimeUtc() - 116444736000000000L) * 100,
        };
        string? cachePath = null;
        if (!string.IsNullOrEmpty(cacheDir))
        {
            Directory.CreateDirectory(cacheDir);
            cachePath = Path.Combine(cacheDir, "source.sha256.json");
            try
            {
                using JsonDocument cached = JsonDocument.Parse(File.ReadAllBytes(cachePath));
                if (PyObj.FromJson(cached.RootElement) is Dictionary<string, object?> row
                    && marker.All(m => row.TryGetValue(m.Key, out object? v) && PyEquals(v, m.Value))
                    && PyObj.Str(row.GetValueOrDefault("sha256") ?? "") is { Length: 64 } digest)
                {
                    return WithHash(marker, digest);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }
        string sha;
        using (FileStream stream = new(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4 * 1024 * 1024))
        {
            sha = Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        Dictionary<string, object?> result = WithHash(marker, sha);
        if (cachePath is not null)
        {
            WriteJson(cachePath, result, replace: true);
        }
        return result;
    }

    /// <summary>Python's == on decoded JSON values: numbers compare by value (1 == 1.0), dictionaries ignore key order.</summary>
    public static bool PyEquals(object? a, object? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }
        if ((IsNumber(a) || a is bool) && (IsNumber(b) || b is bool))
        {
            return Number(a) == Number(b);
        }
        if (a is string s)
        {
            return b is string t && s == t;
        }
        if (a is IDictionary<string, object?> map)
        {
            return b is IDictionary<string, object?> other && map.Count == other.Count
                && map.All(kv => other.TryGetValue(kv.Key, out object? v) && PyEquals(kv.Value, v));
        }
        if (a is IEnumerable items && b is IEnumerable others && b is not string && b is not IDictionary<string, object?>)
        {
            var left = items.Cast<object?>().ToList();
            var right = others.Cast<object?>().ToList();
            return left.Count == right.Count && left.Zip(right).All(pair => PyEquals(pair.First, pair.Second));
        }
        return Equals(a, b);
    }

    private static Dictionary<string, object?> Seal(Dictionary<string, object?> core)
    {
        string taskSeed = Sha256Value(core);
        var hashed = new Dictionary<string, object?>(core) { ["task_seed"] = taskSeed };
        string planSha = Sha256Value(hashed);
        return new Dictionary<string, object?>(hashed) { ["plan_sha256"] = planSha };
    }

    private static Dictionary<string, object?> WithHash(Dictionary<string, object?> marker, string digest) =>
        new(marker) { ["sha256"] = digest, ["algorithm"] = HashAlgorithm };

    /// <summary>_atomic_json: json.dump(sort_keys=True, indent=2, ensure_ascii=False) plus a newline, via a temporary file.</summary>
    private static void WriteJson(string path, object? value, bool replace)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder);
        object? sorted = SortKeys(value);
        RejectNonFinite(sorted);
        byte[] bytes = Encoding.UTF8.GetBytes(PyJson.DumpsIndented(sorted, 2) + "\n");
        string tmp = Path.Combine(folder, $".plan-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (replace)
            {
                File.Move(tmp, path, overwrite: true);
            }
            else
            {
                try
                {
                    File.Move(tmp, path, overwrite: false);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // Content-addressed paths are never silently overwritten.
                }
            }
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    private static object? SortKeys(object? value) => value switch
    {
        IDictionary<string, object?> map => map.Keys.OrderBy(k => k, PyText.CodePointOrder)
            .ToDictionary(k => k, k => SortKeys(map[k])),
        string => value,
        IEnumerable items when value is not IDictionary => items.Cast<object?>().Select(SortKeys).ToList(),
        _ => value,
    };

    private static void RejectNonFinite(object? value)
    {
        switch (value)
        {
            case double d when !double.IsFinite(d):
                throw new ArgumentException("Out of range float values are not JSON compliant");
            case IDictionary<string, object?> map:
                foreach (object? item in map.Values)
                {
                    RejectNonFinite(item);
                }
                break;
            case List<object?> items:
                foreach (object? item in items)
                {
                    RejectNonFinite(item);
                }
                break;
        }
    }

    private static object? Get(IDictionary<string, object?> map, string key) => map.TryGetValue(key, out object? v) ? v : null;

    private static object OrEmptyMap(object? value) => PyObj.Truthy(value) ? value! : new Dictionary<string, object?>();

    private static string OrEmptyText(object? value) => PyObj.Truthy(value) ? PyObj.Str(value) : "";

    private static bool IsNumber(object? value) => value is double or float or long or int or short or byte or uint or ushort or sbyte;

    private static double Number(object? value) => value switch
    {
        double d => d,
        float f => f,
        bool b => b ? 1.0 : 0.0,
        IConvertible c => c.ToDouble(System.Globalization.CultureInfo.InvariantCulture),
        _ => throw new ArgumentException("not a number"),
    };
}
