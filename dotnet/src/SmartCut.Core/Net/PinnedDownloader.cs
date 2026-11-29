using System.Security.Cryptography;

namespace SmartCut.Core.Net;

/// <summary>A file fetched by exact size and SHA-256 from one of several addresses (first that works wins).</summary>
public sealed record PinnedFile(string RelativePath, long Size, string Sha256, IReadOnlyList<string> Urls);

/// <summary>
/// Downloads pinned files: written to a .part file, kept only when both the byte count and
/// the SHA-256 match, then moved into place. A file already present and matching is kept.
/// </summary>
public static class PinnedDownloader
{
    /// <summary>The file exists with exactly this size and hash.</summary>
    public static bool Verified(string path, long size, string sha256)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != size)
        {
            return false;
        }
        using FileStream stream = File.OpenRead(path);
        return string.Equals(Convert.ToHexString(SHA256.HashData(stream)), sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Makes sure every file is under <paramref name="folder"/>; true when all are there and verified.</summary>
    public static async Task<bool> EnsureAsync(string folder, IEnumerable<PinnedFile> files, Action<string>? log = null,
        IProgress<(string File, long Done, long Total)>? progress = null, HttpClient? http = null, CancellationToken cancel = default)
    {
        log ??= _ => { };
        HttpClient client = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            foreach (PinnedFile file in files)
            {
                string target = Path.Combine(folder, file.RelativePath);
                if (Verified(target, file.Size, file.Sha256))
                {
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                bool ok = false;
                foreach (string url in file.Urls)
                {
                    string part = target + ".part";
                    try
                    {
                        log($"  下载 {file.RelativePath}（约 {Math.Max(1, file.Size / 1048576)} MB）：{new Uri(url).Host}");
                        await DownloadAsync(client, url, part, file.RelativePath, progress, cancel).ConfigureAwait(false);
                        if (!Verified(part, file.Size, file.Sha256))
                        {
                            throw new InvalidDataException($"{file.RelativePath} 大小或 SHA256 不匹配");
                        }
                        File.Move(part, target, overwrite: true);
                        ok = true;
                        break;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                                               or TaskCanceledException && !cancel.IsCancellationRequested)
                    {
                        log($"  下载失败：{ex.Message}");
                        TryDelete(part);
                    }
                }
                if (!ok)
                {
                    return false;
                }
            }
            return true;
        }
        finally
        {
            if (http is null)
            {
                client.Dispose();
            }
        }
    }

    private static async Task DownloadAsync(HttpClient client, string url, string path, string name,
        IProgress<(string File, long Done, long Total)>? progress, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromHours(2));
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? 0;
        await using Stream body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using FileStream file = File.Create(path);
        var buffer = new byte[1 << 20];
        long done = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
            done += read;
            progress?.Report((name, done, total));
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
