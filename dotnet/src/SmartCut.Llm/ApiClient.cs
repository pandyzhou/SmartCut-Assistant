using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmartCut.Core;

namespace SmartCut.Llm;

/// <summary>
/// llm_gateway.OpenAICompatibleClient: one remote chat client for the OpenAI-compatible,
/// Anthropic and Gemini protocols. Each request is retried once on network errors and on
/// 429/5xx; a known caller's answer is checked against its output contract and, when it fails,
/// the model gets one repair turn. Errors and the failure log (logs\ai-api.log) never contain
/// the key, header values or credentials embedded in the URL.
/// </summary>
public sealed partial class ApiClient : IChatModel
{
    /// <summary>ROLE_PROMPTS: the API's own system prompts; none of a local prompt's instruction text is sent.</summary>
    public static readonly IReadOnlyDictionary<string, string> RolePrompts = new Dictionary<string, string>
    {
        ["analyst"] = "你是视频素材分析员。只依据提供的台词、音频和画面证据做中立标注；"
            + "不得编造未出现的内容，不负责决定最终删留。按用户消息指定的格式输出，"
            + "不得添加解释性前后缀。",
        ["writer"] = "你是视频编剧。把完整素材整理成目标、过程、结果和过渡清晰的故事结构；"
            + "不得直接执行时间轴修改。章节只能引用输入里已有的事件或段落 ID。"
            + "按用户消息指定的格式输出，不得添加解释性前后缀。",
        ["editor"] = "你是执行剪辑师。只能基于给定事件和证据决定保留或删除，禁止虚构时间点，"
            + "禁止切断词句。严格使用本次输出合同，不得使用Markdown。",
        ["director"] = "你是总导演兼质量审片员。检查故事完整性、声音边界、画面连续性和误删风险；"
            + "只报告有证据的问题并给出可执行修复。按用户消息指定的结构输出，"
            + "不得添加解释性前后缀。",
        ["generic"] = "你是结构化视频处理助手。只使用提供的证据，按用户消息指定格式输出。",
    };

    private static readonly HttpClient SharedHttp = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    private readonly HttpClient _http;
    private readonly Action<TimeSpan> _sleep;

    public ApiClient(ApiSettings settings, string? logPath = null, string role = "generic", HttpClient? http = null, Action<TimeSpan>? sleep = null)
    {
        Settings = settings;
        Enabled = settings.Enabled;
        Provider = settings.Provider is { Length: > 0 } p ? p : "openai_compatible";
        Protocol = (settings.Protocol is { Length: > 0 } pr ? pr : "openai").ToLowerInvariant();
        BaseUrl = settings.BaseUrl.Trim();
        ApiKey = settings.ApiKey.Trim();
        Model = settings.Model.Trim();
        Timeout = Math.Clamp(settings.Timeout > 0 ? settings.Timeout : 120, 5, 600);
        Headers = settings.Headers;
        LogPath = logPath;
        Role = (role is { Length: > 0 } r ? r : "generic").ToLowerInvariant();
        _http = http ?? SharedHttp;
        _sleep = sleep ?? Thread.Sleep;
    }

    /// <summary>from_config: the settings of a SmartCut folder, failures logged to logs\ai-api.log there.</summary>
    public static ApiClient FromHome(string home, string role = "generic") =>
        new(ApiSettings.Load(home), Path.Combine(home, "logs", "ai-api.log"), role);

    public ApiSettings Settings { get; }
    public bool Enabled { get; }
    public string Provider { get; }
    public string Protocol { get; }
    public string BaseUrl { get; }
    public string Model { get; }
    public double Timeout { get; }
    public string Role { get; }
    public string? LogPath { get; }
    private string ApiKey { get; }
    private IReadOnlyDictionary<string, string> Headers { get; }

    public string Describe => $"AI API：{Provider} / {Role} / {Model}";

    public string ReviewedBy => "ai-api";

