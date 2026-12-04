using System.Text;
using System.Text.Json;

namespace SmartCut.Core.Settings;

/// <summary>
/// memory_config: conf/director_memory.json, the director's and the task memory's settings,
/// merged over the defaults and clamped as Python does. Unknown keys are kept when saving.
/// </summary>
public static class DirectorMemoryConfig
{
    public static Dictionary<string, object?> Defaults() => new()
    {
        ["enabled"] = true,
        ["root"] = "",
        ["session_retention_days"] = 30L,
        ["completed_task_limit"] = 10L,
        ["cross_mode_sharing"] = "facts_only",
        ["auto_learn"] = true,
        ["candidate_promotion"] = "validated_only",
        ["checkpoint_seconds"] = 120L,
        ["journal_flush_ms"] = 1000L,
        ["audio_review_enabled"] = true,
        ["director_max_review_windows"] = 28L,
        ["director_text_rework_rounds"] = 10L,
        ["director_audio_rework_rounds"] = 12L,
        ["visual_review_enabled"] = true,
        ["visual_max_nodes"] = 18L,
        ["visual_use_vlm"] = false,
        ["visual_vlm_limit"] = 2L,
        ["visual_vlm_tier"] = "fast",
        ["rendered_review_enabled"] = true,
        ["rendered_review_max_nodes"] = 12L,
        ["schema_version"] = 2L,
    };

    private static readonly HashSet<string> Sharing = ["none", "facts_only", "validated", "all"];
    private static readonly HashSet<string> Promotion = ["manual", "validated_only", "automatic"];

    public static string PathFor(string home) => System.IO.Path.Combine(home, "conf", "director_memory.json");

    /// <summary>Python's int(): whole numbers, truncated floats, numeric strings; otherwise the default.</summary>
    private static long Int(object? value, long fallback)
    {
        switch (value)
        {
            case long l:
                return l;
            case bool b:
                return b ? 1 : 0;
            case double d when double.IsFinite(d):
                return (long)Math.Truncate(d);
            case string s when long.TryParse(s.Trim(), out long parsed):
                return parsed;
            default:
                return fallback;
        }
    }

    private static Dictionary<string, object?> Coerce(Dictionary<string, object?>? raw)
    {
        Dictionary<string, object?> cfg = Defaults();
        if (raw is not null)
        {
            foreach (var (key, value) in raw)
            {
                cfg[key] = value;
            }
            long oldSchema = Int(raw.GetValueOrDefault("schema_version", 1L), 1);
            long oldRounds = Int(raw.GetValueOrDefault("director_audio_rework_rounds", 12L), 12);
            if (oldSchema < 2 && oldRounds == 8)
            {
                cfg["director_audio_rework_rounds"] = 12L;
            }
        }
        foreach (string key in new[] { "enabled", "auto_learn", "audio_review_enabled", "visual_review_enabled", "rendered_review_enabled" })
        {
            cfg[key] = cfg.TryGetValue(key, out object? v) ? PyObj.Truthy(v) : true;
        }
        cfg["visual_use_vlm"] = PyObj.Truthy(cfg.GetValueOrDefault("visual_use_vlm"));
        object? root = cfg.GetValueOrDefault("root");
        cfg["root"] = PyObj.Truthy(root) ? PyObj.Str(root).Trim() : "";
        long Clamp(string key, long fallback, long low, long high) => Math.Max(low, Math.Min(high, Int(cfg.GetValueOrDefault(key, fallback), fallback)));
        cfg["session_retention_days"] = Clamp("session_retention_days", 30, 1, long.MaxValue);
        cfg["completed_task_limit"] = Clamp("completed_task_limit", 10, 1, long.MaxValue);
        cfg["checkpoint_seconds"] = Clamp("checkpoint_seconds", 120, 15, long.MaxValue);
        cfg["journal_flush_ms"] = Clamp("journal_flush_ms", 1000, 100, long.MaxValue);
        cfg["director_max_review_windows"] = Clamp("director_max_review_windows", 28, 4, 120);
        cfg["director_audio_rework_rounds"] = Clamp("director_audio_rework_rounds", 12, 1, 12);
        cfg["director_text_rework_rounds"] = Clamp("director_text_rework_rounds", 10, 1, 12);
        cfg["visual_max_nodes"] = Clamp("visual_max_nodes", 18, 3, 60);
        cfg["rendered_review_max_nodes"] = Clamp("rendered_review_max_nodes", 12, 4, 40);
        cfg["visual_vlm_limit"] = Clamp("visual_vlm_limit", 2, 0, 12);
        object? tierValue = cfg.GetValueOrDefault("visual_vlm_tier");
        string tier = (PyObj.Truthy(tierValue) ? PyObj.Str(tierValue) : "fast").Trim().ToLowerInvariant();
        cfg["visual_vlm_tier"] = tier is "fast" or "accurate" ? tier : "fast";
        object? sharingValue = cfg.GetValueOrDefault("cross_mode_sharing");
        string sharing = PyObj.Truthy(sharingValue) ? PyObj.Str(sharingValue) : "facts_only";
        cfg["cross_mode_sharing"] = Sharing.Contains(sharing) ? sharing : "facts_only";
        object? promotionValue = cfg.GetValueOrDefault("candidate_promotion");
        string promotion = PyObj.Truthy(promotionValue) ? PyObj.Str(promotionValue) : "validated_only";
        cfg["candidate_promotion"] = Promotion.Contains(promotion) ? promotion : "validated_only";
        cfg["schema_version"] = Clamp("schema_version", 2, 2, long.MaxValue);
        return cfg;
    }

