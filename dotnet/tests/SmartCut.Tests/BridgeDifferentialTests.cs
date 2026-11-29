using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SmartCut.Core;

namespace SmartCut.Tests;

/// <summary>
/// The C# bridge against the real sync_server.py: both start from an empty home, receive the
/// same requests, and must answer with the same status, headers and JSON, and leave the same
/// files behind. Runs where SMARTCUT_PYTHON and SMARTCUT_REPO are set (CI sets them).
/// </summary>
public class BridgeDifferentialTests
{
    private static readonly string[] ComparedHeaders =
    [
        "Content-Type", "Cache-Control", "X-Content-Type-Options", "Access-Control-Allow-Origin", "Vary",
        "Access-Control-Allow-Methods", "Access-Control-Allow-Headers", "Access-Control-Max-Age",
    ];

    private sealed record Step(string Method, string Path, bool Auth = true, string? Origin = null, string? Body = null, string? Token = null);

    private static readonly Step[] Steps =
    [
        new("GET", "/health", Auth: false),
        new("GET", "/health", Auth: false, Token: "wrong-session-token-0123456789"),
        new("GET", "/health"),
        new("GET", "/health", Origin: "https://example.invalid"),
        new("GET", "/health", Origin: "null"),
        new("GET", "/health", Origin: "file://C:/panel/index.html"),
        new("OPTIONS", "/health", Auth: false, Origin: "null"),
        new("OPTIONS", "/health", Auth: false, Origin: "https://example.invalid"),
        new("OPTIONS", "/health", Auth: false),
        new("GET", "/transcribe"),
        new("GET", "/smart-edit/result"),
        new("GET", "/nope"),
        new("POST", "/nope", Body: "x"),
        new("GET", "/audio-settings"),
        new("POST", "/audio-settings", Body: "{\"tracks\": \"3，2;2\", \"output_mode\": \"selected\", \"keep_ratio\": 60}"),
        new("GET", "/audio-settings"),
        new("POST", "/audio-settings", Body: "{\"tracks\": \"x\"}"),
        new("POST", "/audio-settings", Body: "{\"tracks\": \"65\"}"),
        new("POST", "/audio-settings", Body: "{\"output_mode\": \"selected\"}"),
        new("POST", "/audio-settings", Body: "{\"output_mode\": \"BOTH\"}"),
        new("POST", "/audio-settings", Body: "{\"keep_ratio\": 5}"),
        new("POST", "/audio-settings", Body: "{\"keep_ratio\": \"abc\"}"),
        new("POST", "/audio-settings", Body: "[1]"),
        new("POST", "/audio-settings", Body: "{\"cut_level\": \"HEAVY\", \"tracks\": [1, 2]}"),
        new("POST", "/audio-settings", Body: "{\"keep_ratio\": 0.9, \"output_mode\": \"all\"}"),
        new("GET", "/audio-settings"),
        new("POST", "/sequence", Body: "   "),
        new("POST", "/sequence", Body: "SEQ|序列 01|2|2|20\nPROJECT|C:\\工程\\a.prproj\nTRACK|A|1|0\nV|1|0|10|0|10|a|C:\\a.mp4\r\nA|1|0|10|0|10|a|C:\\a.mp4\nV|1|10|20|12|22|a|C:\\a.mp4\n"),
        new("POST", "/probe", Body: "app.version=26.0\n探针 😀"),
        new("GET", "/smart-edit/status"),
        new("POST", "/smart-edit/result"),
        new("POST", "/pending"),
        new("POST", "/pending", Body: "x"),
        new("PUT", "/health"),
    ];

