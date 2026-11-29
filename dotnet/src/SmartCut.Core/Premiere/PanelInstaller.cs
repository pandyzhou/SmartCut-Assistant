using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace SmartCut.Core.Premiere;

/// <summary>A CEP extensions folder the panel can go into.</summary>
public sealed record ExtensionTarget(string Root, string Label, bool System = false);

/// <summary>An installed Premiere Pro.</summary>
public sealed record PremiereInstall(string Name, string Folder);

public sealed record InstallResult(string Target, string? Backup, string Version, int FileCount, IReadOnlyList<string> Warnings);

/// <summary>What is in a target folder now: installed or not, its version, whether it equals the bundled panel.</summary>
public sealed record TargetState(string Path, bool Installed, string Version, bool Matches, string Error);

/// <summary>The file operations an install uses; tests swap them to make each step fail.</summary>
public sealed class InstallIo
{
    public Action<string, string> CopyTree { get; init; } = PanelInstaller.CopyTree;

    /// <summary>os.replace for folders: move, failing when the destination exists.</summary>
    public Action<string, string> Replace { get; init; } = Directory.Move;

    public Func<string, Dictionary<string, string>> Hashes { get; init; } = PanelInstaller.TreeHashes;
}

/// <summary>
/// pr_bridge_installer: puts the Premiere panel (home\pr_bridge) into a CEP extensions folder —
/// copy to a staging folder and verify every file's SHA-256, move an existing install to a
/// backup outside the extensions folder, publish, verify again, and roll back on any failure.
/// A lock file keeps two installs apart. Then PlayerDebugMode for CSXS.8–12 (current user only).
/// </summary>
public static class PanelInstaller
{
    public const string ExtensionId = "com.smartcut.prbridge";

    public static readonly int[] DebugVersions = [8, 9, 10, 11, 12];

    public static readonly string[] RequiredEntries = ["CSXS/manifest.xml", "index.html", "js/main.js", "js/CSInterface.js", "jsx/host.jsx"];

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string ExtensionSource(string home) => Path.Combine(home, "pr_bridge");

