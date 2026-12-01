using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SmartCut.Bridge;
using SmartCut.Media;

namespace SmartCut.Tests;

/// <summary>The pinned FFmpeg download: verification, extraction, and a full install from a local copy.</summary>
public class FfmpegInstallerTests
{
    [Fact]
    public void VerifiedDownloadNeedsExactSizeAndHash()
    {
        using var folder = new TempFolder();
        string file = Path.Combine(folder.Path, "a.zip");
        byte[] bytes = Encoding.UTF8.GetBytes("pinned ffmpeg build");
        File.WriteAllBytes(file, bytes);
        string sha = Convert.ToHexString(SHA256.HashData(bytes));

        Assert.True(FfmpegInstaller.VerifiedDownload(file, bytes.Length, sha.ToLowerInvariant()));
        Assert.True(FfmpegInstaller.VerifiedDownload(file, bytes.Length, sha));
        Assert.False(FfmpegInstaller.VerifiedDownload(file, bytes.Length + 1, sha));
        Assert.False(FfmpegInstaller.VerifiedDownload(file, bytes.Length, new string('0', 64)));
        Assert.False(FfmpegInstaller.VerifiedDownload(Path.Combine(folder.Path, "missing.zip"), bytes.Length, sha));
    }

    [Fact]
    public void ExtractToolsTakesBothProgramsFromAnyFolder()
    {
        using var folder = new TempFolder();
        string zip = MakeZip(folder.Path, ("ffmpeg-N/bin/ffmpeg.exe", "ff"), ("ffmpeg-N/bin/ffprobe.exe", "probe"),
            ("ffmpeg-N/bin/ffplay.exe", "play"), ("ffmpeg-N/doc/readme.txt", "doc"));
        string bin = Directory.CreateDirectory(Path.Combine(folder.Path, "bin")).FullName;

        FfmpegInstaller.ExtractTools(zip, bin);

        Assert.Equal("ff", File.ReadAllText(Path.Combine(bin, "ffmpeg.exe")));
        Assert.Equal("probe", File.ReadAllText(Path.Combine(bin, "ffprobe.exe")));
        Assert.Equal(new[] { "ffmpeg.exe", "ffprobe.exe" }, Directory.GetFiles(bin).Select(f => Path.GetFileName(f)).Order().ToArray());

        string empty = MakeZip(folder.Path, ("x/ffprobe.exe", "probe"));
        Assert.Throws<InvalidDataException>(() => FfmpegInstaller.ExtractTools(empty, bin));
    }

    [Fact]
    public async Task TamperedDownloadIsNeverUnpacked()
    {
        using var folder = new TempFolder();
        string zip = MakeZip(folder.Path, ("bin/ffmpeg.exe", "ff"), ("bin/ffprobe.exe", "probe"));
        byte[] bytes = File.ReadAllBytes(zip);
        using HttpServer server = Serve(bytes);
        string home = Directory.CreateDirectory(Path.Combine(folder.Path, "home")).FullName;
        var log = new List<string>();

        bool ok = await FfmpegInstaller.InstallAsync(home, log.Add,
            sources: [new FfmpegSource($"http://127.0.0.1:{server.Port}/ffmpeg.zip", "本地", bytes.Length, new string('a', 64))]);

        Assert.False(ok);
        Assert.False(File.Exists(Path.Combine(home, "bin", "ffmpeg.exe")));
        Assert.False(File.Exists(Path.Combine(home, "bin", "_ffmpeg_download.zip")));
        Assert.Contains(log, line => line.Contains("SHA256 不匹配", StringComparison.Ordinal));
    }

    /// <summary>CI downloads the build tools\ci\ffmpeg-pin.json names; it must be the one the app installs.</summary>
    [Fact]
    public void CiUsesTheBuildTheAppInstalls()
    {
        string? repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO");
        if (string.IsNullOrEmpty(repo))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_REPO");
            return;
        }
        using var pin = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repo, "tools", "ci", "ffmpeg-pin.json")));
        FfmpegSource app = FfmpegInstaller.Sources[0];
        Assert.Equal(app.Url, pin.RootElement.GetProperty("url").GetString());
        Assert.Equal(app.Size, pin.RootElement.GetProperty("size").GetInt64());
        Assert.Equal(app.Sha256, pin.RootElement.GetProperty("sha256").GetString());
    }

    /// <summary>The whole install against the pinned build, served from the copy CI already downloaded.</summary>
    [Fact]
    public async Task InstallsThePinnedBuild()
    {
        string? zip = Environment.GetEnvironmentVariable("SMARTCUT_FFMPEG_ZIP");
        if (string.IsNullOrEmpty(zip))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_FFMPEG_ZIP");
            return;
        }
        FfmpegSource pinned = FfmpegInstaller.Sources[0];
        using var folder = new TempFolder();
        using HttpServer server = Serve(File.ReadAllBytes(zip));
        string home = Directory.CreateDirectory(Path.Combine(folder.Path, "home")).FullName;
        var log = new List<string>();

        bool ok = await FfmpegInstaller.InstallAsync(home, log.Add,
            sources: [new FfmpegSource($"http://127.0.0.1:{server.Port}/pinned.zip", "CI 缓存", pinned.Size, pinned.Sha256)]);

        Assert.True(ok, string.Join("\n", log));
        Assert.True(FfmpegInstaller.IsReady(Path.Combine(home, "bin")));
        Assert.False(File.Exists(Path.Combine(home, "bin", "_ffmpeg_download.zip")));
        Assert.True(await FfmpegInstaller.InstallAsync(home, log.Add, sources: []), "已装好时应直接跳过");
    }

    private static HttpServer Serve(byte[] body)
    {
        var server = new HttpServer(0, _ => new BridgeResponse(200,
        [
            new("Content-Type", "application/zip"),
            new("Content-Length", body.Length.ToString(CultureInfo.InvariantCulture)),
        ], body));
        server.Start();
        return server;
    }

    private static string MakeZip(string folder, params (string Name, string Text)[] entries)
    {
        string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".zip");
        using (ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach ((string name, string text) in entries)
            {
                using StreamWriter writer = new(archive.CreateEntry(name).Open());
                writer.Write(text);
            }
        }
        return path;
    }
}

/// <summary>A folder under %TEMP% that is deleted afterwards.</summary>
internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("smartcut-test-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
