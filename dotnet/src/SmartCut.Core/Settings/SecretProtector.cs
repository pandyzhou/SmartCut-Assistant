using System.Security.Cryptography;
using System.Text;

namespace SmartCut.Core.Settings;

/// <summary>
/// Keeps a secret (the API key) in a local file without writing it in plain text: Windows
/// DPAPI for the current user, so only this Windows account on this computer can read it back.
/// No credential vault is involved. llm_config.py reads the same field with ctypes.
/// </summary>
public static class SecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SmartCut.llm_api_key");

    public static bool Available => OperatingSystem.IsWindows();

    /// <summary>Base64 of the DPAPI blob; empty for an empty secret.</summary>
    public static string Protect(string secret)
    {
        if (secret.Length == 0)
        {
            return "";
        }
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("只有 Windows 能加密保存 API Key");
        }
        byte[] blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(blob);
    }

    /// <summary>The secret, or empty when the text is empty, damaged or was written by another account.</summary>
    public static string Unprotect(string protectedText)
    {
        if (string.IsNullOrWhiteSpace(protectedText) || !OperatingSystem.IsWindows())
        {
            return "";
        }
        try
        {
            byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(protectedText.Trim()), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return "";
        }
    }
}
