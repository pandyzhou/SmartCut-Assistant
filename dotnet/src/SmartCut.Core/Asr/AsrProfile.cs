using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SmartCut.Core.Asr;

/// <summary>
/// asr_hints.py: the recogniser's domain prompt and the short list of correct spellings
/// (hotwords) read from the user's glossaries, plus the shared ASR preferences.
/// </summary>
public static class AsrHints
{
    public const string InitialContext = "以下是中文游戏实况解说，语言为普通话。";
    public const int MaxHotwordChars = 180;
    public const string DefaultModel = "large-v3";
    public const long DefaultBeamSize = 5;
    public const double CompressionRatioThreshold = 1.8;
    public const double NoSpeechThreshold = 0.6;

    /// <summary>VAD_PARAMETERS: keeps one-word replies (no minimum speech) and pads soft consonants.</summary>
    public static Dictionary<string, object?> VadParameters() => new()
    {
        ["threshold"] = 0.5,
        ["min_speech_duration_ms"] = 0L,
        ["min_silence_duration_ms"] = 350L,
        ["speech_pad_ms"] = 400L,
    };

    /// <summary>settings(base): "model" and "asr_batch" from conf/settings.json, nothing when unreadable.</summary>
    public static Dictionary<string, object?> Settings(string home)
    {
        var picked = new Dictionary<string, object?>();
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(Path.Combine(home, "conf", "settings.json"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return picked;
        }
        object? value;
        try
        {
            // Python opens it as plain utf-8, so a byte-order mark makes json.load fail.
            if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            {
                return picked;
            }
            using JsonDocument doc = JsonDocument.Parse(new UTF8Encoding(false, true).GetString(bytes));
            value = PyObj.FromJson(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or OverflowException)
        {
            return picked;
        }
        if (value is Dictionary<string, object?> map)
        {
            foreach (string key in new[] { "model", "asr_batch" })
            {
                if (map.TryGetValue(key, out object? item))
                {
                    picked[key] = item;
                }
            }
        }
        return picked;
    }

    /// <summary>configured_model: ASR_MODEL, else the settings' model, else large-v3.</summary>
    public static string ConfiguredModel(string home, Func<string, string?> env)
    {
        object? value = env("ASR_MODEL") is { Length: > 0 } fromEnv ? fromEnv
            : Settings(home).TryGetValue("model", out object? saved) && PyObj.Truthy(saved) ? saved
            : DefaultModel;
        string text = Py.Strip(PyObj.Str(value));
        return text.Length > 0 ? text : DefaultModel;
    }

    /// <summary>beam_size(): ASR_BEAM when it is a positive integer, else 5.</summary>
    public static long BeamSize(Func<string, string?> env)
    {
        string? value = env("ASR_BEAM");
        if (value is null)
        {
            return DefaultBeamSize;
        }
        return Py.TryParseInt(value, out long beam) && beam > 0 ? beam : DefaultBeamSize;
    }

    /// <summary>batch_size(base): int(float(asr_batch)), never below 0; 0 when unreadable.</summary>
    public static long BatchSize(string home)
    {
        object? value = Settings(home).TryGetValue("asr_batch", out object? saved) ? saved : 0L;
        double? number = value is string or double or long or int or bool ? PyObj.Float(value) : null;
        if (number is not double d || !double.IsFinite(d))
        {
            return 0;
        }
        double whole = Math.Truncate(d);
        return whole <= 0 ? 0 : whole >= long.MaxValue ? long.MaxValue : (long)whole;
    }

    /// <summary>_clean: one space for any whitespace run; 2–16 characters; no #, braces or line breaks.</summary>
    internal static string Clean(string? value)
    {
        string text = PyText.CollapseSpace(Py.Strip(value ?? ""), " ");
        int length = PyText.Length(text);
        if (length is < 2 or > 16)
        {
            return "";
        }
        return text.IndexOfAny(['#', '{', '}', '\n', '\r']) >= 0 ? "" : text;
    }

    /// <summary>_terms_from_file: the correct spelling (left of "|", right of "=") of every line.</summary>
    internal static List<string> TermsFromFile(string path)
    {
        var terms = new List<string>();
        string text;
        try
        {
            text = File.ReadAllText(path, new UTF8Encoding(false, true)); // strips a BOM, like utf-8-sig
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return terms;
        }
        // Text-mode iteration splits on \n, \r\n and \r only.
        foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string line = Py.Strip(raw);
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            string left = line.Split('|', 2)[0];
            int eq = left.IndexOf('=');
            string term = Clean(Py.Strip(eq >= 0 ? left[(eq + 1)..] : left));
            if (term.Length > 0)
            {
                terms.Add(term);
            }
        }
        return terms;
    }

    /// <summary>
    /// load_terms: the user's glossaries first (conf/asr_terms.txt, conf/terms.txt), then the
    /// caller's hints, then models/asr/term.txt and kb/04_游戏机制.txt; duplicates dropped ignoring case.
    /// </summary>
    public static List<string> LoadTerms(string home, IEnumerable<string> extraTerms)
    {
        var values = new List<string>();
        values.AddRange(TermsFromFile(Path.Combine(home, "conf", "asr_terms.txt")));
        values.AddRange(TermsFromFile(Path.Combine(home, "conf", "terms.txt")));
        foreach (string value in extraTerms)
        {
            string term = Clean(value);
            if (term.Length > 0)
            {
                values.Add(term);
            }
        }
        values.AddRange(TermsFromFile(Path.Combine(home, "models", "asr", "term.txt")));
        values.AddRange(TermsFromFile(Path.Combine(home, "kb", "04_游戏机制.txt")));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<string>();
        foreach (string term in values)
        {
            if (seen.Add(PyText.CaseFold(term)))
            {
                unique.Add(term);
            }
        }
        return unique;
    }

    /// <summary>bounded_join: whole terms only, skipping any that would overrun the budget.</summary>
    public static string BoundedJoin(IEnumerable<string> terms, int maxChars = MaxHotwordChars)
    {
        var picked = new List<string>();
        int used = 0;
        foreach (string term in terms)
        {
            int extra = PyText.Length(term) + (picked.Count > 0 ? 1 : 0);
            if (used + extra > maxChars)
            {
                continue;
            }
            picked.Add(term);
            used += extra;
        }
        return string.Join(" ", picked);
    }

    /// <summary>build: (the stable domain prompt, the hotword string, the hotwords as a list).</summary>
    public static (string Context, string Hotwords, List<string> Selected) Build(string home, IEnumerable<string> extraTerms,
        int maxHotwordChars = MaxHotwordChars)
    {
        string hotwords = BoundedJoin(LoadTerms(home, extraTerms), maxHotwordChars);
        return (InitialContext, hotwords, hotwords.Length > 0 ? [.. hotwords.Split(' ')] : []);
    }
}

/// <summary>
/// index.asr_profile: a snapshot of every recognition input, signed, so an old transcript
/// cannot pass for one made with today's settings (index_freshness compares the signature).
/// </summary>
public static class AsrProfile
{
    public const long Version = 9;

