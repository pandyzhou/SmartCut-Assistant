using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Llm;

namespace SmartCut.Llm;

/// <summary>
/// ui.llm_bridge.LLM: one llama-server child process on a free local port, and chat requests to
/// it. A server left behind by a crashed run (its PID in logs\llama.pid) is stopped first; the
/// layers go to the GPU only when nvidia-smi works; the server's output goes to
/// logs\llama-server.log. Thinking is switched off (Qwen3 would otherwise spend the answer on it).
/// </summary>
public sealed class LlamaServer : IChatModel, IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    private readonly object _logLock = new();
    private Process? _process;
    private StreamWriter? _logWriter;

    /// <param name="home">The SmartCut folder (bin\llama\, models\llm\, logs\).</param>
    /// <param name="model">The GGUF file; default the tier chosen in conf\llm.json (llm_config.model_path), or LLM_MODEL.</param>
    public LlamaServer(string home, string? model = null, int? port = null, int? ctx = null, int gpuLayers = 99, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        Home = home;
        Exe = LlamaRuntime.ServerExe(home);
        Model = model ?? ModelPath(home, environment("LLM_MODEL"));
        Port = port ?? FreePort();
        Ctx = ctx ?? (int.TryParse(environment("LLM_CTX"), out int c) && c > 0 ? c : 8192);
        GpuLayers = gpuLayers;
        LogPath = Path.Combine(home, "logs", "llama-server.log");
        PidPath = Path.Combine(home, "logs", "llama.pid");
    }

    public string Home { get; }
    public string Exe { get; }
    public string Model { get; }
    public int Port { get; }
    public int Ctx { get; }
    public int GpuLayers { get; private set; }
    public string LogPath { get; }
    public string PidPath { get; }

    public string Describe => $"本地模型：{Path.GetFileName(Model)}（{(GpuLayers > 0 ? "显卡" : "CPU")}）";

    public string ReviewedBy => "local-llm";

    /// <summary>
    /// llm_config.model_path: the file of the active tier (llm.json models[tier], else the catalog's),
    /// even when missing, so the caller can say the chosen model is absent. LLM_MODEL=8B/14B or a
    /// file name overrides it, as in ui.llm_bridge.
    /// </summary>
    public static string ModelPath(string home, string? overrideName = null)
    {
        string folder = Path.Combine(home, "models", "llm");
        string name = (overrideName ?? "").Trim();
        if (name.Length > 0)
        {
            if (!name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            {
                name = name.ToLowerInvariant() switch
                {
                    "8b" => "Qwen3-8B-Q4_K_M.gguf",
                    "14b" => "Qwen3-14B-Q4_K_M.gguf",
                    _ => name + ".gguf",
                };
            }
            return Path.Combine(folder, name);
        }
        var cfg = LocalModelConfig.Load(home);
        string tier = LocalModelConfig.ValidTier(cfg.GetValueOrDefault("active_tier"));
        object? chosen = (cfg.GetValueOrDefault("models") as Dictionary<string, object?>)?.GetValueOrDefault(tier);
        string file = PyObj.Truthy(chosen) ? Py.Strip(PyObj.Str(chosen)) : "";
        if (file.Length == 0)
        {
            file = new LocalModels(home).Info(tier)?.File ?? "";
        }
        return file.Length > 0 ? Path.Combine(folder, file) : "";
    }

    /// <summary>Why the local model cannot run (runtime or model missing), or null when it can be started.</summary>
    public static string? Unavailable(string home)
    {
        if (!LlamaRuntime.Installed(home))
        {
            return "没有 llama.cpp 运行库（bin\\llama\\llama-server.exe）";
        }
        string model = ModelPath(home, Environment.GetEnvironmentVariable("LLM_MODEL"));
        if (model.Length == 0 || !File.Exists(model))
        {
            return "所选本地模型还没下载：" + (model.Length > 0 ? Path.GetFileName(model) : "（未知档位）");
        }
        return null;
    }

    public bool Running => _process is { HasExited: false };

    /// <summary>start: launches the server and waits until /health answers 200.</summary>
    public LlamaServer Start(TimeSpan? timeout = null, CancellationToken cancel = default)
    {
        if (Running)
        {
            return this;
        }
        KillStale();
        if (!File.Exists(Exe))
        {
            throw new InvalidOperationException("找不到 llama-server：" + Exe);
        }
        if (!File.Exists(Model))
        {
            throw new InvalidOperationException("找不到模型：" + Model);
        }
        if (GpuLayers > 0 && GpuInfo.Detect() is null)
        {
            GpuLayers = 0;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        _logWriter = new StreamWriter(new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        var info = new ProcessStartInfo(Exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(Exe)!,
        };
        foreach (string arg in Arguments())
        {
            info.ArgumentList.Add(arg);
        }
        _process = Process.Start(info) ?? throw new InvalidOperationException("llama-server 起不来");
        _process.OutputDataReceived += (_, e) => WriteLog(e.Data);
        _process.ErrorDataReceived += (_, e) => WriteLog(e.Data);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        try
        {
            File.WriteAllText(PidPath, _process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        var clock = Stopwatch.StartNew();
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(90);
        while (clock.Elapsed < limit)
        {
            cancel.ThrowIfCancellationRequested();
            if (_process.HasExited)
            {
                int code = _process.ExitCode;
                Stop();
                throw new InvalidOperationException($"llama-server 起不来（退出码 {code}），看日志：{LogPath}");
            }
            if (Healthy())
            {
                return this;
            }
            Thread.Sleep(500);
        }
        Stop();
        throw new InvalidOperationException($"llama-server 启动超时（{(int)limit.TotalSeconds}s）");
    }

    /// <summary>The command line: model, context, GPU layers, local address, and --jinja for the chat template.</summary>
    public List<string> Arguments() =>
    [
        "-m", Model, "-c", Ctx.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "-ngl", GpuLayers.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--host", "127.0.0.1", "--port", Port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--jinja",
    ];

    /// <summary>alive: the process runs and /health answers 200 (it answers 503 while loading).</summary>
    public bool Alive() => Running && Healthy();

    public string Chat(string system, string user, int maxTokens = 400, double temperature = 0.3, CancellationToken cancel = default)
    {
        if (!Running)
        {
            Start(cancel: cancel);
        }
        var payload = new Dictionary<string, object?>
        {
            ["messages"] = new List<object?>
            {
                new Dictionary<string, object?> { ["role"] = "system", ["content"] = system },
                new Dictionary<string, object?> { ["role"] = "user", ["content"] = user },
            },
            ["max_tokens"] = (long)maxTokens,
            ["temperature"] = temperature,
            ["stream"] = false,
            ["chat_template_kwargs"] = new Dictionary<string, object?> { ["enable_thinking"] = false },
        };
        byte[] body = Encoding.UTF8.GetBytes(PyJson.DumpsUnicode(payload));
        string? raw = null;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{Port}/v1/chat/completions")
                {
                    Content = new ByteArrayContent(body),
                };
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timer.CancelAfter(TimeSpan.FromSeconds(180));
                using HttpResponseMessage response = Http.Send(request, timer.Token);
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable && attempt == 1)
                {
                    Thread.Sleep(800);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                using var reader = new StreamReader(response.Content.ReadAsStream(timer.Token), Encoding.UTF8);
                raw = reader.ReadToEnd();
                break;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null && attempt == 1)
            {
                Thread.Sleep(800);
            }
        }
        if (raw is null)
        {
            return "";
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            JsonElement content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content");
            return content.ValueKind == JsonValueKind.String ? Py.Strip(content.GetString()!) : "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException)
        {
            return "";
        }
    }

    /// <summary>stop: the server and its child processes, then the PID file.</summary>
    public void Stop()
    {
        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(8000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            _process.Dispose();
            _process = null;
        }
        lock (_logLock)
        {
            _logWriter?.Dispose();
            _logWriter = null;
        }
        try
        {
            File.Delete(PidPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose() => Stop();

    /// <summary>_kill_stale: a llama-server whose PID the last run left in llama.pid.</summary>
    private void KillStale()
    {
        try
        {
            if (!File.Exists(PidPath) || !int.TryParse(File.ReadAllText(PidPath).Trim(), out int pid))
            {
                return;
            }
            using Process old = Process.GetProcessById(pid);
            if (old.ProcessName.Contains("llama-server", StringComparison.OrdinalIgnoreCase))
            {
                old.Kill(entireProcessTree: true);
                old.WaitForExit(8000);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
                                   or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private bool Healthy()
    {
        try
        {
            using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using HttpResponseMessage response = Http.Send(new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{Port}/health"), timer.Token);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return false;
        }
    }

    private void WriteLog(string? line)
    {
        if (line is null)
        {
            return;
        }
        lock (_logLock)
        {
            try
            {
                _logWriter?.WriteLine(line);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
