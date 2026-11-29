using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using SmartCut.Core.Premiere;

namespace SmartCut.Tests;

/// <summary>test_pr_bridge_installer.py, case by case, plus the bundled panel's hashes against Python's tree_hashes.</summary>
public sealed class PanelInstallerTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly string _source;
    private readonly string _targetRoot;

    public PanelInstallerTests()
    {
        _source = Path.Combine(_temp.Path, "source");
        foreach (var (name, content) in new[]
        {
            ("CSXS/manifest.xml", "<ExtensionManifest ExtensionBundleVersion=\"0.5.0\" />"),
            ("index.html", "面板"),
            ("js/main.js", "var version = 5;"),
            ("js/CSInterface.js", "function CSInterface() {}"),
            ("jsx/host.jsx", "function smartcut() {}"),
            ("NOTICE.md", "作者署名"),
        })
        {
            string path = Path.Combine(_source, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }
        _targetRoot = Path.Combine(_temp.Path, "custom CEP", "extensions");
    }

    public void Dispose() => _temp.Dispose();

    private InstallResult Install(InstallIo? io = null) => PanelInstaller.Install(_source, _targetRoot, configureDebug: false, io: io);

    private string MakeOldInstall()
    {
        string target = Path.Combine(_targetRoot, PanelInstaller.ExtensionId);
        PanelInstaller.CopyTree(_source, target);
        File.WriteAllText(Path.Combine(target, "js", "main.js"), "old plugin");
        return target;
    }

    private string[] Leftovers() => Directory.Exists(_targetRoot) ? Directory.GetFileSystemEntries(_targetRoot, ".smartcut-*") : [];

    private static void SameTree(string a, string b) =>
        Assert.True(PanelInstaller.SameHashes(PanelInstaller.TreeHashes(a), PanelInstaller.TreeHashes(b)), $"{a} 和 {b} 内容不同");

    [Fact]
    public void DiscoversUserAndBothSystemCepRoots()
    {
        var env = new Dictionary<string, string>
        {
            ["APPDATA"] = Path.Combine(_temp.Path, "roaming"),
            ["CommonProgramFiles"] = Path.Combine(_temp.Path, "common"),
            ["CommonProgramFiles(x86)"] = Path.Combine(_temp.Path, "common x86"),
        };
        var rows = PanelInstaller.DiscoverTargets(name => env.GetValueOrDefault(name));
        Assert.Equal(3, rows.Count);
        Assert.Equal(Path.Combine(_temp.Path, "roaming", "Adobe", "CEP", "extensions"), rows[0].Root);
        Assert.False(rows[0].System);
        Assert.True(rows[1].System);
        Assert.True(rows[2].System);
        env["CommonProgramFiles(x86)"] = env["CommonProgramFiles"];
        Assert.Equal(2, PanelInstaller.DiscoverTargets(name => env.GetValueOrDefault(name)).Count);
    }

    [Fact]
    public void DiscoversMultiplePremiereVersionsWithoutDuplicates()
    {
        string programFiles = Path.Combine(_temp.Path, "program files");
        foreach (string name in new[] { "Adobe Premiere Pro 2020", "Adobe Premiere Pro 2024", "Adobe Premiere Pro 2026", "Adobe Photoshop 2026" })
        {
            Directory.CreateDirectory(Path.Combine(programFiles, "Adobe", name));
        }
        var rows = PanelInstaller.DiscoverPremiere([programFiles, programFiles]);
        Assert.Equal(new[] { "Adobe Premiere Pro 2020", "Adobe Premiere Pro 2024", "Adobe Premiere Pro 2026" }, rows.Select(r => r.Name));
    }

    [Fact]
    public void PremiereCustomRegistryLocationIsIncludedOnce()
    {
        string folder = Path.Combine(_temp.Path, "custom adobe", "Adobe Premiere Pro 2026");
        Directory.CreateDirectory(folder);
        var row = new PremiereInstall("Adobe Premiere Pro 2026", folder);
        Assert.Equal(new[] { row }, PanelInstaller.DiscoverPremiere([], [row, row]));
    }

    [Fact]
    public void CustomTargetIsInstalledAndVerified()
    {
        InstallResult result = Install();
        Assert.Equal(Path.Combine(_targetRoot, PanelInstaller.ExtensionId), result.Target);
        Assert.Null(result.Backup);
        Assert.Equal("0.5.0", result.Version);
        Assert.Equal(6, result.FileCount);
        SameTree(_source, result.Target);
        TargetState state = PanelInstaller.InspectTarget(_targetRoot, _source);
        Assert.True(state.Installed);
        Assert.True(state.Matches);
        Assert.Equal("0.5.0", state.Version);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void UpdatesOnlyThePanelAndKeepsTheOldFilesInABackup()
    {
        string target = MakeOldInstall();
        var old = PanelInstaller.TreeHashes(target);
        string other = Path.Combine(_targetRoot, "unrelated.plugin");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "keep.txt"), "do not touch");

        InstallResult result = Install();

        Assert.NotNull(result.Backup);
        Assert.True(PanelInstaller.SameHashes(old, PanelInstaller.TreeHashes(result.Backup)));
        Assert.False(result.Backup.StartsWith(_targetRoot, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(Path.Combine(Path.GetDirectoryName(_targetRoot)!, "SmartCut-CEP备份", PanelInstaller.ExtensionId), Path.GetDirectoryName(result.Backup));
        Assert.Equal("do not touch", File.ReadAllText(Path.Combine(other, "keep.txt")));
        SameTree(_source, target);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void CopyFailureKeepsTheExistingInstall()
    {
        string target = MakeOldInstall();
        var old = PanelInstaller.TreeHashes(target);
        var io = new InstallIo { CopyTree = (_, _) => throw new UnauthorizedAccessException("denied") };
        Assert.Throws<UnauthorizedAccessException>(() => Install(io));
        Assert.True(PanelInstaller.SameHashes(old, PanelInstaller.TreeHashes(target)));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void StagingHashFailureKeepsTheExistingInstall()
    {
        string target = MakeOldInstall();
        var old = PanelInstaller.TreeHashes(target);
        var io = new InstallIo
        {
            Hashes = path => Path.GetFileName(path).StartsWith(".smartcut-stage-", StringComparison.Ordinal)
                ? new Dictionary<string, string> { ["corrupt"] = "hash" }
                : PanelInstaller.TreeHashes(path),
        };
        var error = Assert.Throws<InvalidOperationException>(() => Install(io));
        Assert.Contains("哈希校验失败", error.Message);
        Assert.True(PanelInstaller.SameHashes(old, PanelInstaller.TreeHashes(target)));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void PublishPermissionFailureRestoresTheOldInstall()
    {
        string target = MakeOldInstall();
        var old = PanelInstaller.TreeHashes(target);
        var io = new InstallIo
        {
            Replace = (from, to) =>
            {
                if (Path.GetFileName(from).StartsWith(".smartcut-stage-", StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException("publish denied");
                }
                Directory.Move(from, to);
            },
        };
        Assert.Throws<UnauthorizedAccessException>(() => Install(io));
        Assert.True(PanelInstaller.SameHashes(old, PanelInstaller.TreeHashes(target)));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void FinalHashFailureRestoresTheOldInstall()
    {
        string target = MakeOldInstall();
        var old = PanelInstaller.TreeHashes(target);
        var io = new InstallIo
        {
            Hashes = path => string.Equals(path, target, StringComparison.OrdinalIgnoreCase)
                ? new Dictionary<string, string> { ["corrupt"] = "hash" }
                : PanelInstaller.TreeHashes(path),
        };
        var error = Assert.Throws<InvalidOperationException>(() => Install(io));
        Assert.Contains("哈希校验失败", error.Message);
        Assert.True(PanelInstaller.SameHashes(old, PanelInstaller.TreeHashes(target)));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void RegistryProblemKeepsVerifiedFilesAndWarns()
    {
        InstallResult result = PanelInstaller.Install(_source, _targetRoot,
            registryWriter: () => throw new UnauthorizedAccessException("HKCU denied"));
        Assert.True(Directory.Exists(result.Target));
        Assert.Contains("调试开关设置失败", result.Warnings[0]);
    }

    [Fact]
    public void DebugModeWritesOnlyCurrentUserCsxs8To12()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        string parent = @"Software\SmartCutTest-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.Empty(PanelInstaller.EnableDebugMode(parent + @"\CSXS.{0}"));
            using RegistryKey key = Registry.CurrentUser.OpenSubKey(parent)!;
            Assert.Equal(new[] { "CSXS.10", "CSXS.11", "CSXS.12", "CSXS.8", "CSXS.9" }, key.GetSubKeyNames().Order(StringComparer.Ordinal));
            foreach (string name in key.GetSubKeyNames())
            {
                using RegistryKey child = key.OpenSubKey(name)!;
                Assert.Equal("1", child.GetValue("PlayerDebugMode"));
                Assert.Equal(RegistryValueKind.String, child.GetValueKind("PlayerDebugMode"));
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(parent, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void InvalidSourceAndRecursiveDestinationAreRejected()
    {
        Assert.Throws<DirectoryNotFoundException>(() => PanelInstaller.Install(Path.Combine(_temp.Path, "missing"), _targetRoot, false));
        Assert.Throws<ArgumentException>(() => PanelInstaller.Install(_source, Path.Combine(_source, "nested"), false));
        Assert.Throws<ArgumentException>(() => PanelInstaller.Install(_source, "", false));
        Assert.Throws<ArgumentException>(() => PanelInstaller.Install(_source, Path.GetPathRoot(_targetRoot)!, false));
        Assert.False(Directory.Exists(_targetRoot));
    }

    [Fact]
    public void ExistingInstallLockIsNotRemovedOrOverwritten()
    {
        Directory.CreateDirectory(_targetRoot);
        string lockPath = Path.Combine(_targetRoot, ".smartcut-install.lock");
        File.WriteAllText(lockPath, "another installer");
        var error = Assert.Throws<InvalidOperationException>(() => Install());
        Assert.Contains("另一项插件安装", error.Message);
        Assert.Equal("another installer", File.ReadAllText(lockPath));
    }

    [Fact]
    public void MissingCsInterfaceRejectsTheIncompletePanelBeforeInstalling()
    {
        File.Delete(Path.Combine(_source, "js", "CSInterface.js"));
        var error = Assert.Throws<FileNotFoundException>(() => Install());
        Assert.Contains("CSInterface", error.Message);
        Assert.False(Directory.Exists(_targetRoot));
    }

    [Fact]
    public void MissingOrBrokenManifestIsReportedByInspection()
    {
        Assert.False(PanelInstaller.InspectTarget(_targetRoot).Installed);
        string target = MakeOldInstall();
        File.WriteAllText(Path.Combine(target, "CSXS", "manifest.xml"), "broken");
        Assert.NotEqual("", PanelInstaller.InspectTarget(_targetRoot).Error);
    }

    [Fact]
    public void BundledPanelInstallsAndHashesLikePython()
    {
        string? repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO");
        string? python = Environment.GetEnvironmentVariable("SMARTCUT_PYTHON");
        if (string.IsNullOrEmpty(repo) || string.IsNullOrEmpty(python))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_PYTHON 和 SMARTCUT_REPO");
            return;
        }
        string panel = PanelInstaller.ExtensionSource(repo);
        InstallResult result = PanelInstaller.Install(panel, _targetRoot, configureDebug: false);
        Assert.Equal(PanelInstaller.ManifestVersion(panel), result.Version);
        SameTree(panel, result.Target);

        var info = new ProcessStartInfo(python) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("import json, sys; sys.path.insert(0, sys.argv[1]); import pr_bridge_installer as i; print(json.dumps(i.tree_hashes(sys.argv[2])))");
        info.ArgumentList.Add(repo);
        info.ArgumentList.Add(result.Target);
        info.Environment["PYTHONUTF8"] = "1";
        using Process process = Process.Start(info)!;
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stderr);
        var theirs = JsonSerializer.Deserialize<Dictionary<string, string>>(stdout)!;
        Assert.True(PanelInstaller.SameHashes(theirs, PanelInstaller.TreeHashes(result.Target)));
        Assert.Equal(result.FileCount, theirs.Count);
    }
}