    /// <summary>_role_system: the role prompt, the shared editing policy for writer/editor/director, then the output contract.</summary>
    public static string RoleSystem(string role, string contract)
    {
        string name = ApiContracts.Roles.TryGetValue(contract, out string? mapped) ? mapped : (role ?? "").ToLowerInvariant();
        string prompt = RolePrompts.TryGetValue(name, out string? text) ? text : RolePrompts["generic"];
        if (name is "writer" or "editor" or "director")
        {
            prompt += "\n" + ApiContracts.Policy;
        }
        if (ApiContracts.Prompts.TryGetValue(contract, out string? rules))
        {
            prompt += "\n本次API输出合同：\n" + rules;
        }
        else if (contract == "json")
        {
            prompt += "\n仅输出满足用户消息字段要求的单个合法JSON对象，不加Markdown或说明。";
        }
        return prompt;
    }

    /// <summary>_expects_json: an unknown caller that still asks for a JSON edit decision.</summary>
    public static bool ExpectsJson(string? system, string? user)
    {
        string text = ((system ?? "") + "\n" + (user ?? "")).ToLowerInvariant();
        return text.Contains("json", StringComparison.Ordinal)
            && new[] { "只输出", "输出格式", "delete", "keep", "ranges", "剪辑单" }.Any(t => text.Contains(t, StringComparison.Ordinal));
    }

    public string Chat(string system, string user, int maxTokens = 400, double temperature = 0.3, CancellationToken cancel = default) =>
        Chat(system, user, maxTokens, temperature, null, cancel);

    /// <summary>chat: one answer, checked against the caller's contract with at most one repair turn.</summary>
    public string Chat(string system, string user, int maxTokens, double temperature, double? timeout, CancellationToken cancel = default)
    {
        if (!Enabled)
        {
            throw new ApiRequestException("AI API 未启用");
        }
        if (Model.Length == 0)
        {
            throw new ApiRequestException("AI API 模型名称为空");
        }
        string endpoint = Endpoint();
        string contract = ApiContracts.Detect(system, user);
        if (contract.Length == 0 && ExpectsJson(system, user))
        {
            contract = "json";
        }
        string roleSystem = RoleSystem(Role, contract);
        var messages = new List<(string Role, string Content)> { ("user", user ?? "") };
        double requestTimeout = timeout is { } t ? Math.Clamp(t, 5.0, 600.0) : Timeout;
        for (int attempt = 1; ; attempt++)
        {
            string text = Send(endpoint, roleSystem, messages, maxTokens, attempt == 1 ? temperature : 0.0, requestTimeout, cancel);
            try
            {
                return contract.Length > 0 ? ApiContracts.Validate(contract, text, user ?? "") : text;
            }
            catch (ContractException ex)
            {
                string detail = ex.Message;
                if (attempt == 2)
                {
                    LogFailure(endpoint, "输出合同重试失败：" + detail);
                    throw new ApiRequestException("AI API 两次未满足输出合同：" + detail);
                }
                string repair = $"上一次输出不满足本次合同：{detail}。请重新输出完整结果，严格保持原定字段、格式和输入编号，不要解释。";
                messages.Add(("assistant", text));
                messages.Add(("user", repair));
            }
        }
    }

    /// <summary>_endpoint: the request URL for the protocol (Gemini carries the key in the query).</summary>
    public string Endpoint() => Protocol switch
    {
        "anthropic" => AnthropicEndpoint(BaseUrl),
        "gemini" => GeminiEndpoint(BaseUrl, Model, ApiKey),
        _ => OpenAiEndpoint(BaseUrl),
    };

    public static string OpenAiEndpoint(string baseUrl)
    {
        UrlParts url = ParseUrl(baseUrl);
        string path = url.Path.TrimEnd('/');
        if (!path.EndsWith("/chat/completions", StringComparison.Ordinal))
        {
            path += path.Length > 0 ? "/chat/completions" : "/v1/chat/completions";
        }
        return (url with { Path = path, Fragment = "" }).Unsplit();
    }

