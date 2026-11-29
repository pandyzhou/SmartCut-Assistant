using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;

namespace SmartCut.Core.Llm;

/// <summary>One local model tier (llm_models.CATALOG).</summary>
/// <param name="ModelScopeRepo">The repository on ModelScope; empty when it does not have this exact file.</param>
/// <param name="SizeGb">The rough size shown to the user.</param>
/// <param name="Bytes">The pinned file's exact size.</param>
public sealed record ModelTier(
    string Tier,
    string Name,
    string File,
    string Repo,
    string ModelScopeRepo,
    double SizeGb,
    long Bytes,
    string Sha256,
    double VramGb,
    string Speed,
    bool Measured,
    string Note);

/// <summary>A download source: a URL template taking the repository and the file name.</summary>
public sealed record ModelSource(string Name, string Template)
{
    public string Url(string repo, string file) => string.Format(CultureInfo.InvariantCulture, Template, repo, file);
}

/// <summary>
/// llm_models: the local model tiers under models\llm, downloaded from ModelScope, then
/// Hugging Face, then hf-mirror, resumed from a .part file (only ever from the source that
/// started it) and accepted only with the pinned size and SHA-256.
/// </summary>
public sealed class LocalModels(string home, IReadOnlyList<ModelTier>? catalog = null, IReadOnlyList<ModelSource>? sources = null)
{
    /// <summary>In llm_models' order.</summary>
    public static readonly IReadOnlyList<ModelTier> Catalog =
    [
        new("fast", "快速档 · Qwen3-4B", "Qwen3-4B-Instruct-2507-Q4_K_M.gguf", "lmstudio-community/Qwen3-4B-Instruct-2507-GGUF", "",
            2.5, 2497280448, "8cdb57cbb880d313736a9bc4e3d3d2485f145b5e19cf33783746e753e82641fc",
            2.6, "254 句约 13 秒", true, "全流程可用、速度最快；理解力一般，复杂话题切换可能漏判。"),
        new("large", "大理解档 · Qwen3-14B", "Qwen3-14B-Q4_K_M.gguf", "Qwen/Qwen3-14B-GGUF", "Qwen/Qwen3-14B-GGUF",
            9.3, 9001752960, "500a8806e85ee9c83f3ae08420295592451379b4f8cf2d0f41c15dffeb6b81f0",
            10.2, "254 句约 60~90 秒", false, "理解力最强档，12G 显存刚好够；追字幕/完整度判定的用这个。"),
        new("smart", "均衡档 · Qwen3-8B", "Qwen3-8B-Q4_K_M.gguf", "Qwen/Qwen3-8B-GGUF", "Qwen/Qwen3-8B-GGUF",
            4.9, 5027783488, "d98cdcbd03e17ce47681435b5150e34c1417f50b5c0019dd560e4882c5745785",
            5.9, "254 句约 22 秒", true, "推荐档。全流程理解力明显更好，比快档慢约 1.7 倍。"),
    ];

