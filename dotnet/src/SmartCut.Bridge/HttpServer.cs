using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SmartCut.Bridge;

/// <summary>One HTTP request: method, raw path (with any query), headers, and the body still to be read.</summary>
public sealed class BridgeRequest
{
    private readonly Stream _stream;
    private readonly byte[] _buffered;

    internal BridgeRequest(string method, string path, Dictionary<string, string> headers, Stream stream, byte[] buffered)
    {
        Method = method;
        Path = path;
        Headers = headers;
        _stream = stream;
        _buffered = buffered;
    }

    public string Method { get; }

    public string Path { get; }

    /// <summary>Headers by case-insensitive name; the first occurrence wins, as Python's email parser returns it.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    public string? Header(string name) => Headers.TryGetValue(name, out string? value) ? value : null;

    /// <summary>Reads exactly <paramref name="length"/> body bytes (fewer if the client stops sending).</summary>
    public byte[] ReadBody(int length)
    {
        var body = new byte[length];
        int filled = Math.Min(length, _buffered.Length);
        Array.Copy(_buffered, body, filled);
        while (filled < length)
        {
            int read = _stream.Read(body, filled, length - filled);
            if (read <= 0)
            {
                Array.Resize(ref body, filled);
                break;
            }
            filled += read;
        }
        return body;
    }

    /// <summary>A request built in memory, for tests and in-process callers.</summary>
    public static BridgeRequest Create(string method, string path, IDictionary<string, string>? headers = null, byte[]? body = null)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            map.TryAdd(name, value);
        }
        body ??= [];
        if (body.Length > 0 && !map.ContainsKey("Content-Length"))
        {
            map["Content-Length"] = body.Length.ToString(CultureInfo.InvariantCulture);
        }
        return new BridgeRequest(method, path, map, new MemoryStream(body), []);
    }
}

/// <summary>An HTTP response: status, headers in order, body.</summary>
public sealed record BridgeResponse(int Status, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Body);

/// <summary>
/// A small HTTP/1.0 server on 127.0.0.1, answering like Python's BaseHTTPRequestHandler:
/// one request per connection, connection closed after the response.
/// </summary>
public sealed class HttpServer : IDisposable
{
    private const int MaxHeadBytes = 1024 * 1024;
    private readonly TcpListener _listener;
    private readonly Func<BridgeRequest, BridgeResponse> _handler;
    private readonly CancellationTokenSource _stop = new();

    public HttpServer(int port, Func<BridgeRequest, BridgeResponse> handler)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Server.ExclusiveAddressUse = true;
        _handler = handler;
    }

    /// <summary>The port actually bound (useful when 0 asked the system for a free one).</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Binds the port and starts answering; throws SocketException when the port is taken.</summary>
    public void Start()
    {
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }
            _ = Task.Run(() => Serve(client));
        }
    }

    private void Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 60_000;
                client.SendTimeout = 60_000;
                NetworkStream stream = client.GetStream();
                BridgeResponse response = ReadRequest(stream, out BridgeRequest? request) ?? Handle(request!);
                Write(stream, response);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // The client went away; nothing to answer.
            }
        }
    }

    private BridgeResponse Handle(BridgeRequest request)
    {
        try
        {
            return _handler(request);
        }
        catch (Exception ex)
        {
            return Plain(500, "Internal Server Error", ex.Message);
        }
    }

    /// <summary>Parses the request head; returns an error response instead when it is malformed.</summary>
    private static BridgeResponse? ReadRequest(Stream stream, out BridgeRequest? request)
    {
        request = null;
        var head = new MemoryStream();
        var chunk = new byte[8192];
        int end = -1;
        int separator = 0;
        while (end < 0)
        {
            int read = stream.Read(chunk, 0, chunk.Length);
            if (read <= 0)
            {
                return Plain(400, "Bad Request", "Bad request syntax");
            }
            head.Write(chunk, 0, read);
            if (head.Length > MaxHeadBytes)
            {
                return Plain(431, "Request Header Fields Too Large", "Line too long");
            }
            (end, separator) = FindHeadEnd(head.GetBuffer(), (int)head.Length);
        }
        byte[] all = head.ToArray();
        string text = Encoding.Latin1.GetString(all, 0, end);
        byte[] buffered = all[(end + separator)..];
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        string[] words = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is not (2 or 3))
        {
            return Plain(400, "Bad Request", $"Bad request syntax ('{lines[0]}')");
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }
            headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim());
        }
        request = new BridgeRequest(words[0], words[1], headers, stream, buffered);
        return null;
    }

    private static (int End, int Separator) FindHeadEnd(byte[] buffer, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (buffer[i] != '\n')
            {
                continue;
            }
            if (i + 2 < length && buffer[i + 1] == '\r' && buffer[i + 2] == '\n' && i >= 1 && buffer[i - 1] == '\r')
            {
                return (i - 1, 4);
            }
            if (i + 1 < length && buffer[i + 1] == '\n')
            {
                return (i, 2);
            }
        }
        return (-1, 0);
    }

    private static void Write(Stream stream, BridgeResponse response)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.0 ").Append(response.Status).Append(' ').Append(Reason(response.Status)).Append("\r\n");
        sb.Append("Server: SmartCutBridge/0.1\r\n");
        sb.Append("Date: ").Append(DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture)).Append("\r\n");
        foreach (var (name, value) in response.Headers)
        {
            sb.Append(name).Append(": ").Append(value).Append("\r\n");
        }
        sb.Append("\r\n");
        byte[] head = Encoding.UTF8.GetBytes(sb.ToString());
        stream.Write(head, 0, head.Length);
        stream.Write(response.Body, 0, response.Body.Length);
        stream.Flush();
    }

    internal static string Reason(int status) => status switch
    {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        413 => "Request Entity Too Large",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        _ => "Unknown",
    };

    internal static BridgeResponse Plain(int status, string reason, string message)
    {
        byte[] body = Encoding.UTF8.GetBytes($"<html><body><h1>Error response</h1><p>Error code: {status}</p><p>Message: {WebUtility.HtmlEncode(message)}.</p></body></html>\n");
        return new BridgeResponse(status, new List<KeyValuePair<string, string>>
        {
            new("Content-Type", "text/html;charset=utf-8"),
            new("Connection", "close"),
            new("Content-Length", body.Length.ToString(CultureInfo.InvariantCulture)),
        }, body);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}
