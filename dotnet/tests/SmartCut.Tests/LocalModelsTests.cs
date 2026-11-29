using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SmartCut.Bridge;
using SmartCut.Core.Llm;

namespace SmartCut.Tests;

/// <summary>llm_models / llm_config ported: download fallback and resume, verification, repair, and conf\llm.json against Python.</summary>
public class LocalModelsTests
{
    private static readonly byte[] Body = RandomNumberGenerator.GetBytes(300_000);

    private static ModelTier Tier(string msRepo = "m/r", byte[]? body = null) => new(
        "fast", "测试档", "f.gguf", "h/r", msRepo, 0.0003, (body ?? Body).Length,
        Convert.ToHexString(SHA256.HashData(body ?? Body)).ToLowerInvariant(), 1.0, "", true, "");

    /// <summary>Serves files by path, honouring "Range: bytes=N-" with 206, and records every request as "path|range".</summary>
    private static HttpServer Serve(Dictionary<string, byte[]> files, List<string> hits)
    {
        var server = new HttpServer(0, request =>
        {
            string range = request.Header("Range") ?? "";
            lock (hits)
            {
                hits.Add(request.Path + "|" + range);
            }
            if (!files.TryGetValue(request.Path, out byte[]? body))
            {
                return new BridgeResponse(404, [new("Content-Length", "0")], []);
            }
            if (range.StartsWith("bytes=", StringComparison.Ordinal))
            {
                int from = int.Parse(range["bytes=".Length..].TrimEnd('-'), CultureInfo.InvariantCulture);
                byte[] slice = body[from..];
                return new BridgeResponse(206,
                [
                    new("Content-Length", slice.Length.ToString(CultureInfo.InvariantCulture)),
                    new("Content-Range", $"bytes {from}-{body.Length - 1}/{body.Length}"),
                ], slice);
            }
            return new BridgeResponse(200, [new("Content-Length", body.Length.ToString(CultureInfo.InvariantCulture))], body);
        });
        server.Start();
        return server;
    }

    private static ModelSource[] Sources(int port) =>
    [
        new("modelscope", $"http://127.0.0.1:{port}/ms/{{0}}/{{1}}"),
        new("huggingface", $"http://127.0.0.1:{port}/hf/{{0}}/{{1}}"),
    ];

    [Fact]
    public async Task ResumesFromTheSameSource()
    {
        using var folder = new TempFolder();
        var hits = new List<string>();
        using HttpServer server = Serve(new() { ["/ms/m/r/f.gguf"] = Body }, hits);
        var models = new LocalModels(folder.Path, [Tier()], Sources(server.Port));
        Directory.CreateDirectory(models.Folder);
        string target = models.PathOf("fast");
        File.WriteAllBytes(target + ".part", Body[..100_000]);
        File.WriteAllText(target + ".part.src", "modelscope");
        var reports = new List<(double, double)>();

        string path = await models.DownloadAsync("fast", new SyncProgress(reports));

        Assert.Equal(target, path);
        Assert.Equal(Body, File.ReadAllBytes(target));
        Assert.Equal(new[] { "/ms/m/r/f.gguf|bytes=100000-" }, hits);
        Assert.False(File.Exists(target + ".part"));
        Assert.False(File.Exists(target + ".part.src"));
        Assert.Equal(Tier().Sha256 + "\n", File.ReadAllText(target + ".sha256"));
        Assert.True(models.Downloaded("fast", verifyHash: true));
        Assert.Equal((Body.Length / 1048576.0, Body.Length / 1048576.0), reports[^1]);
    }