    [Fact]
    public void AnswersLikeSyncServer()
    {
        string? python = Environment.GetEnvironmentVariable("SMARTCUT_PYTHON");
        string? repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO");
        if (string.IsNullOrEmpty(python) || string.IsNullOrEmpty(repo))
        {
            // Needs the Python checkout; in CI a missing setting must fail, not skip silently.
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_PYTHON 和 SMARTCUT_REPO");
            return;
        }
        string root = Directory.CreateTempSubdirectory("smartcut-diff-").FullName;
        Process? server = null;
        try
        {
            string pyHome = Path.Combine(root, "py-home");
            string pyLocal = Path.Combine(root, "py-local");
            Directory.CreateDirectory(pyHome);
            Directory.CreateDirectory(pyLocal);
            int pyPort = FreePort();
            server = StartPython(python, repo, pyHome, pyLocal, pyPort);
            string pyToken = WaitForSession(Path.Combine(pyLocal, "SmartCut", "bridge-session.json"), server);

            using var bridge = new TestBridge(token: "csharp-session-token-0123456789abcdef");
            var failures = new List<string>();
            foreach (Step step in Steps)
            {
                WireResponse want = BridgeClient.Send(pyPort, step.Method, step.Path, step.Auth ? pyToken : step.Token, step.Origin, step.Body);
                WireResponse got = BridgeClient.Send(bridge.Port, step.Method, step.Path, step.Auth ? bridge.Token : step.Token, step.Origin, step.Body);
                string label = $"{step.Method} {step.Path} {step.Body ?? ""} (origin {step.Origin ?? "-"})";
                if (want.Status != got.Status)
                {
                    failures.Add($"{label}：状态码 Python {want.Status} / C# {got.Status}");
                    continue;
                }
                if (step.Method == "PUT")
                {
                    continue; // Both refuse with an HTML error page; only the status matters.
                }
                foreach (string header in ComparedHeaders)
                {
                    if (want.Header(header) != got.Header(header))
                    {
                        failures.Add($"{label}：响应头 {header} Python {want.Header(header) ?? "-"} / C# {got.Header(header) ?? "-"}");
                    }
                }
                string wantJson = Normalise(PyJson.Dumps(want.Json()), pyHome, pyPort);
                string gotJson = Normalise(PyJson.Dumps(got.Json()), bridge.Home, bridge.Port);
                if (wantJson != gotJson)
                {
                    failures.Add($"{label}：{GoldenData.FirstDifference(wantJson, gotJson)}");
                }
            }
            foreach (string file in new[] { Path.Combine("conf", "settings.json"), Path.Combine("工作目录", "pr_sequence.txt"), Path.Combine("工作目录", "pr_api_probe.txt") })
            {
                byte[] wantBytes = File.ReadAllBytes(Path.Combine(pyHome, file));
                byte[] gotBytes = File.ReadAllBytes(Path.Combine(bridge.Home, file));
                if (!wantBytes.AsSpan().SequenceEqual(gotBytes))
                {
                    failures.Add($"{file} 内容不同：{GoldenData.FirstDifference(Encoding.UTF8.GetString(wantBytes), Encoding.UTF8.GetString(gotBytes))}");
                }
            }
            Assert.True(failures.Count == 0, $"{failures.Count} 处和 sync_server.py 不一致：\n" + string.Join("\n", failures));
        }
        finally
        {
            if (server is { HasExited: false })
            {
                server.Kill(entireProcessTree: true);
                server.WaitForExit(5000);
            }
            server?.Dispose();
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Home paths and ports differ between the two bridges; everything else must match.</summary>
    private static string Normalise(string json, string home, int port) =>
        json.Replace(PyJson.Dumps(home)[1..^1], "<HOME>", StringComparison.Ordinal)
            .Replace($"\"port\":{port}", "\"port\":\"<PORT>\"", StringComparison.Ordinal);

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Process StartPython(string python, string repo, string home, string local, int port)
    {
        var info = new ProcessStartInfo(python)
        {
            WorkingDirectory = repo,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("-u");
        info.ArgumentList.Add(Path.Combine(repo, "sync_server.py"));
        info.Environment["SMARTCUT_HOME"] = home;
        info.Environment["SMARTCUT_BRIDGE_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        info.Environment["LOCALAPPDATA"] = local;
        info.Environment["PYTHONUTF8"] = "1";
        var process = Process.Start(info)!;
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static string WaitForSession(string path, Process server)
    {
        for (int i = 0; i < 300; i++)
        {
            if (server.HasExited)
            {
                throw new InvalidOperationException($"sync_server.py 提前退出（退出码 {server.ExitCode}）");
            }
            if (SmartCut.Bridge.BridgeSession.Load(path) is { } session)
            {
                return session.Token;
            }
            Thread.Sleep(100);
        }
        throw new TimeoutException("sync_server.py 没有在 30 秒内写出会话文件");
    }
}
