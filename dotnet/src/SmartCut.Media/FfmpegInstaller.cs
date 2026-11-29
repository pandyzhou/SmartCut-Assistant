using System.IO.Compression;
using System.Security.Cryptography;

namespace SmartCut.Media;

/// <summary>A pinned FFmpeg download: the address, a name for the log, and the exact size and SHA-256.</summary>
public sealed record FfmpegSource(string Url, string Label, long Size, string Sha256);

/// <summary>
/// installer.ensure_ffmpeg: downloads the pinned BtbN build, refuses it unless both the byte
/// count and the SHA-256 match, and puts ffmpeg.exe and ffprobe.exe into SmartCut's bin folder.
/// Rolling "latest" addresses are never used: their contents change in place, so a new
/// computer could not be sure to get the build that was checked.
/// </summary>
public static class FfmpegInstaller
{
    /// <summary>The same list as installer.FFMPEG_SOURCES (a golden test keeps the two equal).</summary>
    public static readonly IReadOnlyList<FfmpegSource> Sources =
    [
        new(
            "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/"
            + "autobuild-2026-11-25-12-41/"
            + "ffmpeg-N-129288-gc81e35cf2b-win64-gpl.zip",
            "GitHub BtbN 固定构建",
            205524259,
            "ee17bc29170b6f1d6685985260900c57c92967aaaabaf6f2bc8c65b67d76b8c5"),
    ];

    private static readonly string[] Tools = ["ffmpeg.exe", "ffprobe.exe"];

    /// <summary>installer.ffmpeg_ok: both programs are in the folder and ffmpeg -version runs.</summary>
    public static bool IsReady(string binDir)
    {
        string exe = Path.Combine(binDir, "ffmpeg.exe");
        if (!File.Exists(exe) || !File.Exists(Path.Combine(binDir, "ffprobe.exe")))
        {
            return false;
        }
        try
        {
            return Ffmpeg.Run(exe, ["-version"], TimeSpan.FromSeconds(60)).ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Makes sure home\bin holds a working ffmpeg, trying each source in turn.
    /// True when ffmpeg is ready, already or after this call.
    /// </summary>
    public static async Task<bool> InstallAsync(string home, Action<string>? log = null, IProgress<(long Done, long Total)>? progress = null,
        IReadOnlyList<FfmpegSource>? sources = null, HttpClient? http = null, CancellationToken cancel = default)
    {
        log ??= _ => { };
        string binDir = Path.Combine(home, "bin");
        if (IsReady(binDir))
        {
            log("  已存在，跳过。");
            return true;
        }
        Directory.CreateDirectory(binDir);
        string zip = Path.Combine(binDir, "_ffmpeg_download.zip");
        HttpClient client = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            foreach (FfmpegSource source in sources ?? Sources)
            {
                try
                {
                    log($"  从 {source.Label} 下载（约 {source.Size / 1048576} MB）…");
                    await DownloadAsync(client, source.Url, zip, progress, cancel).ConfigureAwait(false);
                    if (!VerifiedDownload(zip, source.Size, source.Sha256))
                    {
                        throw new InvalidDataException("FFmpeg 大小或 SHA256 不匹配，拒绝解压");
                    }
                    log("  已通过固定 SHA256 校验。");
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException
                                           && !cancel.IsCancellationRequested)
                {
                    log($"  下载失败：{ex.Message}");
                    TryDelete(zip);
                    continue;
                }

                try
                {
                    log("  正在解压 …");
                    ExtractTools(zip, binDir);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    log($"  解压失败：{ex.Message}");
                    continue;
                }
                finally
                {
                    TryDelete(zip);
                }

                if (IsReady(binDir))
                {
                    log("  ffmpeg 就绪。");
                    return true;
                }
                log("  文件放下了但跑不起来，换下一个源。");
            }
        }
        finally
        {
            if (http is null)
            {
                client.Dispose();
            }
        }
        log("  [X] 所有源都失败。请重试，或从项目文档中记录的固定 BtbN 版本手动下载，把 ffmpeg.exe 和 ffprobe.exe 放到 bin\\ 目录。");
        return false;
    }

    /// <summary>installer._verified_download: the file has exactly the expected size and SHA-256.</summary>
    public static bool VerifiedDownload(string path, long expectedSize, string expectedSha256)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != expectedSize)
        {
            return false;
        }
        using FileStream stream = File.OpenRead(path);
        string actual = Convert.ToHexString(SHA256.HashData(stream));
        return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Copies ffmpeg.exe and ffprobe.exe (wherever they sit in the archive) into the folder.</summary>
    public static void ExtractTools(string zip, string binDir)
    {
        using ZipArchive archive = ZipFile.OpenRead(zip);
        var wanted = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            name = name[(name.LastIndexOf('/') + 1)..]; // ntpath.basename
            if (Tools.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                wanted[name.ToLowerInvariant()] = entry;
            }
        }
        if (!wanted.ContainsKey("ffmpeg.exe"))
        {
            throw new InvalidDataException("压缩包里没有 ffmpeg.exe");
        }
        foreach ((string name, ZipArchiveEntry entry) in wanted)
        {
            string target = Path.Combine(binDir, name);
            string part = target + ".part";
            entry.ExtractToFile(part, overwrite: true);
            File.Move(part, target, overwrite: true);
        }
    }

    private static async Task DownloadAsync(HttpClient client, string url, string path, IProgress<(long Done, long Total)>? progress,
        CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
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
            progress?.Report((done, total));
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