    private static Dictionary<string, object?>? Read(string path)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
            return PyObj.FromJson(doc.RootElement) as Dictionary<string, object?>;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>load_config: the saved settings over the defaults; a missing or broken file gives the defaults.</summary>
    public static Dictionary<string, object?> Load(string home) => Coerce(Read(PathFor(home)));

    /// <summary>save_config: merge the updates into the saved file (unknown keys kept), clamp, write atomically.</summary>
    public static Dictionary<string, object?> Save(string home, IReadOnlyDictionary<string, object?> updates)
    {
        string path = PathFor(home);
        Dictionary<string, object?> existing = Read(path) ?? [];
        foreach (var (key, value) in updates)
        {
            existing[key] = value;
        }
        Dictionary<string, object?> payload = Coerce(existing);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, PyJson.DumpsIndented(new SortedDictionary<string, object?>(payload, StringComparer.Ordinal)
            .ToDictionary(p => p.Key, p => p.Value), 2) + "\n", new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
        return payload;
    }

    /// <summary>resolve_root: the configured memory folder, or 导演记忆 under the work folder.</summary>
    public static string ResolveRoot(Dictionary<string, object?> config, string home)
    {
        string value = PyObj.Str(config.GetValueOrDefault("root") ?? "").Trim();
        string root;
        if (value.Length > 0)
        {
            value = Environment.ExpandEnvironmentVariables(value);
            root = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(value) ? value : System.IO.Path.Combine(home, value));
        }
        else
        {
            string work = (Environment.GetEnvironmentVariable("SC_WORK") ?? "").Trim();
            work = work.Length > 0 ? System.IO.Path.GetFullPath(Environment.ExpandEnvironmentVariables(work)) : System.IO.Path.Combine(home, "工作目录");
            root = System.IO.Path.Combine(work, "导演记忆");
        }
        var parts = root.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Select(p => p.ToLowerInvariant()).ToHashSet();
        if (parts.Contains("_internal") || parts.Contains("build") || parts.Contains("dist"))
        {
            throw new ArgumentException("导演记忆目录不能放在 _internal、build 或 dist 中");
        }
        return root;
    }
}
