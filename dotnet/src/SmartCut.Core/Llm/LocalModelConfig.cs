using System.Text;
using System.Text.Json;

namespace SmartCut.Core.Llm;

/// <summary>
/// llm_config's conf\llm.json: one active tier that every local AI task follows. Loading,
/// normalising and select_model write the same file as Python (json.dump indent=1).
/// </summary>
public static class LocalModelConfig
{
    public static readonly string[] ModelTiers = ["fast", "smart", "large"];

    public static readonly string[] LocalTasks = ["proofread", "subtitle", "segment", "paragraph", "complete", "analyst", "writer", "editor", "director"];

    public static string PathFor(string home) => Path.Combine(home, "conf", "llm.json");

    /// <summary>llm_config.DEFAULTS.</summary>
    public static Dictionary<string, object?> Defaults() => new()
    {
        ["api"] = new Dictionary<string, object?> { ["headers"] = new Dictionary<string, object?>() },
        ["models"] = new Dictionary<string, object?>
        {
            ["fast"] = "Qwen3-4B-Instruct-2507-Q4_K_M.gguf",
            ["smart"] = "Qwen3-8B-Q4_K_M.gguf",
            ["large"] = "Qwen3-14B-Q4_K_M.gguf",
        },
        ["active_tier"] = "smart",
        ["tasks"] = LocalTasks.ToDictionary(t => t, _ => (object?)"smart"),
        ["escalate"] = false,
        ["disable_thinking"] = true,
    };

    /// <summary>_valid_tier: a known tier (trimmed, lower-cased), else the fallback.</summary>
    public static string ValidTier(object? value, string fallback = "fast")
    {
        string tier = PyObj.Truthy(value) ? PyObj.Str(value).Trim().ToLowerInvariant() : "";
        return ModelTiers.Contains(tier) ? tier : fallback;
    }

    /// <summary>load: the defaults with the file merged in (dictionaries key by key), then normalised.</summary>
    public static Dictionary<string, object?> Load(string home)
    {
        Dictionary<string, object?> cfg = Defaults();
        object? explicitActive = null;
        bool hasExplicit = false;
        string path = PathFor(home);
        try
        {
            if (File.Exists(path))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
                if (PyObj.FromJson(doc.RootElement) is Dictionary<string, object?> user)
                {
                    if (user.TryGetValue("active_tier", out object? active) && active is not null)
                    {
                        explicitActive = active;
                        hasExplicit = true;
                    }
                    else
                    {
                        var oldTasks = user.GetValueOrDefault("tasks") as Dictionary<string, object?>;
                        object? paragraph = oldTasks?.GetValueOrDefault("paragraph");
                        explicitActive = PyObj.Truthy(paragraph) ? paragraph : oldTasks?.GetValueOrDefault("complete");
                        hasExplicit = explicitActive is not null;
                    }
                    foreach (var (key, value) in user)
                    {
                        if (value is Dictionary<string, object?> map)
                        {
                            if (cfg.GetValueOrDefault(key) is not Dictionary<string, object?> current)
                            {
                                current = new Dictionary<string, object?>();
                                cfg[key] = current;
                            }
                            foreach (var (k, v) in map)
                            {
                                current[k] = v;
                            }
                        }
                        else
                        {
                            cfg[key] = value;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return Normalize(cfg, hasExplicit ? explicitActive : null, hasExplicit);
    }

    /// <summary>_normalize: active_tier from the explicit choice, else the file's, else the old paragraph task; every task follows it.</summary>
    public static Dictionary<string, object?> Normalize(Dictionary<string, object?> cfg, object? explicitActive = null, bool hasExplicit = false)
    {
        var copy = (Dictionary<string, object?>)DeepCopy(cfg)!;
        if (copy.GetValueOrDefault("tasks") is not Dictionary<string, object?> tasks)
        {
            tasks = new Dictionary<string, object?>();
            copy["tasks"] = tasks;
        }
        object? active = hasExplicit ? explicitActive : null;
        if (active is null)
        {
            active = copy.GetValueOrDefault("active_tier");
        }
        if (active is null)
        {
            object? paragraph = tasks.GetValueOrDefault("paragraph");
            object? complete = tasks.GetValueOrDefault("complete");
            active = PyObj.Truthy(paragraph) ? paragraph : PyObj.Truthy(complete) ? complete : "fast";
        }
        string tier = ValidTier(active);
        copy["active_tier"] = tier;
        foreach (string task in LocalTasks)
        {
            tasks[task] = tier;
        }
        copy["escalate"] = false;
        return copy;
    }

    public static string ActiveTier(string home) => ValidTier(Load(home).GetValueOrDefault("active_tier"));

    /// <summary>select_model: one tier (and its file name) for the whole local workflow, saved to conf\llm.json.</summary>
    public static Dictionary<string, object?> Select(string home, string tier, string? modelFile = null)
    {
        string valid = ValidTier(tier, "");
        if (valid.Length == 0)
        {
            throw new ArgumentException("未知本地模型档位", nameof(tier));
        }
        Dictionary<string, object?> cfg = Load(home);
        cfg["active_tier"] = valid;
        if (!string.IsNullOrEmpty(modelFile))
        {
            if (cfg.GetValueOrDefault("models") is not Dictionary<string, object?> models)
            {
                models = new Dictionary<string, object?>();
                cfg["models"] = models;
            }
            models[valid] = Path.GetFileName(modelFile);
        }
        Save(home, cfg);
        return Load(home);
    }

    /// <summary>json.loads(json.dumps(value)): a deep copy that keeps the key order.</summary>
    private static object? DeepCopy(object? value) => value switch
    {
        Dictionary<string, object?> map => map.ToDictionary(p => p.Key, p => DeepCopy(p.Value)),
        List<object?> list => list.Select(DeepCopy).ToList(),
        _ => value,
    };

    /// <summary>save: normalised, json.dump(..., ensure_ascii=False, indent=1) through a text-mode file (CRLF on Windows).</summary>
    public static void Save(string home, Dictionary<string, object?> cfg)
    {
        Dictionary<string, object?> normalized = Normalize(cfg, cfg.GetValueOrDefault("active_tier"), cfg.ContainsKey("active_tier"));
        string path = PathFor(home);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, TextFile.PythonNewlines(PyJson.DumpsIndented(normalized, 1)), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}