    public static string AnthropicEndpoint(string baseUrl)
    {
        UrlParts url = ParseUrl(baseUrl);
        string path = url.Path.TrimEnd('/');
        if (!path.EndsWith("/messages", StringComparison.Ordinal))
        {
            path += path.EndsWith("/v1", StringComparison.Ordinal) ? "/messages" : "/v1/messages";
        }
        return (url with { Path = path, Fragment = "" }).Unsplit();
    }

    public static string GeminiEndpoint(string baseUrl, string model, string apiKey)
    {
        UrlParts url = ParseUrl(baseUrl);
        string path = url.Path.TrimEnd('/');
        if (path.EndsWith("/openai", StringComparison.Ordinal))
        {
            path = path[..^"/openai".Length];
        }
        string suffix = "/models/" + UrlParts.Quote(model, "-._/") + ":generateContent";
        if (!path.EndsWith(suffix, StringComparison.Ordinal))
        {
            path += suffix;
        }
        var query = UrlParts.ParseQsl(url.Query);
        if (apiKey.Length > 0 && !query.Any(q => q.Key == "key"))
        {
            query.Add(new("key", apiKey));
        }
        return (url with { Path = path, Query = UrlParts.UrlEncode(query), Fragment = "" }).Unsplit();
    }

    /// <summary>_public_endpoint: the URL without user info, query or fragment (both may hold credentials).</summary>
    public static string PublicEndpoint(string url)
    {
        try
        {
            UrlParts parts = UrlParts.Split(url ?? "");
            int at = parts.Netloc.LastIndexOf('@');
            return (parts with { Netloc = at >= 0 ? parts.Netloc[(at + 1)..] : parts.Netloc, Query = "", Fragment = "" }).Unsplit();
        }
        catch (FormatException)
        {
            return "(invalid-url)";
        }
    }

    /// <summary>_parse_url: an http(s) URL with a host and a valid port.</summary>
    private static UrlParts ParseUrl(string value)
    {
        UrlParts parsed;
        bool valid;
        try
        {
            parsed = UrlParts.Split(Py.Strip(value ?? ""));
            int? port = parsed.Port;
            valid = parsed.Hostname is { Length: > 0 } && (port is null || port is > 0 and <= 65535);
        }
        catch (FormatException)
        {
            throw new ApiRequestException("AI API 地址格式无效");
        }
        if (parsed.Scheme is not ("http" or "https") || !valid)
        {
            throw new ApiRequestException("AI API 地址必须是 http:// 或 https://");
        }
        return parsed;
    }

    internal Dictionary<string, string> RequestHeaders()
    {
        var headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" };
        foreach (var (key, value) in Headers)
        {
            headers[key] = value;
        }
        var names = headers.Keys.Select(k => k.ToLowerInvariant()).ToHashSet();
        if (Protocol == "anthropic")
        {
            if (ApiKey.Length > 0 && !names.Contains("x-api-key"))
            {
                headers["x-api-key"] = ApiKey;
            }
            if (!names.Contains("anthropic-version"))
            {
                headers["anthropic-version"] = "2023-06-01";
            }
        }
        else if (Protocol != "gemini" && ApiKey.Length > 0 && !names.Contains("authorization"))
        {
            headers["Authorization"] = "Bearer " + ApiKey;
        }
        return headers;
    }

