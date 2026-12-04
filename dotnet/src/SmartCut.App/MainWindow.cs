using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SmartCut.Asr;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Core.Settings;
using SmartCut.Media;
using SmartCut.Pipeline;

namespace SmartCut.App;

/// <summary>
/// The main page: pick a recording, choose mode, keep ratio, audio tracks and output folder,
/// then run the C# rule pipeline with progress and log. Choices are saved to conf\settings.json.
/// </summary>
public sealed class MainWindow : Window
{
    private static readonly string[] VideoPatterns = ["*.mp4", "*.mkv", "*.mov", "*.flv", "*.ts", "*.m2ts", "*.avi", "*.m4v", "*.webm", "*.wmv"];
    private static readonly string[] ModeIds = ["gameplay", "general"];

    private readonly string _home;
    private readonly string _workRoot;
    private readonly TextBox _source = new() { PlaceholderText = "把视频拖进窗口，或点右边的“选择素材”" };
    private readonly ComboBox _mode = new() { MinWidth = 180 };
    private readonly Slider _keep = new() { Minimum = CutStrength.MinKeepPercent, Maximum = CutStrength.MaxKeepPercent, TickFrequency = 1, IsSnapToTickEnabled = true, Width = 300 };
    private readonly TextBlock _keepLabel = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 48 };
    private readonly TextBlock _keepHint = Ui.Hint("");
    private readonly WrapPanel _trackBoxes = new();
    private readonly TextBlock _trackState = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _probe = new() { Content = "检测音轨" };
    private readonly Button _autoTracks = new() { Content = "自动" };
    private readonly RadioButton _mix = new() { Content = "混成一条", GroupName = "audio-output" };
    private readonly RadioButton _separate = new() { Content = "分轨保留", GroupName = "audio-output" };
    private readonly TextBox _outDir = new();
    private readonly TextBlock _outHint = Ui.Hint("");
    private readonly CheckBox _xml = new() { Content = "另存一份 PR 时间轴（FCP7 XML，可在 Premiere 里“导入”）" };
    private readonly CheckBox _burn = new() { Content = "把字幕烧进画面（硬字幕；旁挂字幕照常生成）" };
    private readonly Button _start = new() { Content = "开始剪辑", IsDefault = true, MinWidth = 110 };
    private readonly Button _stop = new() { Content = "停止", IsEnabled = false };
    private readonly Button _reveal = new() { Content = "打开成片位置", IsEnabled = false };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Height = 6 };
    private readonly TextBlock _status = new() { Text = "就绪", TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBox _log = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = Ui.Mono, FontSize = 12 };
    private readonly StringBuilder _logText = new();

    private IReadOnlyList<int>? _tracks;
    private CancellationTokenSource? _running;
    private string? _lastVideo;

    public MainWindow(string home)
    {
        _home = home;
        _workRoot = WorkFolders.Root(home);
        Title = "SmartCut 智能剪辑助手";
        Width = 860;
        Height = 760;
        MinWidth = 640;
        MinHeight = 520;
        FontFamily = Ui.Font;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        AppSettings settings = AppSettings.Load(home);
        _mode.ItemsSource = ModeIds.Select(EditConfig.ModeLabel).ToList();
        _mode.SelectedIndex = Math.Max(0, Array.IndexOf(ModeIds, settings.EditMode));
        _keep.Value = CutStrength.Percent(settings.KeepRatio);
        _tracks = settings.Tracks;
        (settings.MixTracks ? _mix : _separate).IsChecked = true;
        _burn.IsChecked = PyObj.Str(settings["burn_subs"] ?? "0") is "1" or "true" or "True";
        Opened += (_, _) => Log(BridgeLauncher.Start(home));
        _outDir.Text = settings.Text("out_autocut");
        _outDir.PlaceholderText = "留空 = " + Path.Combine(_workRoot, "导出", "<素材名>");

        Content = Build();
        UpdateKeepLabel();
        UpdateOutHint();
        ShowTrackState();

        _keep.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty)
            {
                UpdateKeepLabel();
            }
        };
        _source.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                UpdateOutHint();
            }
        };
        _outDir.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
            {
                UpdateOutHint();
            }
        };
        _probe.Click += async (_, _) => await ProbeTracksAsync();
        _autoTracks.Click += (_, _) =>
        {
            _tracks = null;
            _trackBoxes.Children.Clear();
            ShowTrackState();
        };
        _start.Click += async (_, _) => await StartAsync();
        _stop.Click += (_, _) =>
        {
            _running?.Cancel();
            _status.Text = "正在停止…";
        };
        _reveal.Click += (_, _) => Reveal(_lastVideo);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        Closing += (_, _) => _running?.Cancel();
    }

    private Control Build()
    {
        var pick = new Button { Content = "选择素材" };
        pick.Click += async (_, _) => await PickSourceAsync();
        var browse = new Button { Content = "浏览" };
        browse.Click += async (_, _) => await PickOutDirAsync();
        var settings = new Button { Content = "设置" };
        settings.Click += async (_, _) => await new SettingsWindow(_home).ShowDialog(this);

        var sourceRow = new DockPanel();
        DockPanel.SetDock(pick, Dock.Right);
        sourceRow.Children.Add(pick);
        pick.Margin = new Thickness(8, 0, 0, 0);
        sourceRow.Children.Add(_source);

        var outRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        browse.Margin = new Thickness(8, 0, 0, 0);
        outRow.Children.Add(browse);
        outRow.Children.Add(_outDir);

        var panel = new Button { Content = "安装 PR 插件" };
        panel.Click += async (_, _) => await new PanelInstallWindow(_home).ShowDialog(this);
        var title = new TextBlock { Text = "SmartCut 智能剪辑助手", FontSize = 20, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var tools = Ui.Horizontal(panel, settings);
        DockPanel.SetDock(tools, Dock.Right);
        header.Children.Add(tools);
        header.Children.Add(title);

        var form = new StackPanel { Spacing = 2 };
        form.Children.Add(header);
        form.Children.Add(Ui.Hint("初剪交给设置里的大模型（AI API，或已下载的本地模型）按保留比例挑内容；没有大模型时保留全部台词、只删没人说话的长段。之后按字、整句、波形和画面帧收边，出 1920 宽成片和字幕。"));
        form.Children.Add(Ui.Row("素材", sourceRow));
        form.Children.Add(Ui.Row("剪辑模式", _mode));
        form.Children.Add(Ui.Row("保留比例", Ui.Horizontal(_keep, _keepLabel)));
        form.Children.Add(Ui.Row("", _keepHint));
        form.Children.Add(Ui.Row("音轨", Ui.Horizontal(_probe, _autoTracks, _trackState)));
        form.Children.Add(Ui.Row("", _trackBoxes));
        form.Children.Add(Ui.Row("音频输出", Ui.Horizontal(_mix, _separate)));
        form.Children.Add(Ui.Row("导出到", outRow));
        form.Children.Add(Ui.Row("", _outHint));
        form.Children.Add(Ui.Row("", _xml));
        form.Children.Add(Ui.Row("", _burn));

        var buttons = Ui.Horizontal(_start, _stop, _reveal);
        buttons.Margin = new Thickness(0, 10, 0, 6);
        form.Children.Add(buttons);
        form.Children.Add(_progress);
        form.Children.Add(_status);

        var page = new DockPanel { Margin = new Thickness(20, 16) };
        DockPanel.SetDock(form, Dock.Top);
        page.Children.Add(form);
        _log.Margin = new Thickness(0, 8, 0, 0);
        page.Children.Add(_log);
        return page;
    }

    private void UpdateKeepLabel()
    {
        int percent = (int)Math.Round(_keep.Value);
        _keepLabel.Text = percent + "%";
        double gap = CutStrength.NoDialogueGapSeconds(percent / 100.0);
        _keepHint.Text = $"没人说话超过 {Py.FormatFixed(gap, 1)} 秒的段落会被删掉；台词全部保留，所以成片长度不一定等于这个比例。";
    }

    private void UpdateOutHint()
    {
        string source = (_source.Text ?? "").Trim();
        var probe = AppSettings.Load(_home);
        probe["out_autocut"] = (_outDir.Text ?? "").Trim();
        string folder = probe.ResolveOutDir("out_autocut", source.Length > 0 ? source : "素材.mp4", _workRoot);
        _outHint.Text = "可用 {素材名}、{源目录} 占位。成片会写到：" + folder;
    }

    private void ShowTrackState()
    {
        _trackState.Text = _tracks is null
            ? "自动（去掉静音轨）"
            : "已选第 " + string.Join("、", _tracks) + " 条";
    }

    private async Task PickSourceAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择录像素材",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("视频") { Patterns = VideoPatterns }, FilePickerFileTypes.All],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
        {
            SetSource(path);
        }
    }

    private async Task PickOutDirAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "成片导出到哪个文件夹", AllowMultiple = false });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            _outDir.Text = path;
        }
    }

    private void SetSource(string path)
    {
        bool changed = !string.Equals(path, _source.Text, StringComparison.OrdinalIgnoreCase);
        _source.Text = path;
        if (changed && _trackBoxes.Children.Count > 0)
        {
            // Track checkboxes belong to the previous file.
            _trackBoxes.Children.Clear();
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (_running is not null)
        {
            return;
        }
        var items = e.DataTransfer.TryGetFiles();
        string? path = items?.Select(i => i.TryGetLocalPath()).FirstOrDefault(p => p is not null && File.Exists(p));
        if (path is not null)
        {
            SetSource(path);
        }
    }

    private async Task ProbeTracksAsync()
    {
        string source = (_source.Text ?? "").Trim();
        if (!File.Exists(source))
        {
            _status.Text = "先选一个素材";
            return;
        }
        _probe.IsEnabled = false;
        _status.Text = "正在测各条音轨的电平…";
        try
        {
            List<TrackLevel> levels = await Task.Run(async () =>
            {
                string ffmpeg = await DesktopJob.EnsureFfmpegAsync(_home, Log, _ => { }, CancellationToken.None);
                return TrackLevels.Probe(source, ffmpeg: ffmpeg);
            });
            _trackBoxes.Children.Clear();
            if (levels.Count == 0)
            {
                _status.Text = "这个文件没有音轨";
                return;
            }
            var chosen = _tracks?.ToHashSet() ?? levels.Where(l => !l.Silent).Select(l => l.Ordinal + 1).ToHashSet();
            foreach (TrackLevel level in levels)
            {
                int number = level.Ordinal + 1;
                var box = new CheckBox
                {
                    Content = $"第 {number} 条  {level.Label}  {Py.FormatFixed(level.Db, 1)} dB{(level.Silent ? "（静音）" : "")}",
                    IsChecked = chosen.Contains(number),
                    Tag = number,
                    Margin = new Thickness(0, 0, 16, 0),
                };
                box.IsCheckedChanged += (_, _) => CollectTracks();
                _trackBoxes.Children.Add(box);
            }
            CollectTracks();
            _status.Text = $"共 {levels.Count} 条音轨";
        }
        catch (Exception ex)
        {
            _status.Text = "测音轨失败：" + ex.Message;
        }
        finally
        {
            _probe.IsEnabled = true;
        }
    }

    private void CollectTracks()
    {
        var picked = _trackBoxes.Children.OfType<CheckBox>().Where(b => b.IsChecked == true).Select(b => (int)b.Tag!).ToList();
        _tracks = picked.Count > 0 ? picked : null;
        ShowTrackState();
    }

    private async Task StartAsync()
    {
        string source = (_source.Text ?? "").Trim().Trim('"');
        if (!File.Exists(source))
        {
            _status.Text = "找不到素材文件";
            return;
        }
        var request = new DesktopRequest(
            source,
            Math.Round(_keep.Value) / 100.0,
            ModeIds[Math.Max(0, _mode.SelectedIndex)],
            _tracks,
            _mix.IsChecked == true,
            (_outDir.Text ?? "").Trim(),
            _xml.IsChecked == true,
            _burn.IsChecked == true);

        _running = new CancellationTokenSource();
        CancellationToken cancel = _running.Token;
        SetBusy(true);
        _logText.Clear();
        _log.Text = "";
        _lastVideo = null;
        _status.Text = "正在剪辑…";
        var clock = Stopwatch.StartNew();
        try
        {
            DesktopResult result = await DesktopJob.RunAsync(
                _home,
                request,
                () => AsrModels.Prepare(_home, Log, cancel),
                Log,
                ShowProgress,
                cancel);
            _lastVideo = result.Video;
            _status.Text = $"完成：成片 {Py.FormatFixed(result.Minutes, 1)} 分钟，用时 {Py.FormatFixed(clock.Elapsed.TotalMinutes, 1)} 分钟";
            Log("成片：" + result.Video);
            if (result.Subtitles is not null)
            {
                Log("字幕：" + result.Subtitles);
            }
            if (result.Xml is not null)
            {
                Log("PR 时间轴：" + result.Xml);
            }
            Log("任务报告：" + result.Report);
        }
        catch (OperationCanceledException)
        {
            _status.Text = "已停止";
            Log("已停止。");
        }
        catch (Exception ex)
        {
            _status.Text = "失败：" + ex.Message;
            Log("失败：" + ex);
        }
        finally
        {
            _running.Dispose();
            _running = null;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _start.IsEnabled = !busy;
        _stop.IsEnabled = busy;
        _probe.IsEnabled = !busy;
        _autoTracks.IsEnabled = !busy;
        _reveal.IsEnabled = !busy && _lastVideo is not null && File.Exists(_lastVideo);
        _progress.IsIndeterminate = false;
        _progress.Value = busy ? 0 : _progress.Value;
    }

    private void ShowProgress(double? fraction) => Dispatcher.UIThread.Post(() =>
    {
        if (fraction is { } f)
        {
            _progress.IsIndeterminate = false;
            _progress.Value = Math.Clamp(f, 0, 1);
        }
        else
        {
            _progress.IsIndeterminate = true;
        }
    });

    private void Log(string line) => Dispatcher.UIThread.Post(() =>
    {
        _logText.Append(line).Append('\n');
        if (_logText.Length > 400_000)
        {
            _logText.Remove(0, _logText.Length - 300_000);
        }
        _log.Text = _logText.ToString();
        _log.CaretIndex = _log.Text.Length;
        if (!line.StartsWith(' '))
        {
            _status.Text = line.Length > 120 ? line[..120] + "…" : line;
        }
    });

    private static void Reveal(string? path)
    {
        if (path is null || !File.Exists(path))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }
}