    [Fact]
    public async Task FailedSourceFallsBackAndNeverMixesBytes()
    {
        using var folder = new TempFolder();
        var hits = new List<string>();
        using HttpServer server = Serve(new() { ["/hf/h/r/f.gguf"] = Body }, hits);
        var models = new LocalModels(folder.Path, [Tier()], Sources(server.Port));
        Directory.CreateDirectory(models.Folder);
        string target = models.PathOf("fast");
        File.WriteAllBytes(target + ".part", Body[..100_000]);
        File.WriteAllText(target + ".part.src", "modelscope");
        var reports = new List<(double, double)>();

        await models.DownloadAsync("fast", new SyncProgress(reports));

        // ModelScope (404) gets the resume request; Hugging Face starts over instead of appending.
        Assert.Equal(new[] { "/ms/m/r/f.gguf|bytes=100000-", "/hf/h/r/f.gguf|" }, hits);
        Assert.Contains((0.0, 0.0), reports);
        Assert.Equal(Body, File.ReadAllBytes(target));
    }

    [Fact]
    public async Task SourceWithoutTheExactFileIsSkipped()
    {
        using var folder = new TempFolder();
        var hits = new List<string>();
        using HttpServer server = Serve(new() { ["/hf/h/r/f.gguf"] = Body }, hits);
        var models = new LocalModels(folder.Path, [Tier(msRepo: "")], Sources(server.Port));
        await models.DownloadAsync("fast");
        Assert.Equal(new[] { "/hf/h/r/f.gguf|" }, hits);
    }

    [Fact]
    public async Task WrongBytesAreRefusedAndDropped()
    {
        using var folder = new TempFolder();
        var hits = new List<string>();
        byte[] other = RandomNumberGenerator.GetBytes(Body.Length);
        using HttpServer server = Serve(new() { ["/ms/m/r/f.gguf"] = other, ["/hf/h/r/f.gguf"] = Body[..1000] }, hits);
        var models = new LocalModels(folder.Path, [Tier()], Sources(server.Port));

        var error = await Assert.ThrowsAsync<IOException>(() => models.DownloadAsync("fast"));

        Assert.StartsWith("所有下载源都失败了：huggingface: 模型大小不一致", error.Message);
        Assert.False(File.Exists(models.PathOf("fast")));
        Assert.False(models.Downloaded("fast"));
    }

