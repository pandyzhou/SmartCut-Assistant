using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SmartCut.Bridge;

namespace SmartCut.Tests;

/// <summary>An HTTP response read off the wire.</summary>
internal sealed record WireResponse(int Status, Dictionary<string, string> Headers, string Body)
{
    public string? Header(string name) => Headers.TryGetValue(name, out string? value) ? value : null;

    /// <summary>The body parsed as Python's json.loads(raw or "{}").</summary>
    public object? Json()
    {
        using JsonDocument doc = JsonDocument.Parse(Body.Length == 0 ? "{}" : Body);
        return GoldenData.ToObject(doc.RootElement);
    }

    public JsonElement Element()
    {
        using JsonDocument doc = JsonDocument.Parse(Body.Length == 0 ? "{}" : Body);
        return doc.RootElement.Clone();
    }
}

/// <summary>Sends exact HTTP/1.0 requests over a socket, so both bridges see the same bytes.</summary>
internal static class BridgeClient
{
    public static WireResponse Send(int port, string method, string path, string? token = null, string? origin = null,
        string? body = null, string? contentLength = null)
    {
        byte[] payload = body is null ? [] : Encoding.UTF8.GetBytes(body);
        var head = new StringBuilder();
        head.Append(method).Append(' ').Append(path).Append(" HTTP/1.0\r\n");
        head.Append("Host: 127.0.0.1:").Append(port).Append("\r\n");
        if (token is not null)
        {
            head.Append(BridgeService.TokenHeader).Append(": ").Append(token).Append("\r\n");
        }
        if (origin is not null)
        {
            head.Append("Origin: ").Append(origin).Append("\r\n");
        }
        if (contentLength is not null)
        {
            head.Append("Content-Length: ").Append(contentLength).Append("\r\n");
        }
        else if (body is not null)
        {
            head.Append("Content-Type: text/plain; charset=utf-8\r\n");
            head.Append("Content-Length: ").Append(payload.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }
        head.Append("\r\n");

        using var client = new TcpClient();
        client.ReceiveTimeout = 30_000;
        client.SendTimeout = 30_000;
        client.Connect("127.0.0.1", port);
        using NetworkStream stream = client.GetStream();
        byte[] headBytes = Encoding.Latin1.GetBytes(head.ToString());
        stream.Write(headBytes);
        stream.Write(payload);
        stream.Flush();
        client.Client.Shutdown(SocketShutdown.Send);

        using var all = new MemoryStream();
        stream.CopyTo(all);
        byte[] bytes = all.ToArray();
        int split = IndexOf(bytes, "\r\n\r\n"u8.ToArray());
        string headText = Encoding.Latin1.GetString(bytes, 0, split < 0 ? bytes.Length : split);
        string bodyText = split < 0 ? "" : Encoding.UTF8.GetString(bytes, split + 4, bytes.Length - split - 4);
        string[] lines = headText.Split("\r\n");
        int status = int.Parse(lines[0].Split(' ')[1], CultureInfo.InvariantCulture);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim());
            }
        }
        return new WireResponse(status, headers, bodyText);
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
            {
                return i;
            }
        }
        return -1;
    }
}

/// <summary>A worker that never starts Python: commands answer from a table, the smart edit plays a script.</summary>
internal sealed class FakeWorker : IPythonWorker
{
    public List<Dictionary<string, object?>> SmartEditScript { get; } = [];

    public ManualResetEventSlim Release { get; } = new(true);

    public List<(string Command, string Input)> Calls { get; } = [];

    public (int Status, object? Payload) Run(string command, string input = "")
    {
        lock (Calls)
        {
            Calls.Add((command, input));
        }
        return (200, new Dictionary<string, object?> { ["ok"] = true, ["command"] = command });
    }

    public void RunSmartEdit(Action<Dictionary<string, object?>> onMessage)
    {
        Release.Wait();
        foreach (Dictionary<string, object?> message in SmartEditScript)
        {
            onMessage(message);
        }
    }
}

/// <summary>A bridge on a free port in a throwaway home, with its own session file.</summary>
internal sealed class TestBridge : IDisposable
{
    public TestBridge(string token = "test-session-token-0123456789abcdef", FakeWorker? worker = null)
    {
        Root = Directory.CreateTempSubdirectory("smartcut-bridge-").FullName;
        Home = Path.Combine(Root, "home");
        Directory.CreateDirectory(Home);
        Worker = worker ?? new FakeWorker();
        Token = token;
        Host = BridgeHost.Start(new BridgeOptions(Home, 0, SessionPath: Path.Combine(Root, "bridge-session.json"), Token: token, Worker: Worker));
    }

    public string Root { get; }

    public string Home { get; }

    public string Token { get; }

    public FakeWorker Worker { get; }

    public BridgeHost Host { get; }

    public int Port => Host.Port;

    public WireResponse Send(string method, string path, string? token = null, string? origin = null, string? body = null) =>
        BridgeClient.Send(Port, method, path, token, origin, body);

    public void Dispose()
    {
        Host.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
