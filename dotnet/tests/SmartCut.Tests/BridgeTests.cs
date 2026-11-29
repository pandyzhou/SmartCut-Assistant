using System.Text;
using System.Text.Json;
using SmartCut.Bridge;
using SmartCut.Core;

namespace SmartCut.Tests;

/// <summary>test_sync_server_security.py, case for case, against the C# bridge.</summary>
public class BridgeSecurityTests
{
    [Fact]
    public void AllRoutesRequireSessionToken()
    {
        using var bridge = new TestBridge();
        WireResponse response = bridge.Send("GET", "/health");
        Assert.Equal(401, response.Status);
        Assert.False(response.Element().GetProperty("ok").GetBoolean());
        Assert.Null(response.Header("Access-Control-Allow-Origin"));

        response = bridge.Send("GET", "/health", token: "wrong-session-token-0123456789");
        Assert.Equal(401, response.Status);
        Assert.False(response.Element().GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void AuthenticatedNativeClientCanReadHealth()
    {
        using var bridge = new TestBridge();
        WireResponse response = bridge.Send("GET", "/health", token: bridge.Token);
        Assert.Equal(200, response.Status);
        Assert.True(response.Element().GetProperty("ok").GetBoolean());
        Assert.Equal("no-store", response.Header("Cache-Control"));
    }

    [Fact]
    public void WebOriginIsRejectedEvenWithValidToken()
    {
        using var bridge = new TestBridge();
        WireResponse response = bridge.Send("GET", "/health", token: bridge.Token, origin: "https://example.invalid");
        Assert.Equal(403, response.Status);
        Assert.False(response.Element().GetProperty("ok").GetBoolean());
        Assert.Null(response.Header("Access-Control-Allow-Origin"));
    }

    [Fact]
    public void CepNullOriginIsEchoedAfterAuthentication()
    {
        using var bridge = new TestBridge();
        WireResponse response = bridge.Send("GET", "/health", token: bridge.Token, origin: "null");
        Assert.Equal(200, response.Status);
        Assert.True(response.Element().GetProperty("ok").GetBoolean());
        Assert.Equal("null", response.Header("Access-Control-Allow-Origin"));
    }

    [Fact]
    public void PreflightAllowsOnlyCepOriginAndNamedHeaders()
    {
        using var bridge = new TestBridge();
        WireResponse response = bridge.Send("OPTIONS", "/health", origin: "null");
        Assert.Equal(204, response.Status);
        Assert.Equal("null", response.Header("Access-Control-Allow-Origin"));
        Assert.Contains(BridgeService.TokenHeader, response.Header("Access-Control-Allow-Headers"));
        Assert.DoesNotContain("*", response.Header("Access-Control-Allow-Headers"));

        response = bridge.Send("OPTIONS", "/health", origin: "https://example.invalid");
        Assert.Equal(403, response.Status);
        Assert.False(response.Element().GetProperty("ok").GetBoolean());
        Assert.Null(response.Header("Access-Control-Allow-Origin"));
    }

    [Fact]
    public void StateChangingGetIsRejected()
    {
        using var bridge = new TestBridge();
        WireResponse response = bridge.Send("GET", "/transcribe", token: bridge.Token);
        Assert.Equal(405, response.Status);
        Assert.False(response.Element().GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void SessionFileIsRandomAtomicAndOwnerScoped()
    {
        string folder = Directory.CreateTempSubdirectory("smartcut-session-").FullName;
        try
        {
            string path = Path.Combine(folder, "bridge-session.json");
            string first = BridgeSession.Write(17890, path: path);
            BridgeSessionInfo? loaded = BridgeSession.Load(path);
            Assert.Equal(first, loaded!.Token);
            Assert.Equal(17890, loaded.Port);
            Assert.True(first.Length >= 32);

            string second = BridgeSession.Write(17891, path: path);
            Assert.NotEqual(first, second);
            Assert.False(BridgeSession.Clear(first, path));
            Assert.True(File.Exists(path));
            Assert.True(BridgeSession.Clear(second, path));
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

/// <summary>The bridge's own endpoints: audio settings, sequence text, the smart-edit job.</summary>
public class BridgeEndpointTests
{
    [Fact]
    public void AudioSettingsRoundTripThroughSettingsFile()
    {
        using var bridge = new TestBridge();
        JsonElement defaults = bridge.Send("GET", "/audio-settings", token: bridge.Token).Element();
        Assert.Equal("", defaults.GetProperty("tracks").GetString());
        Assert.Equal(0.75, defaults.GetProperty("keep_ratio").GetDouble());
        Assert.Equal("medium", defaults.GetProperty("cut_level").GetString());

        WireResponse saved = bridge.Send("POST", "/audio-settings", token: bridge.Token,
            body: "{\"tracks\": \"3，2;2\", \"output_mode\": \"selected\", \"keep_ratio\": 60}");
        Assert.Equal(200, saved.Status);
        JsonElement state = saved.Element();
        Assert.Equal("2,3", state.GetProperty("tracks").GetString());
        Assert.Equal(0.6, state.GetProperty("keep_ratio").GetDouble());
        Assert.Equal(60, state.GetProperty("keep_percent").GetInt32());
        Assert.Equal("selected", state.GetProperty("output_mode").GetString());

        string file = File.ReadAllText(Path.Combine(bridge.Home, "conf", "settings.json"));
        Assert.Contains("\"autocut_tracks\": \"2,3\"", file);
        Assert.Contains("\r\n", file);
    }

    [Theory]
    [InlineData("{\"tracks\": \"x\"}", "音轨只能填写正整数，例如 2,3")]
    [InlineData("{\"tracks\": \"65\"}", "音轨编号必须在 1 到 64 之间")]
    [InlineData("{\"output_mode\": \"selected\"}", "只保留所选轨时，至少填写一条音轨")]
    [InlineData("{\"output_mode\": \"both\"}", "最终工程音轨模式无效")]
    [InlineData("{\"keep_ratio\": 5}", "剪辑保留比例必须是 15% 到 100%")]
    [InlineData("[1]", "音轨设置格式无效")]
    public void AudioSettingsRefuseBadInput(string body, string message)
    {
        using var bridge = new TestBridge();
        WireResponse response = bridge.Send("POST", "/audio-settings", token: bridge.Token, body: body);
        Assert.Equal(400, response.Status);
        Assert.Equal(message, response.Element().GetProperty("error").GetString());
    }

    [Fact]
    public void SequenceIsSavedLikePythonTextMode()
    {
        using var bridge = new TestBridge();
        const string text = "SEQ|seq|1|1|10\nV|1|0|5|0|5|a|C:\\a.mp4\nA|1|0|5|0|5|a|C:\\a.mp4\n";
        JsonElement saved = bridge.Send("POST", "/sequence", token: bridge.Token, body: text).Element();
        Assert.Equal(1, saved.GetProperty("video_clips").GetInt32());
        Assert.Equal(1, saved.GetProperty("audio_clips").GetInt32());
        Assert.Equal("SEQ|seq|1|1|10", saved.GetProperty("seq_head").GetString());
        Assert.Equal(text.Replace("\n", "\r\n"), File.ReadAllText(bridge.Host.Service.SequenceFile, Encoding.UTF8));

        WireResponse empty = bridge.Send("POST", "/sequence", token: bridge.Token, body: "   ");
        Assert.Equal(400, empty.Status);
        Assert.Equal("空数据", empty.Element().GetProperty("error").GetString());
    }

    [Fact]
    public void OversizedBodyIsRefusedBeforeReading()
    {
        using var bridge = new TestBridge();
        WireResponse response = BridgeClient.Send(bridge.Port, "POST", "/sequence", bridge.Token, contentLength: "99999999");
        Assert.Equal(413, response.Status);
        Assert.Equal("请求数据过大", response.Element().GetProperty("error").GetString());
    }

    [Fact]
    public void PythonRoutesGoToTheWorker()
    {
        using var bridge = new TestBridge();
        Assert.Equal("timeline", bridge.Send("GET", "/timeline", token: bridge.Token).Element().GetProperty("command").GetString());
        Assert.Equal("key", bridge.Send("POST", "/key", token: bridge.Token, body: "Ctrl+K").Element().GetProperty("command").GetString());
        Assert.Contains(bridge.Worker.Calls, call => call.Command == "key" && call.Input == "Ctrl+K");
    }

    [Fact]
    public void SmartEditHandsOverOnlyAnUnchangedTimeline()
    {
        var worker = new FakeWorker();
        worker.SmartEditScript.Add(new() { ["log"] = "分析素材" });
        worker.SmartEditScript.Add(new() { ["progress"] = new Dictionary<string, object?> { ["fraction"] = 0.5 } });
        worker.SmartEditScript.Add(new() { ["result"] = new Dictionary<string, object?> { ["count"] = 2L, ["expected_shorten"] = 2.125, ["task_id"] = "PR-x" } });
        using var bridge = new TestBridge(worker: worker);

        Assert.Equal("还没有 PR 序列数据，先读取当前序列",
            bridge.Send("POST", "/smart-edit/start", token: bridge.Token).Element().GetProperty("error").GetString());
        bridge.Send("POST", "/sequence", token: bridge.Token, body: "SEQ|s|1|0|10\nV|1|0|10|0|10|a|C:\\a.mp4\n");

        worker.Release.Reset();
        JsonElement started = bridge.Send("POST", "/smart-edit/start", token: bridge.Token).Element();
        Assert.Equal("running", started.GetProperty("status").GetString());
        Assert.Equal("完整智能剪辑正在运行，请等待",
            bridge.Send("POST", "/smart-edit/start", token: bridge.Token).Element().GetProperty("error").GetString());
        Assert.Equal("完整智能剪辑尚未生成可执行方案",
            bridge.Send("POST", "/smart-edit/result", token: bridge.Token).Element().GetProperty("error").GetString());
        worker.Release.Set();

        JsonElement status = default;
        for (int i = 0; i < 100; i++)
        {
            status = bridge.Send("GET", "/smart-edit/status", token: bridge.Token).Element();
            if (status.GetProperty("status").GetString() != "running")
            {
                break;
            }
            Thread.Sleep(50);
        }
        Assert.Equal("ready", status.GetProperty("status").GetString());
        Assert.Equal("导演定稿完成：2 个删除区间，预计缩短 2.12 秒", status.GetProperty("message").GetString());
        Assert.Equal(2, status.GetProperty("summary").GetProperty("count").GetInt32());
        Assert.Equal("分析素材", status.GetProperty("logs")[0].GetString());

        JsonElement claimed = bridge.Send("POST", "/smart-edit/result", token: bridge.Token).Element();
        Assert.True(claimed.GetProperty("ok").GetBoolean());
        Assert.Equal("PR-x", claimed.GetProperty("result").GetProperty("task_id").GetString());

        bridge.Send("POST", "/sequence", token: bridge.Token, body: "SEQ|s|1|0|8\nV|1|0|8|0|8|a|C:\\a.mp4\n");
        JsonElement stale = bridge.Send("POST", "/smart-edit/result", token: bridge.Token).Element();
        Assert.True(stale.GetProperty("stale").GetBoolean());
    }

    [Fact]
    public void PendingActionIsHandedOverOnce()
    {
        using var bridge = new TestBridge();
        bridge.Host.Service.QueueAction("ai_step");
        Assert.Equal("ai_step", bridge.Send("POST", "/pending", token: bridge.Token).Element().GetProperty("action").GetString());
        Assert.Equal(JsonValueKind.Null, bridge.Send("POST", "/pending", token: bridge.Token).Element().GetProperty("action").ValueKind);
    }

    [Fact]
    public void FormatFixedRoundsHalfToEvenLikePython()
    {
        Assert.Equal("2.12", Py.FormatFixed(2.125, 2));
        Assert.Equal("2.38", Py.FormatFixed(2.375, 2));
        Assert.Equal("75", Py.FormatFixed(75.0, 0));
    }
}