    /// <summary>JARGON_PROMPT: a short word list (never a sentence, or Whisper echoes it).</summary>
    public const string JargonPrompt =
        "我的世界 科技包 整合包 机械动力 通用机械 应用能源 格雷科技 沉浸工程 "
        + "粉碎轮 传动轴 齿轮 研磨机 压板机 熔炉 矿石 残骸 背包 物品栏 工作台 "
        + "下界 末地 区块 红石 刷怪笼 附魔 转速 合成 搭建";

    /// <summary>_HINT_MAX: Whisper's prompt holds 224 tokens, about one per Chinese character.</summary>
    public const int HintMax = 140;

    /// <summary>The profile dict in Python's key order, "signature" last.</summary>
    public static Dictionary<string, object?> Compute(string home, string? modelSize = null, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        (string context, string hotwords, _) = AsrHints.Build(home, PyText.SplitWhitespace(JargonPrompt), HintMax);
        var profile = new Dictionary<string, object?>
        {
            ["version"] = Version,
            ["model"] = string.IsNullOrEmpty(modelSize) ? AsrHints.ConfiguredModel(home, env) : modelSize,
            ["beam_size"] = AsrHints.BeamSize(env),
            ["batch_size"] = AsrHints.BatchSize(home),
            ["language"] = "zh",
            ["task"] = "transcribe",
            ["temperature"] = 0.0,
            ["condition_on_previous_text"] = false,
            ["word_timestamps"] = true,
            ["vad_parameters"] = AsrHints.VadParameters(),
            ["compression_ratio_threshold"] = AsrHints.CompressionRatioThreshold,
            ["no_speech_threshold"] = AsrHints.NoSpeechThreshold,
            ["initial_prompt"] = context,
            ["hotwords"] = hotwords,
        };
        profile["signature"] = Signature(profile);
        return profile;
    }

    /// <summary>sha256 of the canonical JSON of the profile without its signature.</summary>
    public static string Signature(Dictionary<string, object?> profile)
    {
        var unsigned = new Dictionary<string, object?>(profile);
        unsigned.Remove("signature");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PyJson.DumpsCanonical(unsigned)))).ToLowerInvariant();
    }
}
