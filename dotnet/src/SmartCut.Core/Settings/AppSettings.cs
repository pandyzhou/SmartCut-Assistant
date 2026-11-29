using System.Text;
using System.Text.Json;
using SmartCut.Core.Editing;

namespace SmartCut.Core.Settings;

/// <summary>
/// conf\settings.json, shared with the Python app (cards_ui.load_settings / save_settings):
/// the same keys, the same "0"/"1" strings, keep_ratio and llm_api_timeout as numbers.
/// Differences, on purpose: keys the C# app does not know are kept whatever their type (Python
/// keeps only strings), the file is replaced atomically, and the API key is stored encrypted
/// (<see cref="SecretProtector"/>) in llm_api_key_dpapi instead of plain llm_api_key.
/// </summary>
public sealed class AppSettings
{
    public const string ApiKeyField = "llm_api_key";
    public const string ProtectedApiKeyField = "llm_api_key_dpapi";

    /// <summary>cards_ui.DEFAULT_SETTINGS, in its order.</summary>
    public static IReadOnlyList<KeyValuePair<string, object?>> Defaults { get; } =
    [
        new("out_single", ""),
        new("out_merge", ""),
        new("out_autocut", ""),
        new("autocut_ratio", "0.30"),
        new("autocut_tracks", ""),
        new("train_dir", ""),
        new("card_max", "45"),
        new("card_tol", "6"),
        new("mix_mode", "mix"),
        new("thumbs", "0"),
        new("cut_level", "medium"),
        new("keep_ratio", 0.75),
        new("edit_mode", "gameplay"),
        new("skip_director", "0"),
        new("burn_subs", "0"),
        new("dedupe", "1"),
        new("bgm", "1"),
        new("llm_provider", "local"),
        new("llm_api_base_url", ""),
        new(ApiKeyField, ""),
        new("llm_api_model", ""),
        new("llm_api_timeout", 120L),
    ];

    private static readonly HashSet<string> NumberKeys = ["keep_ratio", "llm_api_timeout"];

    private readonly Dictionary<string, object?> _values;
    private readonly HashSet<string> _inFile;

    private AppSettings(string path, Dictionary<string, object?> values, HashSet<string> inFile)
    {
        FilePath = path;
        _values = values;
        _inFile = inFile;
    }

    public string FilePath { get; }

    public static string PathFor(string home) => Path.Combine(home, "conf", "settings.json");

    /// <summary>The defaults overlaid with the file; a missing or unreadable file gives the defaults.</summary>
    public static AppSettings Load(string home) => LoadFile(PathFor(home));