    /// <summary>Fastest first, as measured for llm_models: ModelScope, Hugging Face, hf-mirror.</summary>
    public static readonly IReadOnlyList<ModelSource> Sources =
    [
        new("modelscope", "https://modelscope.cn/models/{0}/resolve/master/{1}"),
        new("huggingface", "https://huggingface.co/{0}/resolve/main/{1}"),
        new("hf-mirror", "https://hf-mirror.com/{0}/resolve/main/{1}"),
    ];

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);

    private readonly IReadOnlyList<ModelTier> _catalog = catalog ?? Catalog;
    private readonly IReadOnlyList<ModelSource> _sources = sources ?? Sources;

    public IReadOnlyList<ModelTier> Tiers => _catalog;

    public string Folder => Path.Combine(home, "models", "llm");

    public ModelTier? Info(string tier) => _catalog.FirstOrDefault(c => c.Tier == tier);

    public string PathOf(string tier) => Info(tier) is { } c ? Path.Combine(Folder, c.File) : "";

    /// <summary>
    /// downloaded: the file has exactly the pinned size; with <paramref name="verifyHash"/> also
    /// the pinned SHA-256 (remembered in a .sha256 stamp so it is computed once).
    /// </summary>
    public bool Downloaded(string tier, bool verifyHash = false)
    {
        if (Info(tier) is not { } c || !System.IO.File.Exists(PathOf(tier)))
        {
            return false;
        }
        string path = PathOf(tier);
        if (new FileInfo(path).Length != c.Bytes)
        {
            return false;
        }
        if (!verifyHash)
        {
            return true;
        }
        string stamp = path + ".sha256";
        try
        {
            if (System.IO.File.Exists(stamp) && System.IO.File.ReadAllText(stamp).Trim().Equals(c.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch (IOException)
        {
        }
        if (!HashOf(path).Equals(c.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        WriteStamp(stamp, c.Sha256);
        return true;
    }

    /// <summary>The model file's size in GiB, 0 when missing.</summary>
    public double SizeGb(string tier) => FileGb(PathOf(tier));

    /// <summary>How much of an unfinished download is there, in GiB.</summary>
    public double PartGb(string tier) => FileGb(PathOf(tier) + ".part");

    /// <summary>repair: a file under the final name that is under 90 % of the pinned size becomes a .part again, to be resumed.</summary>
    public bool Repair(string tier)
    {
        string path = PathOf(tier);
        if (Info(tier) is not { } c || !System.IO.File.Exists(path) || new FileInfo(path).Length >= c.Bytes * 0.90)
        {
            return false;
        }
        string part = path + ".part";
        try
        {
            if (System.IO.File.Exists(part))
            {
                System.IO.File.Delete(path);
            }
            else
            {
                System.IO.File.Move(path, part);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>delete: the model, its unfinished download and its hash stamp (and the .part's source note).</summary>
    public void Delete(string tier)
    {
        string path = PathOf(tier);
        if (path.Length == 0)
        {
            return;
        }
        foreach (string file in new[] { path, path + ".part", path + ".sha256", path + ".part.src" })
        {
            if (System.IO.File.Exists(file))
            {
                System.IO.File.Delete(file);
            }
        }
    }

    /// <summary>
    /// download: tries each source in turn and returns the model's path. Progress is (MB done,
    /// MB in all), with (0, 0) when a source fails and the next one starts. Cancelling throws
    /// <see cref="OperationCanceledException"/> and keeps the .part for later.
    /// </summary>
    public async Task<string> DownloadAsync(string tier, IProgress<(double DoneMb, double TotalMb)>? progress = null,
        HttpClient? http = null, CancellationToken cancel = default)
    {
        ModelTier c = Info(tier) ?? throw new ArgumentException("未知档位：" + tier, nameof(tier));
        Directory.CreateDirectory(Folder);
        string target = PathOf(tier);
        string part = target + ".part";
        string sourceNote = part + ".src";
        if (System.IO.File.Exists(part) && new FileInfo(part).Length == c.Bytes && HashOf(part).Equals(c.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            // Finished earlier but never renamed: a range request would only get 416.
            return Finish(c, part, target, sourceNote, progress);
        }
        HttpClient client = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        string? lastError = null;
        try
        {
            foreach (ModelSource source in _sources)
            {
                string repo = source.Name == "modelscope" ? c.ModelScopeRepo : c.Repo;
                if (repo.Length == 0)
                {
                    continue;
                }
                // A resume must come from the same source: bytes from two sources make a broken file.
                string previous = ReadNote(sourceNote);
                if (System.IO.File.Exists(part) && previous.Length > 0 && previous != source.Name)
                {
                    System.IO.File.Delete(part);
                }
                WriteNote(sourceNote, source.Name);
                try
                {
                    await FetchAsync(client, source.Url(repo, c.File), part, c, progress, cancel).ConfigureAwait(false);
                    return Finish(c, part, target, sourceNote, progress);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
                {
                    lastError = $"{source.Name}: {Cut(ex.Message, 90)}";
                    progress?.Report((0, 0));
                }
            }
        }
        finally
        {
            if (http is null)
            {
                client.Dispose();
            }
        }
        throw new IOException("所有下载源都失败了：" + (lastError ?? "没有可用的下载源"));
    }

    private static async Task FetchAsync(HttpClient client, string url, string part, ModelTier c,
        IProgress<(double DoneMb, double TotalMb)>? progress, CancellationToken cancel)
    {
        long have = System.IO.File.Exists(part) ? new FileInfo(part).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0");
        if (have > 0)
        {
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(ReadTimeout);
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long contentLength = response.Content.Headers.ContentLength ?? 0;
        bool append = have > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (!append)
        {
            have = 0;
        }
        long total = contentLength + have;
        long done = have;
        await using (Stream body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
        await using (var file = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            var buffer = new byte[512 * 1024];
            var clock = Stopwatch.StartNew();
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                timeout.CancelAfter(ReadTimeout);
                int read = await body.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                await file.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                done += read;
                if (progress is not null && clock.Elapsed.TotalSeconds > 0.4)
                {
                    clock.Restart();
                    progress.Report((done / 1048576.0, total / 1048576.0));
                }
            }
        }
        long got = new FileInfo(part).Length;
        if (total > 0 && got < total * 0.995)
        {
            throw new IOException($"下载中断（{Py.FormatFixed(got / Gib, 2)}/{Py.FormatFixed(total / Gib, 2)} GB），再点一次会接着下");
        }
        if (got != c.Bytes)
        {
            throw new InvalidDataException($"模型大小不一致（收到 {got}，固定版本应为 {c.Bytes}）");
        }
        if (!HashOf(part).Equals(c.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            // Unlike llm_models, the damaged file is dropped: resuming it could never pass.
            System.IO.File.Delete(part);
            throw new InvalidDataException("模型 SHA256 不匹配；拒绝使用可能已变更或损坏的文件");
        }
    }

    private const double Gib = 1024.0 * 1024.0 * 1024.0;

    private static string Finish(ModelTier c, string part, string target, string sourceNote, IProgress<(double DoneMb, double TotalMb)>? progress)
    {
        System.IO.File.Move(part, target, overwrite: true);
        WriteStamp(target + ".sha256", c.Sha256);
        try
        {
            System.IO.File.Delete(sourceNote);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        double mb = new FileInfo(target).Length / 1048576.0;
        progress?.Report((mb, mb));
        return target;
    }

    public static string HashOf(string path)
    {
        using FileStream stream = System.IO.File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static double FileGb(string path)
    {
        try
        {
            return path.Length > 0 && System.IO.File.Exists(path) ? new FileInfo(path).Length / Gib : 0.0;
        }
        catch (IOException)
        {
            return 0.0;
        }
    }

    private static void WriteStamp(string path, string sha)
    {
        try
        {
            System.IO.File.WriteAllText(path, sha.ToLowerInvariant() + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string ReadNote(string path)
    {
        try
        {
            return System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path).Trim() : "";
        }
        catch (IOException)
        {
            return "";
        }
    }

    private static void WriteNote(string path, string text)
    {
        try
        {
            System.IO.File.WriteAllText(path, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..length];
}
