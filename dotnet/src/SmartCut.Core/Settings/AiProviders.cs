namespace SmartCut.Core.Settings;

/// <summary>ai_api_settings: the model providers the settings page offers and their default endpoints.</summary>
public static class AiProviders
{
    public sealed record Provider(string Id, string Label, string BaseUrl);

    public static readonly IReadOnlyList<Provider> All =
    [
        new("local", "本地模型", ""),
        new("openai_compatible", "OpenAI 兼容 · 自定义", ""),
        new("openai", "OpenAI", "https://api.openai.com/v1"),
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1"),
        new("dashscope", "通义千问（DashScope）", "https://dashscope.aliyuncs.com/compatible-mode/v1"),
        new("siliconflow", "硅基流动", "https://api.siliconflow.cn/v1"),
        new("moonshot", "Moonshot / Kimi", "https://api.moonshot.cn/v1"),
        new("zhipu", "智谱 GLM", "https://open.bigmodel.cn/api/paas/v4"),
        new("ollama", "Ollama / vLLM", "http://127.0.0.1:11434/v1"),
        new("anthropic", "Anthropic Claude", "https://api.anthropic.com/v1"),
        new("gemini", "Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai"),
    ];

    public const string DefaultProvider = "local";
    public const int DefaultTimeout = 120;
    public const int MinTimeout = 5;
    public const int MaxTimeout = 600;

    /// <summary>normalize_provider: a known id (lower-cased, trimmed), else local.</summary>
    public static string Normalize(object? value)
    {
        string text = PyObj.Truthy(value) ? PyObj.Str(value).Trim().ToLowerInvariant() : DefaultProvider;
        return All.Any(p => p.Id == text) ? text : DefaultProvider;
    }

    public static string DefaultBaseUrl(object? provider)
    {
        string id = Normalize(provider);
        return All.First(p => p.Id == id).BaseUrl;
    }

    /// <summary>normalize_timeout: int(float(value)) clamped to 5–600, 120 when it is not a number.</summary>
    public static int NormalizeTimeout(object? value)
    {
        double? number = value switch
        {
            long l => l,
            int i => i,
            double d => d,
            string s when double.TryParse(s.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) => parsed,
            _ => null,
        };
        if (number is not { } n || double.IsNaN(n) || double.IsInfinity(n))
        {
            return DefaultTimeout;
        }
        double truncated = Math.Truncate(n);
        return (int)Math.Clamp(truncated, MinTimeout, MaxTimeout);
    }

    public static bool IsRemote(object? provider) => Normalize(provider) != DefaultProvider;
}