    /// <summary>discover_targets: the current user's CEP folder, then the two system ones, without duplicates.</summary>
    public static List<ExtensionTarget> DiscoverTargets(Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        string roaming = environment("APPDATA") is { Length: > 0 } appData
            ? appData
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Roaming");
        string common = environment("CommonProgramFiles") is { Length: > 0 } c ? c : @"C:\Program Files\Common Files";
        string commonX86 = environment("CommonProgramFiles(x86)") is { Length: > 0 } x ? x : @"C:\Program Files (x86)\Common Files";
        var candidates = new[]
        {
            new ExtensionTarget(Path.Combine(roaming, "Adobe", "CEP", "extensions"), "当前用户（推荐，无需管理员）"),
            new ExtensionTarget(Path.Combine(common, "Adobe", "CEP", "extensions"), "系统公共目录（可能需要管理员）", true),
            new ExtensionTarget(Path.Combine(commonX86, "Adobe", "CEP", "extensions"), "系统 x86 公共目录（可能需要管理员）", true),
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return candidates.Where(t => seen.Add(Path.GetFullPath(t.Root))).ToList();
    }

    /// <summary>registered_premiere: App Paths and uninstall entries (Adobe allows custom install folders).</summary>
    public static List<PremiereInstall> RegisteredPremiere()
    {
        var result = new List<PremiereInstall>();
        if (!OperatingSystem.IsWindows())
        {
            return result;
        }
        foreach (RegistryKey hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using RegistryKey? appPath = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Adobe Premiere Pro.exe");
                string exe = (appPath?.GetValue("") as string ?? "").Trim('"');
                if (exe.Length > 0 && File.Exists(exe))
                {
                    string folder = Path.GetDirectoryName(exe)!;
                    result.Add(new PremiereInstall(Path.GetFileName(folder), folder));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
            }
            foreach (string listingPath in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
            {
                try
                {
                    using RegistryKey? listing = hive.OpenSubKey(listingPath);
                    foreach (string child in listing?.GetSubKeyNames() ?? [])
                    {
                        string name;
                        string location;
                        try
                        {
                            using RegistryKey? key = listing!.OpenSubKey(child);
                            name = key?.GetValue("DisplayName") as string ?? "";
                            location = key?.GetValue("InstallLocation") as string ?? "";
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        {
                            continue;
                        }
                        if (!name.Contains("adobe premiere pro", StringComparison.OrdinalIgnoreCase) || location.Length == 0)
                        {
                            continue;
                        }
                        string folder = location.Trim('"');
                        if (File.Exists(Path.Combine(folder, "Adobe Premiere Pro.exe")))
                        {
                            result.Add(new PremiereInstall(name, folder));
                        }
                        else if (Directory.Exists(folder))
                        {
                            foreach (string sub in Directory.GetDirectories(folder, "Adobe Premiere Pro*"))
                            {
                                if (File.Exists(Path.Combine(sub, "Adobe Premiere Pro.exe")))
                                {
                                    result.Add(new PremiereInstall(Path.GetFileName(sub), sub));
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                }
            }
        }
        return result;
    }

    /// <summary>discover_premiere: the registered installs, then Adobe\Adobe Premiere Pro* under each program folder, once each.</summary>
    public static List<PremiereInstall> DiscoverPremiere(IEnumerable<string?>? programRoots = null, IEnumerable<PremiereInstall>? registered = null)
    {
        var roots = programRoots?.ToList() ?? [
            Environment.GetEnvironmentVariable("ProgramW6432"),
            Environment.GetEnvironmentVariable("ProgramFiles") ?? @"C:\Program Files",
            Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? @"C:\Program Files (x86)",
        ];
        registered ??= programRoots is null ? RegisteredPremiere() : [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<PremiereInstall>();
        foreach (PremiereInstall row in registered)
        {
            if (seen.Add(Path.GetFullPath(row.Folder)))
            {
                result.Add(row);
            }
        }
        foreach (string? root in roots)
        {
            if (string.IsNullOrEmpty(root))
            {
                continue;
            }
            string adobe = Path.Combine(root, "Adobe");
            string[] folders;
            try
            {
                folders = Directory.Exists(adobe) ? Directory.GetDirectories(adobe, "Adobe Premiere Pro*") : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (string folder in folders.Order(StringComparer.Ordinal))
            {
                if (seen.Add(Path.GetFullPath(folder)))
                {
                    result.Add(new PremiereInstall(Path.GetFileName(folder), folder));
                }
            }
        }
        return result;
    }

    /// <summary>manifest_version: ExtensionBundleVersion of CSXS\manifest.xml ("未知" when missing).</summary>
    public static string ManifestVersion(string extension)
    {
        XDocument manifest = XDocument.Load(Path.Combine(extension, "CSXS", "manifest.xml"));
        return manifest.Root?.Attribute("ExtensionBundleVersion")?.Value ?? "未知";
    }

    private static bool IsLink(string path)
    {
        var info = new FileInfo(path);
        return info.Exists || Directory.Exists(path)
            ? (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
            : false;
    }

    /// <summary>tree_hashes: SHA-256 of every file by its relative path with forward slashes; links are refused.</summary>
    public static Dictionary<string, string> TreeHashes(string folder)
    {
        if (IsLink(folder))
        {
            throw new InvalidDataException("插件目录不能是符号链接：" + folder);
        }
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (IsLink(path))
            {
                throw new InvalidDataException("插件包包含符号链接：" + path);
            }
            if (!File.Exists(path))
            {
                continue;
            }
            using FileStream stream = File.OpenRead(path);
            string relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
            result[relative] = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        return result;
    }

    public static bool SameHashes(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out string? v) && v == p.Value);

    /// <summary>inspect_target.</summary>
    public static TargetState InspectTarget(string targetRoot, string? source = null)
    {
        string target = Path.Combine(targetRoot, ExtensionId);
        if (!Directory.Exists(target) && !File.Exists(target))
        {
            return new TargetState(target, false, "", false, "");
        }
        try
        {
            string version = ManifestVersion(target);
            bool matches = source is not null && SameHashes(TreeHashes(source), TreeHashes(target));
            return new TargetState(target, true, version, matches, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException)
        {
            return new TargetState(target, true, "", false, ex.Message);
        }
    }

    /// <summary>enable_debug_mode: HKCU\Software\Adobe\CSXS.8–12 PlayerDebugMode = "1"; never elevated, never touches Premiere.</summary>
    public static List<string> EnableDebugMode(string keyFormat = @"Software\Adobe\CSXS.{0}")
    {
        if (!OperatingSystem.IsWindows())
        {
            return ["当前系统不是 Windows，未设置 CEP 调试开关。"];
        }
        var warnings = new List<string>();
        foreach (int version in DebugVersions)
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(string.Format(CultureInfo.InvariantCulture, keyFormat, version), writable: true);
                key.SetValue("PlayerDebugMode", "1", RegistryValueKind.String);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                warnings.Add($"CSXS.{version} 调试开关设置失败：{ex.Message}");
            }
        }
        return warnings;
    }

    /// <summary>install_extension. Throws on any failure, leaving an existing install as it was.</summary>
    public static InstallResult Install(string source, string targetRoot, bool configureDebug = true,
        Func<List<string>>? registryWriter = null, InstallIo? io = null)
    {
        io ??= new InstallIo();
        if (string.IsNullOrWhiteSpace(targetRoot))
        {
            throw new ArgumentException("请选择 CEP extensions 文件夹");
        }
        string sourceInput = ExpandUser(source);
        if (IsLink(sourceInput))
        {
            throw new ArgumentException("插件源目录不能是符号链接");
        }
        string sourcePath = Path.GetFullPath(sourceInput).TrimEnd('\\', '/');
        if (!Directory.Exists(sourcePath))
        {
            throw new DirectoryNotFoundException("找不到插件源目录：" + sourcePath);
        }
        foreach (string entry in RequiredEntries)
        {
            if (!File.Exists(Path.Combine(sourcePath, entry)))
            {
                throw new FileNotFoundException("插件包不完整：缺少 " + entry);
            }
        }
        string version = ManifestVersion(sourcePath);
        Dictionary<string, string> expected = TreeHashes(sourcePath);
        string root = Path.GetFullPath(ExpandUser(Environment.ExpandEnvironmentVariables(targetRoot.Trim())));
        string? anchor = Path.GetPathRoot(root);
        if (anchor is not null && string.Equals(root.TrimEnd('\\', '/'), anchor.TrimEnd('\\', '/'), PathComparison))
        {
            throw new ArgumentException("请选择 CEP extensions 文件夹，不能安装到磁盘根目录");
        }
        root = root.TrimEnd('\\', '/');
        if (string.Equals(sourcePath, root, PathComparison) || root.StartsWith(sourcePath + Path.DirectorySeparatorChar, PathComparison))
        {
            throw new ArgumentException("安装目标不能位于插件源目录内");
        }
        string target = Path.Combine(root, ExtensionId);
        if (string.Equals(target, sourcePath, PathComparison))
        {
            throw new ArgumentException("安装目标不能覆盖插件源目录");
        }
        if (IsLink(target))
        {
            throw new ArgumentException("现有插件是符号链接，请选择普通 CEP extensions 文件夹");
        }
        if (File.Exists(target))
        {
            throw new ArgumentException("安装目标已存在同名文件：" + target);
        }

        Directory.CreateDirectory(root);
        string lockPath = Path.Combine(root, ".smartcut-install.lock");
        try
        {
            using (new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write))
            {
            }
        }
        catch (IOException) when (File.Exists(lockPath))
        {
            throw new InvalidOperationException("此目录有另一项插件安装正在运行：" + lockPath);
        }
        string stage = Path.Combine(root, ".smartcut-stage-" + Guid.NewGuid().ToString("N"));
        string? backup = null;
        bool published = false;
        bool restored = true;
        try
        {
            io.CopyTree(sourcePath, stage);
            if (!SameHashes(io.Hashes(stage), expected))
            {
                throw new InvalidOperationException("复制后的插件哈希校验失败，原插件未修改");
            }
            if (Directory.Exists(target))
            {
                // Backups stay outside extensions so CEP never loads a second copy with the same id.
                string backupRoot = Path.Combine(Path.GetDirectoryName(root) ?? root, "SmartCut-CEP备份", ExtensionId);
                Directory.CreateDirectory(backupRoot);
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_ffffff", CultureInfo.InvariantCulture);
                backup = Path.Combine(backupRoot, stamp + "_" + Guid.NewGuid().ToString("N")[..8]);
                io.Replace(target, backup);
            }
            try
            {
                io.Replace(stage, target);
                published = true;
                if (!SameHashes(io.Hashes(target), expected))
                {
                    throw new InvalidOperationException("安装后的插件哈希校验失败");
                }
            }
            catch (Exception)
            {
                // A failed publish leaves the previous install usable: move the new folder out
                // first, then put the backup back. A user-chosen folder is never deleted.
                try
                {
                    if (published)
                    {
                        io.Replace(target, stage);
                    }
                    if (backup is not null)
                    {
                        io.Replace(backup, target);
                    }
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    restored = false;
                    throw new InvalidOperationException($"安装失败且无法自动恢复，请从备份恢复：{backup}；{rollback.Message}", rollback);
                }
                throw;
            }
        }
        finally
        {
            if (restored && Directory.Exists(stage))
            {
                Directory.Delete(stage, recursive: true);
            }
            try
            {
                File.Delete(lockPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var warnings = new List<string>();
        if (configureDebug)
        {
            try
            {
                warnings.AddRange((registryWriter ?? (() => EnableDebugMode()))() ?? []);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                warnings.Add("插件文件已安装，但 CEP 调试开关设置失败：" + ex.Message);
            }
        }
        return new InstallResult(target, backup, version, expected.Count, warnings);
    }

    /// <summary>shutil.copytree: the folder must not exist yet.</summary>
    public static void CopyTree(string source, string destination)
    {
        if (Directory.Exists(destination))
        {
            throw new IOException("目标已存在：" + destination);
        }
        Directory.CreateDirectory(destination);
        foreach (string folder in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, folder)));
        }
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
        }
    }

    private static string ExpandUser(string path)
    {
        if (path == "~" || path.StartsWith("~\\", StringComparison.Ordinal) || path.StartsWith("~/", StringComparison.Ordinal))
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
        }
        return path;
    }
}
