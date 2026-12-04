using System.Globalization;
using System.Text;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Premiere;

namespace SmartCut.Bridge;

/// <summary>
/// The Premiere bridge's HTTP surface, answering exactly as sync_server.Handler does: every
/// route needs the session token; real web origins are refused, CEP's null/file/cep origins
/// are echoed; application errors are 200 with {"ok": false}. The panel's commands and the
/// smart edit itself run in the app through an <see cref="IBridgeWorker"/>.
/// </summary>
public sealed class BridgeService
{
    public const string TokenHeader = "X-SmartCut-Token";
    public const int MaxRequestBytes = 16 * 1024 * 1024;

    private static readonly HashSet<string> PostPaths =
    [
        "/sequence", "/probe", "/key", "/focus", "/smart-edit/start", "/audio-settings", "/pending",
        "/transcribe", "/step", "/plan", "/smart-edit/result",
    ];

    private static readonly HashSet<string> EmptyAllowed =
        ["/focus", "/smart-edit/start", "/pending", "/transcribe", "/step", "/plan", "/smart-edit/result"];

    private static readonly HashSet<string> PostOnly = ["/pending", "/transcribe", "/step", "/plan", "/smart-edit/result"];

    private readonly string _home;
    private readonly Func<int> _port;
    private readonly string _token;
    private readonly IBridgeWorker _worker;
    private readonly object _transcribeLock = new();
    private string? _pending;

    /// <param name="home">SmartCut's home folder (SMARTCUT_HOME).</param>
    /// <param name="port">The port /health reports.</param>
    /// <param name="token">The session token every request must carry.</param>
    /// <param name="worker">Runs the panel's commands and the smart edit.</param>
    public BridgeService(string home, Func<int> port, string token, IBridgeWorker worker)
    {
        _home = NtPath.AbsPath(home);
        _port = port;
        _token = token;
        _worker = worker;
        Job = new SmartEditJob(LoadSequence, worker, Log);
    }

    public BridgeService(string home, int port, string token, IBridgeWorker worker)
        : this(home, () => port, token, worker)
    {
    }

    public SmartEditJob Job { get; }

    /// <summary>Where the panel's last sequence text is kept (工作目录/pr_sequence.txt).</summary>
    public string SequenceFile => Path.Combine(_home, "工作目录", "pr_sequence.txt");

    public string ProbeFile => Path.Combine(_home, "工作目录", "pr_api_probe.txt");

    public string LogFile => Path.Combine(_home, "工作目录", "sync_server.log");

    /// <summary>Queues the panel action the F9 hotkey asks for; /pending hands it over once.</summary>
    public void QueueAction(string action)
    {
        _pending = action;
        Log("HOTKEY F9 → 已排入 AI 剪一步");
    }

    /// <summary>_log: one line with the local time in the bridge log, ignored when it can't be written.</summary>
    public void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
            File.AppendAllText(LogFile, $"{DateTime.Now:HH:mm:ss} {line}\r\n", new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>_allowed_origin: "" without an Origin, the origin itself for CEP pages, null for anything else.</summary>
    public static string? AllowedOrigin(string? value)
    {
        string origin = (value ?? "").Trim();
        if (origin.Length == 0)
        {
            return "";
        }
        string lowered = origin.ToLowerInvariant();
        if (lowered == "null" || lowered.StartsWith("file://", StringComparison.Ordinal) || lowered.StartsWith("cep://", StringComparison.Ordinal))
        {
            return origin;
        }
        return null;
    }

    public BridgeResponse Handle(BridgeRequest request)
    {
        string? origin = AllowedOrigin(request.Header("Origin"));
        return request.Method switch
        {
            "GET" => Get(request, origin),
            "POST" => Post(request, origin),
            "OPTIONS" => Options(origin),
            _ => HttpServer.Plain(501, "Not Implemented", $"Unsupported method ('{request.Method}')"),
        };
    }

    private static BridgeResponse Send(object? payload, string? origin, int status = 200)
    {
        byte[] body = Encoding.UTF8.GetBytes(PyJson.DumpsUnicode(payload));
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Content-Type", "application/json; charset=utf-8"),
            new("Content-Length", body.Length.ToString(CultureInfo.InvariantCulture)),
            new("Cache-Control", "no-store"),
            new("X-Content-Type-Options", "nosniff"),
        };
        if (!string.IsNullOrEmpty(origin))
        {
            headers.Add(new("Access-Control-Allow-Origin", origin));
            headers.Add(new("Vary", "Origin"));
        }
        return new BridgeResponse(status, headers, body);
    }

    private static Dictionary<string, object?> Error(string message) => new() { ["ok"] = false, ["error"] = message };

    private BridgeResponse? Refuse(BridgeRequest request, string? origin)
    {
        if (origin is null)
        {
            return Send(Error("不允许的请求来源"), null, 403);
        }
        if (_token.Length == 0 || !BridgeSession.SameToken(_token, request.Header(TokenHeader) ?? ""))
        {
            return Send(Error("Premiere 桥会话无效，请重启 SmartCut 和插件"), origin, 401);
        }
        return null;
    }

    private static string PathOf(BridgeRequest request) => (request.Path.Length == 0 ? "/" : request.Path).Split('?')[0];

