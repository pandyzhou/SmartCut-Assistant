using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SmartCut.Core;

namespace SmartCut.Media;

/// <summary>
/// media_identity.py: a cheap, stable identity for a source file. Only three samples (start,
/// middle, end) are hashed, together with the size and the modification time, so checking a
/// multi-gigabyte recording never reads it whole. An OBS file replaced in place gets a new
/// identity even when its name stays the same.
/// </summary>
public static class MediaIdentity
{
    public const string Schema = "smartcut.media-identity";
    public const long SchemaVersion = 1;
    public const string FingerprintMode = "sampled-sha256-v1";
    public const int DefaultSampleBytes = 65536;

    private static readonly string[] Required =
    [
        "schema", "schema_version", "source_size", "source_mtime_ns",
        "source_fingerprint", "fingerprint_mode", "fingerprint_bytes",
    ];

    /// <summary>normalized_path: normcase(realpath(abspath(path))).</summary>
    public static string NormalizedPath(string path) => NtPath.NormCase(RealPath(path));

    /// <summary>
    /// ntpath.realpath on Windows: the final path the file system reports (links resolved,
    /// 8.3 short names expanded, on-disk spelling), without the \\?\ prefix. For a path that
    /// does not exist, the deepest existing folder is resolved and the rest appended.
    /// </summary>
    public static string RealPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows())
        {
            return full;
        }
        if (FinalPath(full) is { } final)
        {
            return StripPrefix(final);
        }
        string tail = "";
        string current = full;
        while (current.Length > 0)
        {
            if (FinalPath(current) is { } resolved)
            {
                resolved = StripPrefix(resolved);
                return tail.Length > 0 ? Path.Join(resolved, tail) : resolved;
            }
            string? parent = Path.GetDirectoryName(current);
            string name = Path.GetFileName(current);
            if (parent is null || name.Length == 0)
            {
                return current + tail;
            }
            tail = tail.Length > 0 ? Path.Join(name, tail) : name;
            current = parent;
        }
        return tail;
    }

    private static string StripPrefix(string final) =>
        final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + final[8..]
        : final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..]
        : final;

    private static string? FinalPath(string path)
    {
        const uint BackupSemantics = 0x02000000;
        using SafeFileHandle handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open,
            BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return null;
        }
        var buffer = new char[1024];
        while (true)
        {
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
            {
                return null;
            }
            if (length < buffer.Length)
            {
                return new string(buffer, 0, (int)length);
            }
            buffer = new char[length + 1];
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security, FileMode mode,
        uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] buffer, uint length, uint flags);

    /// <summary>The modification time in nanoseconds since 1970, as os.stat().st_mtime_ns gives it on Windows.</summary>
    public static long MtimeNs(string path) => (File.GetLastWriteTimeUtc(path).ToFileTimeUtc() - 116444736000000000L) * 100;

    /// <summary>sampled_sha256: the size, then each sample's offset, a NUL and the sample itself.</summary>
    public static string SampledSha256(string path, int sampleBytes = DefaultSampleBytes)
    {
        string source = NormalizedPath(path);
        sampleBytes = Math.Max(4096, sampleBytes);
        long size = new FileInfo(source).Length;
        long[] offsets = new[] { 0L, Math.Max(0, (size / 2) - (sampleBytes / 2)), Math.Max(0, size - sampleBytes) }
            .Distinct().Order().ToArray();
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData(Encoding.ASCII.GetBytes(size.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        using FileStream stream = new(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
        var buffer = new byte[sampleBytes];
        foreach (long offset in offsets)
        {
            stream.Seek(offset, SeekOrigin.Begin);
            int want = (int)Math.Min(sampleBytes, Math.Max(0, size - offset));
            int got = 0;
            while (got < want)
            {
                int read = stream.Read(buffer, got, want - got);
                if (read == 0)
                {
                    break;
                }
                got += read;
            }
            digest.AppendData(Encoding.ASCII.GetBytes(offset.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            digest.AppendData([0]);
            digest.AppendData(buffer, 0, got);
        }
        return Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>identity_key: sha256 of the canonical JSON of the identity (without its own key, plus an optional purpose).</summary>
    public static string IdentityKey(IDictionary<string, object?> identity, string? purpose = null)
    {
        var payload = new Dictionary<string, object?>(identity);
        payload.Remove("identity_key");
        if (!string.IsNullOrEmpty(purpose))
        {
            payload["purpose"] = purpose;
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PyJson.DumpsCanonical(payload)))).ToLowerInvariant();
    }

    /// <summary>source_identity: the identity stored next to everything derived from a source file.</summary>
    public static Dictionary<string, object?> SourceIdentity(string path, bool includePath = true, int sampleBytes = DefaultSampleBytes)
    {
        string source = NormalizedPath(path);
        sampleBytes = Math.Max(4096, sampleBytes);
        (long Size, long Mtime, string Fingerprint)? stable = null;
        for (int attempt = 0; attempt < 2 && stable is null; attempt++)
        {
            (long size, long mtime) before = (new FileInfo(source).Length, MtimeNs(source));
            string fingerprint = SampledSha256(source, sampleBytes);
            (long size, long mtime) after = (new FileInfo(source).Length, MtimeNs(source));
            if (before == after)
            {
                stable = (after.size, after.mtime, fingerprint);
            }
        }
        if (stable is not { } found)
        {
            throw new IOException("source changed while its identity was being sampled: " + source);
        }
        var identity = new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["schema_version"] = SchemaVersion,
            ["source_size"] = found.Size,
            ["source_mtime_ns"] = found.Mtime,
            ["source_fingerprint"] = found.Fingerprint,
            ["fingerprint_mode"] = FingerprintMode,
            ["fingerprint_bytes"] = (long)sampleBytes,
        };
        if (includePath)
        {
            identity["source_path"] = source;
        }
        identity["identity_key"] = IdentityKey(identity);
        return identity;
    }

    /// <summary>matches: every versioned field present on both sides and equal, and the same path when both have one.</summary>
    public static bool Matches(IDictionary<string, object?>? saved, IDictionary<string, object?>? current)
    {
        if (saved is null || current is null)
        {
            return false;
        }
        foreach (string key in Required)
        {
            if (!saved.TryGetValue(key, out object? left) || !current.TryGetValue(key, out object? right) || !PyEquals(left, right))
            {
                return false;
            }
        }
        saved.TryGetValue("source_path", out object? savedPath);
        current.TryGetValue("source_path", out object? currentPath);
        if ((savedPath is null) != (currentPath is null))
        {
            return false;
        }
        return savedPath is null || NormalizedPath(PyObj.Str(savedPath)) == NormalizedPath(PyObj.Str(currentPath));
    }

    /// <summary>Python ==: numbers compare by value whatever their type; everything else by equality.</summary>
    private static bool PyEquals(object? left, object? right)
    {
        if (left is long or int or double or bool && right is long or int or double or bool)
        {
            double a = left is bool lb ? (lb ? 1 : 0) : Convert.ToDouble(left, System.Globalization.CultureInfo.InvariantCulture);
            double b = right is bool rb ? (rb ? 1 : 0) : Convert.ToDouble(right, System.Globalization.CultureInfo.InvariantCulture);
            return left is long l1 && right is long l2 ? l1 == l2 : a == b;
        }
        return Equals(left, right);
    }
}