    internal Dictionary<string, object?> Payload(string system, IReadOnlyList<(string Role, string Content)> messages, int maxTokens, double temperature)
    {
        List<object?> Rows(IEnumerable<(string Role, string Content)> rows) =>
            rows.Select(m => (object?)new Dictionary<string, object?> { ["role"] = m.Role, ["content"] = m.Content }).ToList();
        if (Protocol == "anthropic")
        {
            return new Dictionary<string, object?>
            {
                ["model"] = Model,
                ["system"] = system,
                ["messages"] = Rows(messages),
                ["max_tokens"] = (long)maxTokens,
                ["temperature"] = temperature,
            };
        }
        if (Protocol == "gemini")
        {
            var payload = new Dictionary<string, object?>
            {
                ["contents"] = new List<object?>
                {
                    new Dictionary<string, object?>
                    {
                        ["role"] = "user",
                        ["parts"] = new List<object?> { new Dictionary<string, object?> { ["text"] = string.Join("\n\n", messages.Select(m => m.Content)) } },
                    },
                },
                ["generationConfig"] = new Dictionary<string, object?> { ["maxOutputTokens"] = (long)maxTokens, ["temperature"] = temperature },
            };
            if (system.Length > 0)
            {
                payload["systemInstruction"] = new Dictionary<string, object?>
                {
                    ["parts"] = new List<object?> { new Dictionary<string, object?> { ["text"] = system } },
                };
            }
            return payload;
        }
        var all = new List<(string, string)>();
        if (system.Length > 0)
        {
            all.Add(("system", system));
        }
        all.AddRange(messages);
        return new Dictionary<string, object?>
        {
            ["model"] = Model,
            ["messages"] = Rows(all),
            ["max_tokens"] = (long)maxTokens,
            ["temperature"] = temperature,
            ["stream"] = false,
        };
    }

    /// <summary>_content: the answer text of a decoded response.</summary>
    internal string Content(object? payload)
    {
        static string Texts(object? items) => items switch
        {
            List<object?> list => string.Concat(list.OfType<Dictionary<string, object?>>().Select(i => PyObj.Truthy(i.GetValueOrDefault("text")) ? PyObj.Str(i["text"]) : "")),
            string => "",
            _ => throw new KeyNotFoundException(),
        };
        object? text;
        try
        {
            var root = payload as Dictionary<string, object?> ?? throw new KeyNotFoundException();
            if (Protocol == "anthropic")
            {
                text = Texts(root["content"]);
            }
            else if (Protocol == "gemini")
            {
                var candidates = (List<object?>)root["candidates"]!;
                var content = (Dictionary<string, object?>)((Dictionary<string, object?>)candidates[0]!)["content"]!;
                text = Texts(content["parts"]);
            }
            else
            {
                var choices = (List<object?>)root["choices"]!;
                var message = (Dictionary<string, object?>)((Dictionary<string, object?>)choices[0]!)["message"]!;
                text = message["content"];
                if (text is List<object?>)
                {
                    text = Texts(text);
                }
            }
        }
        catch (Exception ex) when (ex is KeyNotFoundException or ArgumentOutOfRangeException or InvalidCastException or NullReferenceException)
        {
            throw new ApiRequestException("AI API 返回格式无效：缺少文本内容");
        }
        if (text is not string s || Py.Strip(s).Length == 0)
        {
            throw new ApiRequestException("AI API 返回了空内容");
        }
        return Py.Strip(s);
    }

