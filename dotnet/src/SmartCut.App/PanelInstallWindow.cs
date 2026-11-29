using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SmartCut.Core.Premiere;

namespace SmartCut.App;

/// <summary>pr_bridge_installer's dialog: where CEP panels can go, what is installed there, and install / update.</summary>
public sealed class PanelInstallWindow : Window
{
    private readonly string _source;
    private readonly TextBlock _sourceLine = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _premiereLine = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _targets = new() { Spacing = 4 };
    private readonly TextBox _target = new();
    private readonly TextBlock _targetHint = Ui.Hint("");
    private readonly TextBox _log = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 130, FontFamily = Ui.Mono, FontSize = 12 };
    private readonly Button _install = new() { Content = "安装 / 更新插件", IsDefault = true };
    private List<ExtensionTarget> _found = [];

    public PanelInstallWindow(string home)
    {
        _source = PanelInstaller.ExtensionSource(home);
        Title = "安装 / 更新 Premiere 工程插件";
        Width = 780;
        Height = 640;
        FontFamily = Ui.Font;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = Build();
        Rescan();
        _target.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                ShowTargetHint();
            }
        };
        _install.Click += async (_, _) => await InstallAsync();
    }

    private Control Build()
    {
        var browse = new Button { Content = "浏览…" };
        browse.Click += async (_, _) => await BrowseAsync();
        var targetRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        browse.Margin = new Thickness(8, 0, 0, 0);
        targetRow.Children.Add(browse);
        targetRow.Children.Add(_target);

        var rescan = new Button { Content = "重新检测" };
        rescan.Click += (_, _) => Rescan();
        var close = new Button { Content = "关闭", IsCancel = true };
        close.Click += (_, _) => Close();
        var right = Ui.Horizontal(_install, close);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        var foot = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(rescan, Dock.Left);
        foot.Children.Add(rescan);
        foot.Children.Add(right);

        var form = new StackPanel { Spacing = 6, Margin = new Thickness(20, 14) };
        form.Children.Add(new TextBlock { Text = "Premiere 工程插件", FontSize = 20, FontWeight = FontWeight.SemiBold });
        form.Children.Add(Ui.Hint("支持 PR 2020 及之后仍提供 CEP 的版本。字幕轨能力自动检测；旧版会导入简繁 SRT，工程仍可继续编辑。"));
        form.Children.Add(_sourceLine);
        form.Children.Add(_premiereLine);
        form.Children.Add(Ui.Heading("CEP 目录"));
        form.Children.Add(_targets);
        form.Children.Add(new TextBlock { Text = "安装到 CEP extensions 文件夹" });
        form.Children.Add(targetRow);
        form.Children.Add(_targetHint);
        form.Children.Add(_log);
        form.Children.Add(Ui.Hint("安装会先复制并校验，再备份旧版和切换；不会关闭 Premiere。已打开的 Premiere 需要手动重启，再从“窗口 → 扩展（旧版）”打开“智能剪辑桥”。"));
        form.Children.Add(foot);
        return new ScrollViewer { Content = form };
    }

    private void Rescan()
    {
        string current = (_target.Text ?? "").Trim();
        _found = PanelInstaller.DiscoverTargets();
        try
        {
            _sourceLine.Text = $"随软件提供的插件：v{PanelInstaller.ManifestVersion(_source)} · {_source}";
            _install.IsEnabled = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            _sourceLine.Text = "插件源文件不可用：" + ex.Message;
            _install.IsEnabled = false;
        }
        var premieres = PanelInstaller.DiscoverPremiere();
        _premiereLine.Text = "检测到的 Premiere：" + (premieres.Count > 0 ? string.Join("、", premieres.Select(p => p.Name)) : "常见目录中未发现，可继续安装到用户 CEP 目录");
        _targets.Children.Clear();
        foreach (ExtensionTarget target in _found)
        {
            TargetState state = PanelInstaller.InspectTarget(target.Root, Directory.Exists(_source) ? _source : null);
            string text = state.Error.Length > 0 ? "需修复 / 权限受限"
                : state.Matches ? $"v{state.Version} · 已是当前版"
                : state.Installed ? $"v{state.Version} · 可更新"
                : "未安装";
            var pick = new Button
            {
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = $"{target.Label}    {text}", FontWeight = FontWeight.SemiBold },
                        Ui.Hint(target.Root),
                    },
                },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            ToolTip.SetTip(pick, state.Error.Length > 0 ? state.Error : text);
            pick.Click += (_, _) => _target.Text = target.Root;
            _targets.Children.Add(pick);
        }
        _target.Text = current.Length > 0 ? current : _found.FirstOrDefault()?.Root ?? "";
        ShowTargetHint();
    }

    private void ShowTargetHint()
    {
        string value = (_target.Text ?? "").Trim();
        if (value.Length == 0)
        {
            _targetHint.Text = "请选择安装目录";
            return;
        }
        bool system = _found.Any(t => t.System && string.Equals(Path.GetFullPath(t.Root), SafeFull(value), StringComparison.OrdinalIgnoreCase));
        _targetHint.Text = $"插件位置：{Path.Combine(value, PanelInstaller.ExtensionId)}\n"
            + (system ? "系统目录可能需要管理员权限；推荐选择当前用户目录。" : "当前用户目录通常无需管理员权限。");
    }

    private static string SafeFull(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private async Task BrowseAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择 CEP extensions 文件夹", AllowMultiple = false });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            if (string.Equals(Path.GetFileName(path.TrimEnd('\\', '/')), PanelInstaller.ExtensionId, StringComparison.OrdinalIgnoreCase))
            {
                path = Path.GetDirectoryName(path.TrimEnd('\\', '/')) ?? path;
            }
            _target.Text = path;
        }
    }

    private void Log(string line) => _log.Text = (_log.Text ?? "") + line + "\n";

    private async Task InstallAsync()
    {
        string value = (_target.Text ?? "").Trim();
        if (value.Length == 0)
        {
            Log("先选择 CEP extensions 文件夹。");
            return;
        }
        _install.IsEnabled = false;
        Log("正在复制、校验并安装…");
        try
        {
            InstallResult result = await Task.Run(() => PanelInstaller.Install(_source, value));
            Log($"已安装 v{result.Version}，{result.FileCount} 个文件校验通过。\n位置：{result.Target}");
            if (result.Backup is not null)
            {
                Log("旧版备份：" + result.Backup);
            }
            Log(result.Warnings.Count > 0 ? string.Join("\n", result.Warnings) : "已设置当前用户 CSXS.8–12 调试开关。");
            Log("安装完成。请手动重启 Premiere 后打开智能剪辑桥。");
            Rescan();
        }
        catch (UnauthorizedAccessException ex)
        {
            Log($"权限不足，旧插件已保留或恢复：{ex.Message}\n请改选“当前用户”CEP 目录，或以管理员权限运行。");
        }
        catch (Exception ex)
        {
            Log("安装未完成：" + ex.Message);
        }
        finally
        {
            _install.IsEnabled = true;
        }
    }
}
