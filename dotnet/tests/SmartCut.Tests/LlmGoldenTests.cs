using System.Text.Json;
using SmartCut.Core;
using SmartCut.Llm;

namespace SmartCut.Tests;

/// <summary>
/// The remote model layer against the Python reference (tools/golden/g_llm.py): every output
/// contract verdict and normal form, caller detection, role prompts, endpoint URLs, redaction,
/// proofread's correction rules, backend signatures and the API settings read from a folder.
/// </summary>
public class LlmGoldenTests
{
    private static JsonElement Doc => GoldenData.Cases("llm")[0];

    [Fact]
    public void ContractsMatchPython()
    {
        var problems = new List<string>();
        foreach (JsonElement c in Doc.GetProperty("contracts").EnumerateArray())
        {
            string key = c.GetProperty("key").GetString()!, raw = c.GetProperty("raw").GetString()!, user = c.GetProperty("user").GetString()!;
            string expected = c.TryGetProperty("ok", out JsonElement ok) ? "OK " + ok.GetString() : "ERR " + c.GetProperty("error").GetString();
            string actual;
            try
            {
                actual = "OK " + ApiContracts.Validate(key, raw, user);
            }
            catch (ContractException ex)
            {
                actual = "ERR " + ex.Message;
            }
            if (actual != expected)
            {
                problems.Add($"[{key}] {raw}\n  Python: {expected}\n  C#:     {actual}");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void DetectionAndRolePromptsMatchPython()
    {
        foreach (JsonElement c in Doc.GetProperty("detect").EnumerateArray())
        {
            string system = c.GetProperty("system").GetString()!, user = c.GetProperty("user").GetString()!;
            Assert.Equal(c.GetProperty("key").GetString(), ApiContracts.Detect(system, user));
            Assert.Equal(c.GetProperty("expects_json").GetBoolean(), ApiClient.ExpectsJson(system, user));
        }
        foreach (JsonElement c in Doc.GetProperty("roles").EnumerateArray())
        {
            Assert.Equal(c.GetProperty("text").GetString(), ApiClient.RoleSystem(c.GetProperty("role").GetString()!, c.GetProperty("contract").GetString()!));
        }
    }

    [Fact]
    public void EndpointsMatchPython()
    {
        var problems = new List<string>();
        foreach (JsonElement c in Doc.GetProperty("endpoints").EnumerateArray())
        {
            string url = c.GetProperty("base").GetString()!, protocol = c.GetProperty("protocol").GetString()!;
            string expected = c.TryGetProperty("url", out JsonElement u) ? u.GetString()! : "ERR " + c.GetProperty("error").GetString();
            string actual;
            try
            {
                actual = protocol switch
                {
                    "openai" => ApiClient.OpenAiEndpoint(url),
                    "anthropic" => ApiClient.AnthropicEndpoint(url),
                    "gemini" => ApiClient.GeminiEndpoint(url, "gemini-2.5 flash/x", "k e+y/1"),
                    "gemini-plain" => ApiClient.GeminiEndpoint(url, "m", c.GetProperty("key").GetString()!),
                    _ => ApiClient.PublicEndpoint(url),
                };
            }
            catch (ApiRequestException ex)
            {
                actual = "ERR " + ex.Message;
            }
            if (actual != expected)
            {
                problems.Add($"[{protocol}] {url}\n  Python: {expected}\n  C#:     {actual}");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void RedactionMatchesPython()
    {
        var settings = new ApiSettings(true, "openai", "openai", "https://url-user:url-password@host.test/v4?key=query-secret&empty=",
            "private key/+", "m", 120, new Dictionary<string, string> { ["X-Private"] = "header-secret", ["X-Empty"] = "" });
        var client = new ApiClient(settings, role: "editor");
        foreach (JsonElement c in Doc.GetProperty("redact").EnumerateArray())
        {
            Assert.Equal(c.GetProperty("safe").GetString(), client.Redact(c.GetProperty("text").GetString()));
        }
    }

    [Fact]
    public void CorrectionRulesMatchPython()
    {
        JsonElement doc = Doc.GetProperty("corrections");
        var pairs = ProofreadRules.KnownPairsFromTable(doc.GetProperty("table").GetString()!);
        Assert.Equal(Pairs(doc.GetProperty("pairs")), pairs);
        var problems = new List<string>();
        foreach (JsonElement c in doc.GetProperty("cases").EnumerateArray())
        {
            string old = c.GetProperty("old").GetString()!, now = c.GetProperty("new").GetString()!;
            string expected = c.GetProperty("problem").GetString()!;
            string actual = ProofreadRules.CorrectionViolation(old, now, pairs);
            if (actual != expected)
            {
                problems.Add($"{old} → {now}: Python「{expected}」C#「{actual}」");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        foreach (JsonElement c in doc.GetProperty("table_cases").EnumerateArray())
        {
            Assert.Equal(Pairs(c.GetProperty("pairs")), ProofreadRules.KnownPairsFromTable(c.GetProperty("table").GetString()!));
        }
    }

    [Fact]
    public void BackendSignaturesMatchPython()
    {
        foreach (JsonElement c in Doc.GetProperty("signatures").EnumerateArray())
        {
            Assert.Equal(c.GetProperty("signature").GetString(), FromDict(c.GetProperty("settings")).BackendSignature());
        }
    }

    [Fact]
    public void SettingsFromAFolderMatchPython()
    {
        foreach (JsonElement c in Doc.GetProperty("settings").EnumerateArray())
        {
            using var home = new TempFolder();
            Directory.CreateDirectory(Path.Combine(home.Path, "conf"));
            if (c.GetProperty("settings").ValueKind == JsonValueKind.Object)
            {
                File.WriteAllText(Path.Combine(home.Path, "conf", "settings.json"), c.GetProperty("settings").GetRawText());
            }
            if (c.GetProperty("llm").ValueKind == JsonValueKind.Object)
            {
                File.WriteAllText(Path.Combine(home.Path, "conf", "llm.json"), c.GetProperty("llm").GetRawText());
            }
            var env = c.GetProperty("env").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
            ApiSettings actual = ApiSettings.Load(home.Path, name => env.GetValueOrDefault(name));
            ApiSettings expected = FromDict(c.GetProperty("result"));
            Assert.Equal(expected.Enabled, actual.Enabled);
            Assert.Equal(expected.Provider, actual.Provider);
            Assert.Equal(expected.Protocol, actual.Protocol);
            Assert.Equal(expected.BaseUrl, actual.BaseUrl);
            Assert.Equal(expected.ApiKey, actual.ApiKey);
            Assert.Equal(expected.Model, actual.Model);
            Assert.Equal(expected.Timeout, actual.Timeout);
            Assert.Equal(expected.Headers.ToList(), actual.Headers.ToList());
            Assert.Equal(c.GetProperty("signature").GetString(), actual.BackendSignature());
        }
    }

    private static List<(string, string)> Pairs(JsonElement rows) =>
        rows.EnumerateArray().Select(p => (p[0].GetString()!, p[1].GetString()!)).ToList();

    private static ApiSettings FromDict(JsonElement s)
    {
        var headers = new Dictionary<string, string>();
        if (s.TryGetProperty("headers", out JsonElement h) && h.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in h.EnumerateObject())
            {
                headers[p.Name] = p.Value.GetString()!;
            }
        }
        string Str(string key) => s.TryGetProperty(key, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        int timeout = s.TryGetProperty("timeout", out JsonElement t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : 120;
        return new ApiSettings(s.GetProperty("enabled").GetBoolean(), Str("provider"), Str("protocol"), Str("base_url"), Str("api_key"), Str("model"), timeout, headers);
    }
}
