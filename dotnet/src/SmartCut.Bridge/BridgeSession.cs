using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmartCut.Core;

namespace SmartCut.Bridge;

/// <summary>The session descriptor the panel reads before every request: a random token and the port.</summary>
public sealed record BridgeSessionInfo(long Schema, string Token, long Port, long Pid, long CreatedAt);

/// <summary>
/// %LOCALAPPDATA%\SmartCut\bridge-session.json, read, written and cleared as sync_server.py
/// does: a fresh unlogged token per start, written atomically, removed only by its owner.
/// </summary>
public static class BridgeSession
{
    public static string DefaultPath()
    {
        string? local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        string root = string.IsNullOrEmpty(local) ? Path.GetTempPath().TrimEnd('\\', '/') : local;
        return Path.Combine(root, "SmartCut", "bridge-session.json");
    }

    /// <summary>load_bridge_session: the descriptor, or null when missing, unreadable or invalid.</summary>
    public static BridgeSessionInfo? Load(string? path = null)
    {
        path ??= DefaultPath();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, new UTF8Encoding(false)));
            if (PyObj.FromJson(doc.RootElement) is not Dictionary<string, object?> data)
            {
                return null;
            }
            object? tokenValue = PyObj.Get(data, "token");
            string token = PyObj.Truthy(tokenValue) ? PyObj.Str(tokenValue) : "";
            if (!TryInt(PyObj.Get(data, "port"), 0, out long port) || token.Length < 32 || port < 1 || port > 65535)
            {
                return null;
            }
            if (!TryInt(PyObj.Get(data, "schema"), 1, out long schema)
                || !TryInt(PyObj.Get(data, "pid"), 0, out long pid)
                || !TryInt(PyObj.Get(data, "created_at"), 0, out long created))
            {
                return null;
            }
            return new BridgeSessionInfo(schema, token, port, pid, created);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Python's int(value or fallback); false where it raises.</summary>
    private static bool TryInt(object? value, long fallback, out long result)
    {
        result = fallback;
        if (!PyObj.Truthy(value))
        {
            return true;
        }
        switch (value)
        {
            case long l:
                result = l;
                return true;
            case bool b:
                result = b ? 1 : 0;
                return true;
            case double d when double.IsFinite(d):
                result = (long)Math.Truncate(d);
                return true;
            case string s:
                return Py.TryParseInt(s, out result);
            default:
                return false;
        }
    }

    /// <summary>secrets.token_urlsafe(32): 43 url-safe characters from 32 random bytes.</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>write_bridge_session: publishes the token (a new one unless given) and returns it.</summary>
    public static string Write(int port, string? token = null, string? path = null)
    {
        token ??= NewToken();
        if (token.Length < 32)
        {
            throw new ArgumentException("bridge session token is too short", nameof(token));
        }
        path ??= DefaultPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int pid = Environment.ProcessId;
        // Same key order and separators as Python's json.dump(..., ensure_ascii=True, separators=(",", ":")).
        string text = "{\"schema\":1,\"token\":" + PyJson.Dumps(token) + ",\"port\":" + port + ",\"pid\":" + pid
            + ",\"created_at\":" + created + "}\n";
        string temp = $"{path}.tmp.{pid}.{Environment.CurrentManagedThreadId}";
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
            }
        }
        return token;
    }

    /// <summary>clear_bridge_session: removes the descriptor only when it still holds this token.</summary>
    public static bool Clear(string? token, string? path = null)
    {
        path ??= DefaultPath();
        BridgeSessionInfo? current = Load(path);
        if (current is null || !SameToken(current.Token, token ?? ""))
        {
            return false;
        }
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>A constant-time comparison of two tokens.</summary>
    public static bool SameToken(string expected, string provided) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(provided));
}