    private string Send(string endpoint, string system, IReadOnlyList<(string Role, string Content)> messages, int maxTokens, double temperature,
        double timeout, CancellationToken cancel)
    {
        byte[] body = Encoding.UTF8.GetBytes(PyJson.DumpsUnicode(Payload(system, messages, maxTokens, temperature)));
        string? lastError = null;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Content = new ByteArrayContent(body);
                foreach (var (name, value) in RequestHeaders())
                {
                    if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(value);
                    }
                    else if (!request.Headers.TryAddWithoutValidation(name, value))
                    {
                        request.Content.Headers.TryAddWithoutValidation(name, value);
                    }
                }
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timer.CancelAfter(TimeSpan.FromSeconds(timeout));
                using HttpResponseMessage response = _http.Send(request, HttpCompletionOption.ResponseContentRead, timer.Token);
                string raw = ReadText(response, timer.Token);
                if (!response.IsSuccessStatusCode)
                {
                    int code = (int)response.StatusCode;
                    string detail = PyText.Slice(raw, 0, 2000);
                    lastError = $"HTTP {code}{(detail.Length > 0 ? "：" + detail : "")}";
                    if (code is 429 or 500 or 502 or 503 or 504 && attempt == 1)
                    {
                        _sleep(TimeSpan.FromSeconds(0.8));
                        continue;
                    }
                    break;
                }
                object? decoded;
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(raw);
                    decoded = PyObj.FromJson(doc.RootElement);
                }
                catch (Exception ex) when (ex is JsonException or OverflowException or FormatException)
                {
                    throw new InvalidDataException(ex.Message);
                }
                return Content(decoded);
            }
            catch (ApiRequestException ex)
            {
                lastError = ex.Message;
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                                       or OperationCanceledException && !cancel.IsCancellationRequested)
            {
                lastError = ex is OperationCanceledException ? "timed out" : (ex.Message is { Length: > 0 } m ? m : ex.GetType().Name);
                if (attempt == 1)
                {
                    _sleep(TimeSpan.FromSeconds(0.8));
                    continue;
                }
                break;
            }
        }
        string safe = Redact(lastError ?? "未知错误");
        LogFailure(endpoint, safe);
        throw new ApiRequestException("AI API 请求失败：" + PyText.Slice(safe, 0, 500));
    }

    private static string ReadText(HttpResponseMessage response, CancellationToken cancel)
    {
        using Stream stream = response.Content.ReadAsStream(cancel);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return new UTF8Encoding(false, false).GetString(memory.ToArray());
    }

    /// <summary>_redact: every configured secret (raw and URL-encoded), bearer tokens, key=value credentials and URL queries masked.</summary>
    public string Redact(string? value)
    {
        string text = value ?? "";
        var secrets = new List<string> { ApiKey };
        secrets.AddRange(Headers.Values.Where(v => v.Length > 0));
        try
        {
            UrlParts parsed = UrlParts.Split(BaseUrl);
            secrets.AddRange(UrlParts.ParseQsl(parsed.Query, keepBlank: false).Select(q => q.Value).Where(v => v.Length > 0));
            int at = parsed.Netloc.LastIndexOf('@');
            if (at >= 0)
            {
                string info = parsed.Netloc[..at];
                int colon = info.IndexOf(':');
                string user = colon >= 0 ? info[..colon] : info;
                string? password = colon >= 0 ? info[(colon + 1)..] : null;
                if (user.Length > 0)
                {
                    secrets.Add(user);
                }
                if (password is { Length: > 0 })
                {
                    secrets.Add(password);
                }
            }
        }
        catch (FormatException)
        {
        }
        foreach (string secret in secrets)
        {
            if (secret.Length == 0)
            {
                continue;
            }
            foreach (string encoded in new[] { secret, UrlParts.Quote(secret, ""), UrlParts.QuotePlus(secret, "") })
            {
                text = text.Replace(encoded, "***", StringComparison.Ordinal);
            }
        }
        text = UrlInText().Replace(text, m => PublicEndpoint(m.Value));
        text = BearerToken().Replace(text, "$1***");
        text = KeyValueCredential().Replace(text, "$1***");
        return text;
    }

    private void LogFailure(string endpoint, string message)
    {
        if (string.IsNullOrEmpty(LogPath))
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(LogPath))!);
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            string error = PyText.Slice(Redact(message).Replace("\r", " ").Replace("\n", " "), 0, 1200);
            string line = $"[{stamp}] provider={Provider} role={Role} model={(Model.Length > 0 ? Model : "(empty)")} endpoint={PublicEndpoint(endpoint)} error={error}\n";
            File.AppendAllText(LogPath, Redact(line), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex("https?://[^\\s<>\"']+")]
    private static partial Regex UrlInText();

    [GeneratedRegex("(?i)(bearer\\s+)[^\\s\"',}]+")]
    private static partial Regex BearerToken();

    [GeneratedRegex("(?i)((?:api[_-]?key|authorization|x-api-key|access[_-]?token|\\bkey)[\"']?\\s*[:=]\\s*[\"']?)[^\\s\"',}&]+")]
    private static partial Regex KeyValueCredential();
}
