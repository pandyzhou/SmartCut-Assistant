using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Llm;
using SmartCut.Core.Settings;

namespace SmartCut.Llm;

/// <summary>
/// llm_config.api_settings: the remote model the settings page chose (conf\settings.json), with
/// environment variables (SMARTCUT_AI_*) taking precedence so a key need not be stored on disk,
/// and extra request headers from llm.json, settings.json and SMARTCUT_AI_HEADERS.
/// Secret-bearing: never log or print an instance (ToString hides the key and headers).
/// </summary>
public sealed record ApiSettings(
    bool Enabled,
    string Provider,
    string Protocol,
    string BaseUrl,
    string ApiKey,
    string Model,
    int Timeout,
    IReadOnlyDictionary<string, string> Headers)
{
    public static ApiSettings Load(string home, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        string? Env(string name) => environment(name) is { Length: > 0 } value ? value : null;
        AppSettings app = AppSettings.Load(home);
        string provider = AiProviders.Normalize(Env("SMARTCUT_AI_PROVIDER") ?? (app.Text("llm_provider") is { Length: > 0 } p ? p : null));
        string baseUrl = (Env("SMARTCUT_AI_BASE_URL") ?? (app.Text("llm_api_base_url") is { Length: > 0 } u ? u : null)
            ?? AiProviders.DefaultBaseUrl(provider)).Trim();
        string apiKey = (Env("SMARTCUT_AI_API_KEY") ?? app.ApiKey).Trim();
        string model = (Env("SMARTCUT_AI_MODEL") ?? app.Text("llm_api_model")).Trim();
        int timeout = AiProviders.NormalizeTimeout(Env("SMARTCUT_AI_TIMEOUT") ?? app["llm_api_timeout"]);

        var headers = new List<KeyValuePair<string, object?>>();
        void Merge(object? source)
        {
            if (source is not Dictionary<string, object?> map)
            {
                return;
            }
            foreach (var (key, value) in map)
            {
                int at = headers.FindIndex(h => h.Key == key);
                if (at >= 0)
                {
                    headers[at] = new(key, value);
                }
                else
                {
                    headers.Add(new(key, value));
                }
            }
        }
        var llm = LocalModelConfig.Load(home);
        Merge((llm.GetValueOrDefault("api") as Dictionary<string, object?>)?.GetValueOrDefault("headers"));
        object? appHeaders = app["llm_api_headers"];
        if (appHeaders is string text && Py.Strip(text).Length > 0)
        {
            appHeaders = TryLoads(text) ?? new Dictionary<string, object?>();
        }
        Merge(appHeaders);
        if (Env("SMARTCUT_AI_HEADERS") is { } envHeaders)
        {
            Merge(TryLoads(envHeaders));
        }
        var clean = new Dictionary<string, string>();
        foreach (var (key, value) in headers)
        {
            string name = Py.Strip(key);
            if (name.Length > 0 && value is not null)
            {
                clean[name] = PyObj.Str(value);
            }
        }
        string protocol = provider == "anthropic" ? "anthropic" : provider == "gemini" ? "gemini" : "openai";
        return new ApiSettings(AiProviders.IsRemote(provider), provider, protocol, baseUrl, apiKey, model, timeout, clean);
    }

    /// <summary>
    /// llm_gateway.backend_signature: "local", or "api:" + SHA-256 of the provider, protocol, URL,
    /// model, key, headers and contract schema; a cache identity the key cannot be read back from.
    /// </summary>
    public string BackendSignature()
    {
        if (!Enabled)
        {
            return "local";
        }
        var identity = new Dictionary<string, object?>
        {
            ["provider"] = Provider,
            ["protocol"] = Protocol,
            ["base_url"] = BaseUrl,
            ["model"] = Model,
            ["api_key"] = ApiKey,
            ["headers"] = Headers.ToDictionary(h => h.Key, h => (object?)h.Value),
            ["contract_schema"] = ApiContracts.Schema,
        };
        string body = PyJson.DumpsCanonical(identity);
        return "api:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
    }

    public override string ToString() => $"ApiSettings {{ Enabled = {Enabled}, Provider = {Provider}, Model = {Model} }}";

    private static object? TryLoads(string text)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            return PyObj.FromJson(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or FormatException)
        {
            return null;
        }
    }
}
