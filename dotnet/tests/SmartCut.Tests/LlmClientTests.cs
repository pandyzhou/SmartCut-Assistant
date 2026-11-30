using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SmartCut.Bridge;
using SmartCut.Llm;

namespace SmartCut.Tests;

/// <summary>
/// llm_gateway's client on a local stand-in server (the three protocols, one retry, the contract
/// repair turn, credential-free errors and log), setup_llm's safe unpacking, the llama-server
/// command line and model choice, and the opening voice detector.
/// </summary>
public class LlmClientTests
{
    private sealed record Seen(string Method, string Path, Dictionary<string, string> Headers, JsonElement Body);

    private static HttpServer Serve(List<Seen> seen, Func<Seen, (int Status, string Body)> answer)
    {
        var server = new HttpServer(0, request =>
        {
            int length = int.Parse(request.Header("Content-Length") ?? "0");
            byte[] body = request.ReadBody(length);
            using JsonDocument doc = JsonDocument.Parse(body.Length > 0 ? body : "{}"u8.ToArray());
            var row = new Seen(request.Method, request.Path, request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value), doc.RootElement.Clone());
            lock (seen)
            {
                seen.Add(row);
            }
            var (status, text) = answer(row);
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            // The stand-in closes the connection after each answer; saying so keeps HttpClient from reusing it.
            return new BridgeResponse(status, [new("Content-Type", "application/json"), new("Content-Length", bytes.Length.ToString()), new("Connection", "close")], bytes);
        });
        server.Start();
        return server;
    }

    private static ApiClient Client(string protocol, int port, string? log = null, string path = "/v1") =>
        new(new ApiSettings(true, protocol == "openai" ? "deepseek" : protocol, protocol, $"http://127.0.0.1:{port}{path}", "sk-secret-123",
                "test-model", 30, new Dictionary<string, string> { ["X-Route"] = "route-secret" }),
            log, "editor", sleep: _ => { });

    [Fact]
    public void OpenAiCompatibleRequest()
    {
        var seen = new List<Seen>();
        using HttpServer server = Serve(seen, _ => (200, """{"choices":[{"message":{"content":"  你好  "}}]}"""));
        string answer = Client("openai", server.Port).Chat("本地提示词", "问题", 77, 0.25);
        Assert.Equal("你好", answer);
        Seen request = Assert.Single(seen);
        Assert.Equal("/v1/chat/completions", request.Path);
        Assert.Equal("Bearer sk-secret-123", request.Headers["authorization"]);
        Assert.Equal("route-secret", request.Headers["x-route"]);
        Assert.Equal("test-model", request.Body.GetProperty("model").GetString());
        Assert.Equal(77, request.Body.GetProperty("max_tokens").GetInt32());
        Assert.Equal(0.25, request.Body.GetProperty("temperature").GetDouble());
        Assert.False(request.Body.GetProperty("stream").GetBoolean());
        JsonElement messages = request.Body.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal(ApiClient.RoleSystem("editor", ""), messages[0].GetProperty("content").GetString());
        Assert.DoesNotContain("本地提示词", messages[0].GetProperty("content").GetString());
        Assert.Equal("问题", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public void AnthropicAndGeminiRequests()
    {
        var seen = new List<Seen>();
        using HttpServer server = Serve(seen, s => s.Path.Contains("generateContent")
            ? (200, """{"candidates":[{"content":{"parts":[{"text":"甲"},{"text":"乙"},"x"]}}]}""")
            : (200, """{"content":[{"type":"text","text":"丙"},{"type":"text","text":"丁"}]}"""));
        Assert.Equal("丙丁", Client("anthropic", server.Port).Chat("s", "u"));
        Assert.Equal("甲乙", Client("gemini", server.Port, path: "/v1beta/openai").Chat("s", "u"));
        Assert.Equal("/v1/messages", seen[0].Path);
        Assert.Equal("sk-secret-123", seen[0].Headers["x-api-key"]);
        Assert.Equal("2023-06-01", seen[0].Headers["anthropic-version"]);
        Assert.False(seen[0].Headers.ContainsKey("authorization"));
        Assert.Equal(ApiClient.RoleSystem("editor", ""), seen[0].Body.GetProperty("system").GetString());
        Assert.Equal("/v1beta/models/test-model:generateContent?key=sk-secret-123", seen[1].Path);
        Assert.False(seen[1].Headers.ContainsKey("authorization"));
        Assert.Equal("u", seen[1].Body.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal(400, seen[1].Body.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
    }

    [Fact]
    public void RetriesOnceOnBusyServer()
    {
        var seen = new List<Seen>();
        using HttpServer server = Serve(seen, _ => seen.Count == 1 ? (503, "busy") : (200, """{"choices":[{"message":{"content":"ok"}}]}"""));
        Assert.Equal("ok", Client("openai", server.Port).Chat("s", "u"));
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void ErrorsAndLogNeverShowTheKey()
    {
        using var folder = new TempFolder();
        string log = Path.Combine(folder.Path, "logs", "ai-api.log");
        var seen = new List<Seen>();
        using HttpServer server = Serve(seen, _ => (400, """{"error":"bad key sk-secret-123 for route-secret"}"""));
        var ex = Assert.Throws<ApiRequestException>(() => Client("openai", server.Port, log).Chat("s", "u"));
        Assert.Single(seen);
        Assert.StartsWith("AI API 请求失败：HTTP 400：", ex.Message);
        Assert.DoesNotContain("sk-secret-123", ex.Message);
        Assert.DoesNotContain("route-secret", ex.Message);
        string written = File.ReadAllText(log);
        Assert.Contains("provider=deepseek role=editor model=test-model", written);
        Assert.DoesNotContain("sk-secret-123", written);
        Assert.DoesNotContain("route-secret", written);
    }

    [Fact]
    public void ContractRepairTurn()
    {
        var seen = new List<Seen>();
        string[] answers =
        [
            """{"delete_events":["U0001"],"delete_ranges":[],"reason":"越权"}""",
            """{"delete_events":["G0001"],"delete_ranges":[],"reason":"等待"}""",
        ];
        using HttpServer server = Serve(seen, _ => (200, JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answers[seen.Count - 1] } } } })));
        string user = "【前一批只读上下文｜不可删除：U0001】\nU0001\n【当前批可写事件｜只允许这些 ID：G0001】\nG0001";
        string answer = Client("openai", server.Port).Chat(ModelEditor.SysPlan, user, 1200, 0.3);
        Assert.Equal("""{"delete_events":["G0001"],"delete_ranges":[],"reason":"等待"}""", answer);
        Assert.Equal(2, seen.Count);
        Assert.Contains("本次API输出合同", seen[0].Body.GetProperty("messages")[0].GetProperty("content").GetString());
        JsonElement retry = seen[1].Body.GetProperty("messages");
        Assert.Equal(4, retry.GetArrayLength());
        Assert.Equal("assistant", retry[2].GetProperty("role").GetString());
        Assert.StartsWith("上一次输出不满足本次合同：删除结果包含未授权事件ID或自由秒数", retry[3].GetProperty("content").GetString());
        Assert.Equal(0.0, seen[1].Body.GetProperty("temperature").GetDouble());

        seen.Clear();
        answers = ["not json", "still not json"];
        var ex = Assert.Throws<ApiRequestException>(() => Client("openai", server.Port).Chat(ModelEditor.SysPlan, user, 1200, 0.3));
        Assert.Equal("AI API 两次未满足输出合同：必须输出单个合法JSON对象", ex.Message);
    }

    [Fact]
    public void RefusesWithoutModelOrWhenOff()
    {
        var off = new ApiClient(new ApiSettings(false, "local", "openai", "", "", "m", 120, new Dictionary<string, string>()));
        Assert.Equal("AI API 未启用", Assert.Throws<ApiRequestException>(() => off.Chat("s", "u")).Message);
        var empty = new ApiClient(new ApiSettings(true, "openai", "openai", "https://x.test/v1", "k", " ", 120, new Dictionary<string, string>()));
        Assert.Equal("AI API 模型名称为空", Assert.Throws<ApiRequestException>(() => empty.Chat("s", "u")).Message);
        Assert.DoesNotContain("secret-k", new ApiSettings(true, "openai", "openai", "", "secret-k", "m", 1, new Dictionary<string, string>()).ToString());
    }

    [Fact]
    public void UnpacksOnlySafeArchives()
    {
        using var folder = new TempFolder();
        string Zip(string name, params (string Entry, int Mode)[] entries)
        {
            string path = Path.Combine(folder.Path, name);
            using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var (entry, mode) in entries)
            {
                ZipArchiveEntry e = zip.CreateEntry(entry);
                e.ExternalAttributes = mode << 16;
                using var writer = new StreamWriter(e.Open());
                writer.Write("x");
            }
            return path;
        }
        string target = Path.Combine(folder.Path, "llama");
        using (ZipArchive good = ZipFile.OpenRead(Zip("good.zip", ("llama-server.exe", 0x81A4), ("lib/ggml.dll", 0), ("./a/../b.txt", 0))))
        {
            LlamaRuntime.SafeExtract(good, target);
        }
        Assert.True(File.Exists(Path.Combine(target, "llama-server.exe")));
        Assert.True(File.Exists(Path.Combine(target, "lib", "ggml.dll")));
        Assert.True(File.Exists(Path.Combine(target, "b.txt")));
        foreach (var (name, entry, mode) in new[] { ("up.zip", "../evil.txt", 0), ("abs.zip", "/evil.txt", 0), ("drive.zip", "C:/evil.txt", 0),
                     ("link.zip", "link", 0xA1FF), ("back.zip", "a\\..\\..\\evil.txt", 0) })
        {
            using ZipArchive bad = ZipFile.OpenRead(Zip(name, ("ok.txt", 0), (entry, mode)));
            Assert.Throws<InvalidDataException>(() => LlamaRuntime.SafeExtract(bad, Path.Combine(folder.Path, "out-" + name)));
            Assert.False(File.Exists(Path.Combine(folder.Path, "out-" + name, "ok.txt")), "检查不过时一个成员都不能解压");
        }
        Assert.Equal(".", LlamaRuntime.NormPath(""));
        Assert.Equal(".", LlamaRuntime.NormPath("a/.."));
        Assert.Equal("../b", LlamaRuntime.NormPath("a/../../b"));
        Assert.Equal("a/b", LlamaRuntime.NormPath("./a/./b/"));
        Assert.Equal("/x", LlamaRuntime.NormPath("/../x"));
        Assert.Equal("//a", LlamaRuntime.NormPath("//a"));
        Assert.Equal("/a", LlamaRuntime.NormPath("///a"));
        Assert.Equal(new[] { "llama-b12559-bin-win-cpu-x64.zip" }, LlamaRuntime.Needed(cuda: false).Select(a => a.Name));
        Assert.Equal(3, LlamaRuntime.Needed(cuda: true).Count);
    }

    [Fact]
    public void LocalServerUsesTheChosenTier()
    {
        using var home = new TempFolder();
        Directory.CreateDirectory(Path.Combine(home.Path, "conf"));
        string models = Path.Combine(home.Path, "models", "llm");
        Assert.Equal(Path.Combine(models, "Qwen3-8B-Q4_K_M.gguf"), LlamaServer.ModelPath(home.Path)); // llm_config.DEFAULTS: active_tier smart
        File.WriteAllText(Path.Combine(home.Path, "conf", "llm.json"), """{"active_tier":"smart","models":{"smart":"mine.gguf"}}""");
        Assert.Equal(Path.Combine(models, "mine.gguf"), LlamaServer.ModelPath(home.Path));
        Assert.Equal(Path.Combine(models, "Qwen3-14B-Q4_K_M.gguf"), LlamaServer.ModelPath(home.Path, "14B"));
        Assert.Equal(Path.Combine(models, "x.gguf"), LlamaServer.ModelPath(home.Path, "x"));
        Assert.Contains("llama.cpp", LlamaServer.Unavailable(home.Path));
        Directory.CreateDirectory(LlamaRuntime.Folder(home.Path));
        File.WriteAllText(LlamaRuntime.ServerExe(home.Path), "");
        Assert.Contains("mine.gguf", LlamaServer.Unavailable(home.Path));
        Directory.CreateDirectory(models);
        File.WriteAllText(Path.Combine(models, "mine.gguf"), "");
        Assert.Null(LlamaServer.Unavailable(home.Path));
        var server = new LlamaServer(home.Path, port: 18123, ctx: 4096, gpuLayers: 0, environment: _ => null);
        Assert.Equal(
            new[] { "-m", Path.Combine(models, "mine.gguf"), "-c", "4096", "-ngl", "0", "--host", "127.0.0.1", "--port", "18123", "--jinja" },
            server.Arguments());
        Assert.Equal("local-llm", server.ReviewedBy);
    }

    [Fact]
    public void FindsTheFirstVoice()
    {
        var audio = new float[16000 * 3];
        for (int i = 16000; i < audio.Length; i++)
        {
            audio[i] = 0.2f * MathF.Sin(i * 0.05f);
        }
        audio[4000] = 0.5f; // one loud click is not a voice
        Assert.Equal(11.0, ModelEditor.FirstVoiced(audio, 10.0), 6);
        Assert.Equal(10.0, ModelEditor.FirstVoiced(new float[100], 10.0));
        Assert.Equal(10.0, ModelEditor.FirstVoiced(new float[16000], 10.0));
    }
}