    private BridgeResponse Get(BridgeRequest request, string? origin)
    {
        if (Refuse(request, origin) is { } refusal)
        {
            return refusal;
        }
        try
        {
            string path = PathOf(request);
            Log("GET " + path);
            switch (path)
            {
                case "/health":
                    return Send(new Dictionary<string, object?> { ["ok"] = true, ["app"] = "smartcut", ["port"] = (long)_port() }, origin);
                case "/audio-settings":
                    return Send(AudioSettings.Load(_home), origin);
                case "/timeline":
                    return Worker("timeline", "", origin);
                case "/view":
                    return Worker("view", "", origin);
                case "/smart-edit/status":
                    return Send(Job.Snapshot(), origin);
            }
            if (PostOnly.Contains(path))
            {
                return Send(Error("此操作只接受 POST"), origin, 405);
            }
            return Send(Error("not found"), origin, 404);
        }
        catch (Exception ex)
        {
            return Send(Error($"服务异常：{ex.Message}"), origin);
        }
    }

    private static BridgeResponse Options(string? origin)
    {
        if (origin is null)
        {
            return Send(Error("不允许的请求来源"), null, 403);
        }
        var headers = new List<KeyValuePair<string, string>>();
        if (origin.Length > 0)
        {
            headers.Add(new("Access-Control-Allow-Origin", origin));
            headers.Add(new("Vary", "Origin"));
        }
        headers.Add(new("Access-Control-Allow-Methods", "GET, POST, OPTIONS"));
        headers.Add(new("Access-Control-Allow-Headers", "Content-Type, " + TokenHeader));
        headers.Add(new("Access-Control-Max-Age", "600"));
        return new BridgeResponse(204, headers, []);
    }

    private BridgeResponse Post(BridgeRequest request, string? origin)
    {
        if (Refuse(request, origin) is { } refusal)
        {
            return refusal;
        }
        string path = PathOf(request);
        if (!PostPaths.Contains(path))
        {
            return Send(Error("not found"), origin, 404);
        }
        long length = long.TryParse(request.Header("Content-Length"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) ? parsed : 0;
        if (length < 0 || length > MaxRequestBytes)
        {
            return Send(Error("请求数据过大"), origin, 413);
        }
        string raw = length > 0 ? Encoding.UTF8.GetString(request.ReadBody((int)length)) : "";
        if (Py.Strip(raw).Length == 0 && !EmptyAllowed.Contains(path))
        {
            return Send(Error("空数据"), origin, 400);
        }
        switch (path)
        {
            case "/pending":
            {
                string? action = Interlocked.Exchange(ref _pending, null);
                return Send(new Dictionary<string, object?> { ["ok"] = true, ["action"] = action }, origin);
            }
            case "/transcribe":
                lock (_transcribeLock)
                {
                    return Worker("transcribe", raw, origin);
                }
            case "/step":
                return Worker("step", raw, origin);
            case "/plan":
                return Worker("plan", raw, origin);
            case "/smart-edit/result":
                return Send(Job.Claim(), origin);
            case "/audio-settings":
                return SaveAudioSettings(raw, origin);
            case "/smart-edit/start":
                return Send(Job.Start(), origin);
            case "/key":
                return Worker("key", raw, origin);
            case "/focus":
                return Worker("focus", raw, origin);
        }
        return SaveText(path, raw, origin);
    }

    private BridgeResponse SaveAudioSettings(string raw, string? origin)
    {
        Dictionary<string, object?> saved;
        try
        {
            object? payload;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(raw);
                payload = PyObj.FromJson(doc.RootElement);
            }
            catch (JsonException ex)
            {
                throw new BridgeInputException(ex.Message);
            }
            saved = AudioSettings.Save(_home, payload);
        }
        catch (Exception ex) when (ex is BridgeInputException or IOException or UnauthorizedAccessException)
        {
            return Send(Error(ex.Message), origin, 400);
        }
        string tracks = PyObj.Truthy(PyObj.Get(saved, "tracks")) ? PyObj.Str(PyObj.Get(saved, "tracks")) : "自动";
        Log($"EDIT_SETTINGS keep={Py.FormatFixed((PyObj.Float(PyObj.Get(saved, "keep_ratio")) ?? 0.0) * 100.0, 0)}% "
            + $"strategy={PyObj.Str(PyObj.Get(saved, "cut_level"))} tracks={tracks} output={PyObj.Str(PyObj.Get(saved, "output_mode"))}");
        return Send(saved, origin);
    }

    /// <summary>/sequence and /probe: the text is kept as Python's text mode writes it on Windows (LF becomes CRLF).</summary>
    private BridgeResponse SaveText(string path, string raw, string? origin)
    {
        string target = path == "/sequence" ? SequenceFile : ProbeFile;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, raw.Replace("\n", "\r\n"), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Send(Error(ex.Message), origin, 500);
        }
        if (path == "/probe")
        {
            Log($"PROBE 已收到 {PyText.Length(raw)} 字节");
            return Send(new Dictionary<string, object?> { ["ok"] = true, ["saved"] = target, ["bytes"] = (long)PyText.Length(raw) }, origin);
        }
        List<string> lines = Py.SplitLines(raw);
        return Send(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["video_clips"] = (long)lines.Count(l => l.StartsWith("V|", StringComparison.Ordinal)),
            ["audio_clips"] = (long)lines.Count(l => l.StartsWith("A|", StringComparison.Ordinal)),
            ["seq_head"] = lines.Count > 0 ? lines[0] : "",
            ["saved"] = SequenceFile,
        }, origin);
    }

    private BridgeResponse Worker(string command, string input, string? origin)
    {
        var (status, payload) = _worker.Run(command, input);
        return Send(payload, origin, status);
    }

    /// <summary>load_sequence: the panel's last sequence, or null when there is none.</summary>
    public PrSequence? LoadSequence()
    {
        try
        {
            if (!File.Exists(SequenceFile))
            {
                return null;
            }
            return SequenceText.Parse(Encoding.UTF8.GetString(File.ReadAllBytes(SequenceFile)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