    [Fact]
    public async Task CancelKeepsThePartForLater()
    {
        using var folder = new TempFolder();
        var models = new LocalModels(folder.Path, [Tier()], Sources(1));
        Directory.CreateDirectory(models.Folder);
        File.WriteAllBytes(models.PathOf("fast") + ".part", Body[..10]);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => models.DownloadAsync("fast", cancel: cancel.Token));
        Assert.True(File.Exists(models.PathOf("fast") + ".part"));
    }

    [Fact]
    public async Task FinishedButUnrenamedPartNeedsNoNetwork()
    {
        using var folder = new TempFolder();
        var models = new LocalModels(folder.Path, [Tier()], Sources(1));
        Directory.CreateDirectory(models.Folder);
        File.WriteAllBytes(models.PathOf("fast") + ".part", Body);
        Assert.Equal(models.PathOf("fast"), await models.DownloadAsync("fast"));
        Assert.True(models.Downloaded("fast", verifyHash: true));
    }

    [Fact]
    public void DownloadedRepairAndDelete()
    {
        using var folder = new TempFolder();
        var models = new LocalModels(folder.Path, [Tier()]);
        Directory.CreateDirectory(models.Folder);
        string target = models.PathOf("fast");
        Assert.False(models.Downloaded("fast"));
        Assert.False(models.Downloaded("nope"));
        Assert.Equal("", models.PathOf("nope"));

        // A stub under the final name (under 90 %) goes back to being a .part.
        File.WriteAllBytes(target, Body[..1000]);
        Assert.False(models.Downloaded("fast"));
        Assert.True(models.Repair("fast"));
        Assert.False(File.Exists(target));
        Assert.Equal(1000, new FileInfo(target + ".part").Length);
        Assert.False(models.Repair("fast"));

        // The right size is enough for the quick check; the hash check catches different bytes.
        File.WriteAllBytes(target, RandomNumberGenerator.GetBytes(Body.Length));
        Assert.True(models.Downloaded("fast"));
        Assert.False(models.Downloaded("fast", verifyHash: true));
        Assert.False(File.Exists(target + ".sha256"));
        File.WriteAllBytes(target, Body);
        Assert.True(models.Downloaded("fast", verifyHash: true));
        Assert.True(File.Exists(target + ".sha256"));

        models.Delete("fast");
        Assert.Empty(Directory.GetFiles(models.Folder));
    }

    [Fact]
    public void GraphicsCardPicksTheTier()
    {
        GpuInfo? card = GpuInfo.Parse("NVIDIA GeForce RTX 4070, 12282 MiB\r\nNVIDIA Other, 4096 MiB\n");
        Assert.NotNull(card);
        Assert.Equal("NVIDIA GeForce RTX 4070", card.Name);
        Assert.Equal("large", GpuInfo.Recommend(card).Tier);
        Assert.Equal("smart", GpuInfo.Recommend(new GpuInfo("8G", 8.0)).Tier);
        Assert.Equal("fast", GpuInfo.Recommend(new GpuInfo("6G", 6.0)).Tier);
        Assert.Equal("fast", GpuInfo.Recommend(null).Tier);
        Assert.Null(GpuInfo.Parse(""));
        Assert.Null(GpuInfo.Parse("No devices were found"));
    }

    [Fact]
    public void LlmJsonMatchesPythonSelectModel()
    {
        using var folder = new TempFolder();
        string legacy = """
            {"models": {"fast": "old.gguf"}, "tasks": {"paragraph": "large", "complete": "smart"},
             "custom": {"a": 1}, "disable_thinking": false, "extra": [1, "二"]}
            """;
        string mine = Path.Combine(folder.Path, "csharp");
        string theirs = Path.Combine(folder.Path, "python");
        foreach (string home in new[] { mine, theirs })
        {
            Directory.CreateDirectory(Path.Combine(home, "conf"));
            File.WriteAllText(LocalModelConfig.PathFor(home), legacy, new UTF8Encoding(false));
        }
        Assert.Equal("large", LocalModelConfig.ActiveTier(mine));   // the old paragraph task was the real choice
        LocalModelConfig.Select(mine, "fast", @"D:\models\Qwen3-4B-Instruct-2507-Q4_K_M.gguf");
        Assert.Equal("fast", LocalModelConfig.ActiveTier(mine));
        Assert.Throws<ArgumentException>(() => LocalModelConfig.Select(mine, "huge"));

        using var empty = new TempFolder();
        Assert.Equal("smart", LocalModelConfig.ActiveTier(empty.Path));

        string? python = Environment.GetEnvironmentVariable("SMARTCUT_PYTHON");
        string? repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO");
        if (string.IsNullOrEmpty(python) || string.IsNullOrEmpty(repo))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_PYTHON 和 SMARTCUT_REPO");
            return;
        }
        string script = Path.Combine(folder.Path, "select.py");
        File.WriteAllText(script, """
            import sys
            sys.path.insert(0, sys.argv[1])
            import llm_config
            llm_config.select_model("fast", r"D:\models\Qwen3-4B-Instruct-2507-Q4_K_M.gguf")
            """, new UTF8Encoding(false));
        var info = new ProcessStartInfo(python) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        info.ArgumentList.Add(script);
        info.ArgumentList.Add(repo);
        info.Environment["SMARTCUT_HOME"] = theirs;
        info.Environment["PYTHONUTF8"] = "1";
        using Process process = Process.Start(info)!;
        string stderr = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stderr);
        Assert.Equal(File.ReadAllText(LocalModelConfig.PathFor(theirs)), File.ReadAllText(LocalModelConfig.PathFor(mine)));
    }

    /// <summary>IProgress that records reports synchronously (Progress&lt;T&gt; would post them later).</summary>
    private sealed class SyncProgress(List<(double, double)> reports) : IProgress<(double DoneMb, double TotalMb)>
    {
        public void Report((double DoneMb, double TotalMb) value)
        {
            lock (reports)
            {
                reports.Add(value);
            }
        }
    }
}
