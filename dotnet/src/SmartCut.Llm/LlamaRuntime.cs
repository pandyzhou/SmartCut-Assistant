using System.IO.Compression;
using SmartCut.Core.Llm;
using SmartCut.Core.Net;

namespace SmartCut.Llm;

/// <summary>
/// setup_llm's runtime half: the llama.cpp release (tag b12559) pinned by size and SHA-256,
/// unpacked into bin\llama\ with Zip Slip and symbolic links refused. The CUDA archives are
/// only fetched on a PC with an NVIDIA card (Python always fetches all three); the CPU build
/// comes last, as in setup_llm, so its shared files are the ones that stay.
/// </summary>
public static class LlamaRuntime
{
    public const string Tag = "b12559";

    public static readonly string ReleaseUrl = $"https://github.com/ggml-org/llama.cpp/releases/download/{Tag}/";

    public sealed record Archive(string Name, string Label, long Size, string Sha256, bool Cuda);

    public static readonly IReadOnlyList<Archive> Archives =
    [
        new("llama-b12559-bin-win-cuda-13.5-x64.zip", "CUDA 13.5 主程序", 225467224, "b870d0e53f43513af440ac25dc395c2fe5be466f3ebbafc60038d42c812f7335", true),
        new("cudart-llama-bin-win-cuda-13.5-x64.zip", "CUDA 13.5 运行库", 426314199, "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba", true),
        new("llama-b12559-bin-win-cpu-x64.zip", "CPU 兜底版", 24876565, "2f3dcb3aea4f52bf734f52040d2a688bdd76c2f762ae200a159646b37d84e393", false),
    ];

    public static string Folder(string home) => Path.Combine(home, "bin", "llama");

    public static string ServerExe(string home) => Path.Combine(Folder(home), "llama-server.exe");

    public static bool Installed(string home) => File.Exists(ServerExe(home));

    /// <summary>The archives this PC needs: all three with an NVIDIA card, else only the CPU build.</summary>
    public static IReadOnlyList<Archive> Needed(bool cuda) => Archives.Where(a => cuda || !a.Cuda).ToList();

    /// <summary>Downloads (or reuses) the verified archives and unpacks them; true when llama-server.exe is in place.</summary>
    public static async Task<bool> EnsureAsync(string home, Action<string>? log = null, IProgress<(string File, long Done, long Total)>? progress = null,
        HttpClient? http = null, bool? cuda = null, CancellationToken cancel = default)
    {
        log ??= _ => { };
        string folder = Folder(home);
        Directory.CreateDirectory(folder);
        bool withCuda = cuda ?? GpuInfo.Detect() is not null;
        log($"llama.cpp 运行库（{Tag}，{(withCuda ? "CUDA + CPU" : "仅 CPU，没有检测到 N 卡")}）→ {folder}");
        foreach (Archive archive in Needed(withCuda))
        {
            string zip = Path.Combine(folder, archive.Name);
            bool ready = PinnedDownloader.Verified(zip, archive.Size, archive.Sha256);
            if (!ready)
            {
                var file = new PinnedFile(archive.Name, archive.Size, archive.Sha256, [ReleaseUrl + archive.Name]);
                ready = await PinnedDownloader.EnsureAsync(folder, [file], log, progress, http, cancel).ConfigureAwait(false);
            }
            if (!ready)
            {
                log($"  !! {archive.Name}（{archive.Label}）下载失败，跳过");
                continue;
            }
            log($"  {archive.Label} 已通过固定 SHA256 校验，解压…");
            try
            {
                using ZipArchive opened = ZipFile.OpenRead(zip);
                SafeExtract(opened, folder);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                log("  !! 解压失败：" + ex.Message);
            }
        }
        return Installed(home);
    }

    /// <summary>safe_extract: every member checked first (no absolute paths, "..", drive letters or symbolic links), then all extracted.</summary>
    public static void SafeExtract(ZipArchive zip, string destination)
    {
        string root = Path.GetFullPath(destination);
        var targets = new List<(ZipArchiveEntry Entry, string Target, bool Directory)>();
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            string raw = entry.FullName.Replace('\\', '/');
            string normalized = NormPath(raw);
            string first = normalized.Split('/', 2)[0];
            if (normalized is "" or "." or ".." || normalized.StartsWith('/') || normalized.StartsWith("../", StringComparison.Ordinal) || first.Contains(':'))
            {
                throw new InvalidDataException("ZIP 含不安全路径：" + entry.FullName);
            }
            int mode = (entry.ExternalAttributes >> 16) & 0xF000;
            if (mode == 0xA000)
            {
                throw new InvalidDataException("ZIP 含不允许的符号链接：" + entry.FullName);
            }
            string target = Path.GetFullPath(Path.Combine([root, .. normalized.Split('/')]));
            if (!target.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(target, root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("ZIP 成员越界：" + entry.FullName);
            }
            targets.Add((entry, target, raw.EndsWith('/')));
        }
        foreach (var (entry, target, isDirectory) in targets)
        {
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    /// <summary>posixpath.normpath.</summary>
    internal static string NormPath(string path)
    {
        if (path.Length == 0)
        {
            return ".";
        }
        int leading = path.StartsWith("//", StringComparison.Ordinal) && !path.StartsWith("///", StringComparison.Ordinal) ? 2 : path.StartsWith('/') ? 1 : 0;
        var parts = new List<string>();
        foreach (string part in path.Split('/'))
        {
            if (part is "" or ".")
            {
                continue;
            }
            if (part != ".." || (leading == 0 && parts.Count == 0) || (parts.Count > 0 && parts[^1] == ".."))
            {
                parts.Add(part);
            }
            else if (parts.Count > 0)
            {
                parts.RemoveAt(parts.Count - 1);
            }
        }
        string joined = new string('/', leading) + string.Join("/", parts);
        return joined.Length > 0 ? joined : ".";
    }
}
