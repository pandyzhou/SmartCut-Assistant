using System.Text.Json;

namespace SmartCut.Core.Editing;

/// <summary>
/// The editing configuration the workflow hands its stages: autocut.DEFAULT_CONF overlaid
/// with conf\autocut.json (autocut.load_conf), the edit mode's select settings
/// (edit_modes.apply_to_conf) and the 1920-wide default scale the editor stage sets.
/// </summary>
public static class EditConfig
{
    public const string DefaultMode = "gameplay";

    /// <summary>autocut.DEFAULT_CONF, value for value.</summary>
    public const string DefaultJson = """
        {
          "blank": {
            "max_keep_blank": 6.0,
            "keep_head": 3.0,
            "keep_tail": 1.0,
            "min_cut": 1.5,
            "min_blank": 1.5,
            "gap_merge": 0.8,
            "motion_below": 0.055,
            "level_below_db": -55.0,
            "protect_window": 8.0,
            "peak_percentile": 90.0,
            "motion_percentile": 90.0
          },
          "protect": {
            "shock_words": [
              "卧槽", "我靠", "啊？", "这也行", "不是吧", "这么猛", "离谱", "真的假的",
              "牛", "牛逼", "完了", "没了", "这么大", "这么高", "这也太", "怎么可",
              "不可能", "见鬼", "什么情况", "哎哟", "哇", "我去", "天哪", "好家伙"
            ],
            "unfinished_endings": [
              "然后", "就是", "那个", "这个", "所以", "因为", "但是", "而且",
              "的话", "的时候", "对了", "还有"
            ]
          },
          "select": {
            "enabled": false,
            "target_ratio": 0,
            "weight_cps": 1.0,
            "weight_prog": 0.0,
            "min_card": 4.0
          },
          "transition": {
            "crossfade": 0.5,
            "corr_threshold": 0.55,
            "voice_margin": 1.0,
            "audio_gap_max": 2.0,
            "visual_only": "cut",
            "vfade_min_hist": 0.55,
            "vfade": 0.22,
            "shot_snap": "1",
            "shot_snap_tol": 0.6,
            "micro_bridge": 0.0
          },
          "render": {
            "crf": 20,
            "x264_preset": "veryfast",
            "preset": "p5",
            "audio_bitrate": "192k",
            "use_nvenc": true,
            "encoder": "auto",
            "nvenc_preset": "p1",
            "nvenc_cq": 30,
            "mix_tracks": true,
            "export_stems": false
          }
        }
        """;

    /// <summary>edit_modes.MODES: the select settings each mode applies.</summary>
    private static readonly Dictionary<string, (string Label, string Genre, string AutoRetake, string RetakeLlm)> Modes = new()
    {
        ["gameplay"] = ("游戏实况", "gameplay", "1", "1"),
        ["general"] = ("通用视频", "off", "0", "0"),
    };

    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["game"] = "gameplay",
        ["游戏"] = "gameplay",
        ["游戏实况"] = "gameplay",
        ["off"] = "general",
        ["generic"] = "general",
        ["通用"] = "general",
        ["通用视频"] = "general",
    };

    /// <summary>A fresh copy of autocut.DEFAULT_CONF.</summary>
    public static Dictionary<string, object?> Defaults()
    {
        using JsonDocument doc = JsonDocument.Parse(DefaultJson);
        return (Dictionary<string, object?>)PyObj.FromJson(doc.RootElement)!;
    }

    /// <summary>edit_modes.normalize: a known mode name or alias (case and surrounding space ignored), else gameplay.</summary>
    public static string NormalizeMode(string? name)
    {
        string key = Py.Strip(name ?? "").ToLowerInvariant();
        key = Aliases.GetValueOrDefault(key, key);
        return Modes.ContainsKey(key) ? key : DefaultMode;
    }

    /// <summary>edit_modes.profile(name)["story_structure"]: whether the mode edits along a script of chapters (only gameplay does).</summary>
    public static bool StoryStructure(string? name) => NormalizeMode(name) == "gameplay";

    /// <summary>edit_modes.label.</summary>
    public static string ModeLabel(string? name) => Modes[NormalizeMode(name)].Label;

    /// <summary>
    /// autocut.load_conf: the defaults with each top-level entry of the JSON file laid over them
    /// (dictionaries merged one level deep, anything else replaced). An unreadable file means
    /// the defaults; the reason goes to <paramref name="log"/>.
    /// </summary>
    public static Dictionary<string, object?> LoadConf(string? path, Action<string>? log = null)
    {
        Dictionary<string, object?> conf = Defaults();
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return conf;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (PyObj.FromJson(doc.RootElement) is not Dictionary<string, object?> user)
            {
                throw new InvalidDataException("配置文件顶层不是对象");
            }
            foreach (var (key, value) in user)
            {
                if (value is Dictionary<string, object?> section && conf.GetValueOrDefault(key) is Dictionary<string, object?> current)
                {
                    foreach (var (name, item) in section)
                    {
                        current[name] = item;
                    }
                }
                else
                {
                    conf[key] = value;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            log?.Invoke($"配置文件读不了，用默认值：{ex.Message}");
            return Defaults();
        }
        return conf;
    }

    /// <summary>edit_modes.apply_to_conf: the mode's edit_mode, genre and retake switches in conf["select"].</summary>
    public static Dictionary<string, object?> ApplyMode(Dictionary<string, object?> conf, string? mode)
    {
        string key = NormalizeMode(mode);
        var row = Modes[key];
        if (conf.GetValueOrDefault("select") is not Dictionary<string, object?> select)
        {
            if (!conf.ContainsKey("select"))
            {
                select = new Dictionary<string, object?>();
                conf["select"] = select;
            }
            else
            {
                throw new InvalidDataException("conf[\"select\"] 不是对象");
            }
        }
        select["edit_mode"] = key;
        select["genre"] = row.Genre;
        select["auto_retake"] = row.AutoRetake;
        select["retake_llm"] = row.RetakeLlm;
        return conf;
    }

    /// <summary>
    /// The configuration the editor stage hands on: load_conf, the mode applied, and
    /// render.scale defaulting to "1920:-2".
    /// </summary>
    public static Dictionary<string, object?> ForEditor(string home, string? mode, Action<string>? log = null)
    {
        Dictionary<string, object?> conf = ApplyMode(LoadConf(Path.Combine(home, "conf", "autocut.json"), log), mode);
        if (conf.GetValueOrDefault("render") is not Dictionary<string, object?> render)
        {
            render = new Dictionary<string, object?>();
            conf["render"] = render;
        }
        object? scale = render.GetValueOrDefault("scale");
        render["scale"] = PyObj.Truthy(scale) ? scale : "1920:-2";
        return conf;
    }
}