    public static AppSettings LoadFile(string path)
    {
        var values = Defaults.ToDictionary(p => p.Key, p => p.Value);
        var inFile = new HashSet<string>();
        try
        {
            if (File.Exists(path))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty property in doc.RootElement.EnumerateObject())
                    {
                        object? value = PyObj.FromJson(property.Value);
                        bool known = values.ContainsKey(property.Name);
                        bool accepted = value is string
                            || (NumberKeys.Contains(property.Name) && value is long or double)
                            || !known;
                        if (accepted)
                        {
                            values[property.Name] = value;
                            inFile.Add(property.Name);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new AppSettings(path, values, inFile);
    }

    /// <summary>Writes the file (json.dump(..., ensure_ascii=False, indent=2) into a text-mode file); false when it cannot be written.</summary>
    public bool Save() => TrySave(out _);

    public bool TrySave(out string? error)
    {
        string? folder = Path.GetDirectoryName(FilePath);
        string temp = FilePath + ".tmp";
        try
        {
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }
            File.WriteAllText(temp, TextFile.PythonNewlines(PyJson.DumpsIndented(_values, 2)), new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }
            error = ex.Message;
            return false;
        }
    }

    public object? this[string key]
    {
        get => _values.GetValueOrDefault(key);
        set => _values[key] = value;
    }

    public IReadOnlyDictionary<string, object?> Values => _values;

    /// <summary>A setting as text: "" when missing or null.</summary>
    public string Text(string key) => _values.GetValueOrDefault(key) is { } value ? PyObj.Str(value) : "";

    /// <summary>"1"/"true"/"True" as Python's switches compare them.</summary>
    public bool Flag(string key) => Text(key) is "1" or "true" or "True";

    public void SetFlag(string key, bool on) => _values[key] = on ? "1" : "0";

    /// <summary>The content kept: keep_ratio, else the legacy cut_level, else 75 %.</summary>
    public double KeepRatio
    {
        get
        {
            using JsonDocument doc = JsonDocument.Parse(PyJson.Dumps(_values));
            return CutStrength.RatioFromSettings(doc.RootElement);
        }
        set
        {
            double ratio = Py.Round(CutStrength.NormalizeRatio(value), 2);
            _values["keep_ratio"] = ratio;
            _values["cut_level"] = CutStrength.LevelForRatio(ratio);
        }
    }

    public string EditMode
    {
        get => EditConfig.NormalizeMode(PyObj.Truthy(_values.GetValueOrDefault("edit_mode")) ? Text("edit_mode") : null);
        set => _values["edit_mode"] = EditConfig.NormalizeMode(value);
    }

    /// <summary>
    /// The audio tracks to keep, numbered from 1 (autocut_tracks "1,3"); null means automatic
    /// (drop silent tracks). The one place the C# app stores a track choice.
    /// </summary>
    public IReadOnlyList<int>? Tracks
    {
        get => ParseTracks(Text("autocut_tracks"));
        set => _values["autocut_tracks"] = value is null ? "" : string.Join(",", value.Where(t => t >= 1).Distinct());
    }

    /// <summary>Track numbers from 1 out of "1, 3"; parts that are not whole numbers from 1 up are ignored.</summary>
    public static List<int>? ParseTracks(string text)
    {
        var tracks = new List<int>();
        foreach (string raw in text.Split(','))
        {
            string part = raw.Trim();
            if (part.Length == 0 || !part.All(char.IsDigit) || part.Length > 4)
            {
                continue;
            }
            int number = part.Aggregate(0, (n, c) => (n * 10) + (int)char.GetNumericValue(c));
            if (number >= 1 && !tracks.Contains(number))
            {
                tracks.Add(number);
            }
        }
        return tracks.Count > 0 ? tracks : null;
    }

    /// <summary>mix_mode: the chosen tracks mixed into one (mix, the default) or kept as separate tracks.</summary>
    public bool MixTracks
    {
        get => Text("mix_mode").Trim() != "tracks";
        set => _values["mix_mode"] = value ? "mix" : "tracks";
    }

    /// <summary>Whether the file itself sets <paramref name="key"/> (as opposed to the default).</summary>
    public bool InFile(string key) => _inFile.Contains(key);

    /// <summary>
    /// cards_ui.resolve_out_dir: the folder setting <paramref name="kind"/> (out_autocut …) with
    /// {素材名}/{name} and {源目录}/{src_dir} filled in and %VARS% expanded; empty means
    /// 工作目录\导出\&lt;stem&gt;.
    /// </summary>
    public string ResolveOutDir(string kind, string source, string workRoot)
    {
        string stem = Path.GetFileNameWithoutExtension(source);
        if (stem.Length == 0)
        {
            stem = "素材";
        }
        string sourceDir = source.Length > 0 ? Path.GetDirectoryName(Path.GetFullPath(source)) ?? "" : "";
        string raw = Text(kind).Trim();
        if (raw.Length == 0)
        {
            return Path.Combine(workRoot, "导出", stem);
        }
        foreach (var (placeholder, value) in new[] { ("{素材名}", stem), ("{name}", stem), ("{源目录}", sourceDir), ("{src_dir}", sourceDir) })
        {
            raw = raw.Replace(placeholder, value, StringComparison.Ordinal);
        }
        return Environment.ExpandEnvironmentVariables(raw);
    }

    public string LlmProvider
    {
        get => AiProviders.Normalize(_values.GetValueOrDefault("llm_provider"));
        set => _values["llm_provider"] = AiProviders.Normalize(value);
    }

    public string LlmBaseUrl
    {
        get => Text("llm_api_base_url").Trim();
        set => _values["llm_api_base_url"] = value.Trim();
    }

    public string LlmModel
    {
        get => Text("llm_api_model").Trim();
        set => _values["llm_api_model"] = value.Trim();
    }

    public int LlmTimeout
    {
        get => AiProviders.NormalizeTimeout(_values.GetValueOrDefault("llm_api_timeout"));
        set => _values["llm_api_timeout"] = (long)AiProviders.NormalizeTimeout((long)value);
    }

    /// <summary>
    /// The API key: a plain llm_api_key wins (the Python settings page writes it), else the
    /// encrypted copy. Setting it stores only the encrypted copy and clears the plain field.
    /// </summary>
    public string ApiKey
    {
        get
        {
            string plain = Text(ApiKeyField).Trim();
            return plain.Length > 0 ? plain : SecretProtector.Unprotect(Text(ProtectedApiKeyField));
        }
        set
        {
            string key = value.Trim();
            if (SecretProtector.Available)
            {
                _values[ApiKeyField] = "";
                _values[ProtectedApiKeyField] = SecretProtector.Protect(key);
            }
            else
            {
                _values[ApiKeyField] = key;
                _values.Remove(ProtectedApiKeyField);
            }
        }
    }

    /// <summary>The checks the Python settings page makes before saving an API provider; null when fine.</summary>
    public static string? ValidateApi(string provider, string baseUrl, string model)
    {
        if (!AiProviders.IsRemote(provider))
        {
            return null;
        }
        if (!(baseUrl.StartsWith("https://", StringComparison.Ordinal) || baseUrl.StartsWith("http://", StringComparison.Ordinal)))
        {
            return "AI API 接口地址必须以 http:// 或 https:// 开头。";
        }
        return model.Length == 0 ? "请填写 AI API 模型名。" : null;
    }
}
