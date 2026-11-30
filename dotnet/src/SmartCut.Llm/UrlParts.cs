using System.Text;

namespace SmartCut.Llm;

/// <summary>
/// The parts of urllib.parse the gateway relies on: urlsplit / urlunsplit, hostname and port
/// (a <see cref="FormatException"/> where Python raises ValueError), quote, quote_plus,
/// parse_qsl and urlencode.
/// </summary>
internal sealed record UrlParts(string Scheme, string Netloc, string Path, string Query, string Fragment)
{
    private const string SchemeChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+-.";
    private const string AlwaysSafe = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_.-~";

    /// <summary>urlsplit.</summary>
    public static UrlParts Split(string url)
    {
        int start = 0;
        while (start < url.Length && url[start] <= ' ')
        {
            start++;
        }
        url = url[start..].Replace("\t", "").Replace("\r", "").Replace("\n", "");
        string scheme = "", netloc = "", query = "", fragment = "";
        int colon = url.IndexOf(':');
        if (colon > 0 && char.IsAsciiLetter(url[0]) && url[..colon].All(c => SchemeChars.Contains(c)))
        {
            scheme = url[..colon].ToLowerInvariant();
            url = url[(colon + 1)..];
        }
        if (url.StartsWith("//", StringComparison.Ordinal))
        {
            int delim = url.Length;
            foreach (char c in "/?#")
            {
                int at = url.IndexOf(c, 2);
                if (at >= 0)
                {
                    delim = Math.Min(delim, at);
                }
            }
            netloc = url[2..delim];
            url = url[delim..];
            if (netloc.Contains('[') != netloc.Contains(']'))
            {
                throw new FormatException("Invalid IPv6 URL");
            }
        }
        int hash = url.IndexOf('#');
        if (hash >= 0)
        {
            fragment = url[(hash + 1)..];
            url = url[..hash];
        }
        int question = url.IndexOf('?');
        if (question >= 0)
        {
            query = url[(question + 1)..];
            url = url[..question];
        }
        return new UrlParts(scheme, netloc, url, query, fragment);
    }

    private (string Host, string Port) HostInfo
    {
        get
        {
            int at = Netloc.LastIndexOf('@');
            string info = at >= 0 ? Netloc[(at + 1)..] : Netloc;
            int open = info.IndexOf('[');
            if (open >= 0)
            {
                string bracketed = info[(open + 1)..];
                int close = bracketed.IndexOf(']');
                string host = close >= 0 ? bracketed[..close] : bracketed;
                string rest = close >= 0 ? bracketed[(close + 1)..] : "";
                int c = rest.IndexOf(':');
                return (host, c >= 0 ? rest[(c + 1)..] : "");
            }
            int colon = info.IndexOf(':');
            return colon >= 0 ? (info[..colon], info[(colon + 1)..]) : (info, "");
        }
    }

    /// <summary>hostname: lower-cased, null when empty.</summary>
    public string? Hostname => HostInfo.Host is { Length: > 0 } host ? host.ToLowerInvariant() : null;

    /// <summary>port: null when absent; FormatException for a non-number or one outside 0–65535.</summary>
    public int? Port
    {
        get
        {
            string port = HostInfo.Port;
            if (port.Length == 0)
            {
                return null;
            }
            if (!port.All(char.IsAsciiDigit))
            {
                throw new FormatException($"Port could not be cast to integer value as '{port}'");
            }
            string digits = port.TrimStart('0');
            if (digits.Length > 5 || (digits.Length > 0 && int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) > 65535))
            {
                throw new FormatException("Port out of range 0-65535");
            }
            return digits.Length == 0 ? 0 : int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>urlunsplit.</summary>
    public string Unsplit()
    {
        string url = Path;
        if (Netloc.Length > 0)
        {
            if (url.Length > 0 && url[0] != '/')
            {
                url = "/" + url;
            }
            url = "//" + Netloc + url;
        }
        else if (url.StartsWith("//", StringComparison.Ordinal))
        {
            url = "//" + url;
        }
        if (Scheme.Length > 0)
        {
            url = Scheme + ":" + url;
        }
        if (Query.Length > 0)
        {
            url += "?" + Query;
        }
        if (Fragment.Length > 0)
        {
            url += "#" + Fragment;
        }
        return url;
    }

    /// <summary>quote(text, safe): UTF-8 bytes outside the unreserved set and <paramref name="safe"/> as %XX.</summary>
    public static string Quote(string text, string safe)
    {
        var sb = new StringBuilder();
        foreach (byte b in Encoding.UTF8.GetBytes(text))
        {
            char c = (char)b;
            if (b < 0x80 && (AlwaysSafe.Contains(c) || safe.Contains(c)))
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    /// <summary>quote_plus: as quote, with spaces as "+".</summary>
    public static string QuotePlus(string text, string safe) => Quote(text, safe + " ").Replace(' ', '+');

    /// <summary>parse_qsl (strict_parsing off; "&amp;" separates pairs).</summary>
    public static List<KeyValuePair<string, string>> ParseQsl(string query, bool keepBlank = true)
    {
        var result = new List<KeyValuePair<string, string>>();
        foreach (string pair in query.Split('&'))
        {
            if (pair.Length == 0)
            {
                continue;
            }
            int eq = pair.IndexOf('=');
            string name = eq >= 0 ? pair[..eq] : pair;
            string? value = eq >= 0 ? pair[(eq + 1)..] : null;
            if (value is null)
            {
                if (!keepBlank)
                {
                    continue;
                }
                value = "";
            }
            if (value.Length > 0 || keepBlank)
            {
                result.Add(new(UnquotePlus(name), UnquotePlus(value)));
            }
        }
        return result;
    }

    /// <summary>urlencode of pairs (quote_plus, nothing safe).</summary>
    public static string UrlEncode(IEnumerable<KeyValuePair<string, string>> pairs) =>
        string.Join("&", pairs.Select(p => QuotePlus(p.Key, "") + "=" + QuotePlus(p.Value, "")));

    private static string UnquotePlus(string text)
    {
        text = text.Replace('+', ' ');
        if (!text.Contains('%'))
        {
            return text;
        }
        var bytes = new List<byte>();
        var sb = new StringBuilder();
        void Flush()
        {
            if (bytes.Count > 0)
            {
                sb.Append(Encoding.UTF8.GetString(bytes.ToArray()));
                bytes.Clear();
            }
        }
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && i + 2 < text.Length && Uri.IsHexDigit(text[i + 1]) && Uri.IsHexDigit(text[i + 2]))
            {
                bytes.Add(Convert.ToByte(text.Substring(i + 1, 2), 16));
                i += 2;
                continue;
            }
            Flush();
            sb.Append(text[i]);
        }
        Flush();
        return sb.ToString();
    }
}
