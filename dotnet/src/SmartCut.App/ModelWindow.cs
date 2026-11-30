using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SmartCut.Core;
using SmartCut.Core.Llm;
using SmartCut.Llm;

namespace SmartCut.App;

/// <summary>
/// cards_ui.ModelDialog: the local model tiers — downloaded or not, which one is in use —
/// with download (resumable), use and delete, and a recommendation from the graphics card;
/// plus the llama.cpp runtime (setup_llm) the local model runs in.
/// </summary>
public sealed class ModelWindow : Window
{
    private readonly string _home;
    private readonly LocalModels _models;
    private readonly StackPanel _list = new() { Spacing = 6 };
    private readonly List<RadioButton> _choices = [];
    private readonly Button _download = new() { Content = "下载" };
    private readonly Button _stop = new() { Content = "停止", IsVisible = false };
    private readonly Button _use = new() { Content = "使用这个", IsDefault = true };
    private readonly Button _delete = new() { Content = "删除" };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Height = 6 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _runtime = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _runtimeButton = new() { Content = "下载运行库" };
    private readonly bool _hasGpu;
    private readonly string _gpuLine;
    private readonly ModelTier _recommended;
    private CancellationTokenSource? _running;
    private DateTime _deleteArmed = DateTime.MinValue;

    public ModelWindow(string home)
    {
        _home = home;
        _models = new LocalModels(home);
        Title = "本地模型档位";
        Width = 720;
        Height = 600;
        FontFamily = Ui.Font;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        GpuInfo? gpu = GpuInfo.Detect();
        _hasGpu = gpu is not null;
        _recommended = GpuInfo.Recommend(gpu);
        _gpuLine = gpu is null
            ? $"没读到 NVIDIA 显卡信息，建议先用{_recommended.Name}（也能用 CPU 跑，只是慢）。"
            : $"你的显卡：{gpu.Name} · 共 {Py.FormatFixed(gpu.MemoryGb, 1)} GB 显存，推荐{_recommended.Name}。";

        Content = Build();
        Refresh(selectTier: null);
        RefreshRuntime();
        _runtimeButton.Click += async (_, _) => await RuntimeAsync();

        _download.Click += async (_, _) => await DownloadAsync();
        _stop.Click += (_, _) => _running?.Cancel();
        _use.Click += (_, _) => Use();
        _delete.Click += (_, _) => Delete();
        Closing += (_, _) => _running?.Cancel();
    }

    private Control Build()
    {
        var close = new Button { Content = "关闭", IsCancel = true };
        close.Click += (_, _) => Close();
        var left = Ui.Horizontal(_delete);
        var right = Ui.Horizontal(close, _stop, _download, _use);
        var foot = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(left, Dock.Left);
        foot.Children.Add(left);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        foot.Children.Add(right);

        var top = new StackPanel { Spacing = 4 };
        top.Children.Add(Ui.Hint(_gpuLine + "\n这些模型都在本机跑，不联网、不上传素材。档位越高判断越准，但占显存和硬盘。只需要一个，所有本地岗位统一使用。"));
        var runtimeRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(_runtimeButton, Dock.Right);
        runtimeRow.Children.Add(_runtimeButton);
        runtimeRow.Children.Add(_runtime);
        top.Children.Add(runtimeRow);

        var bottom = new StackPanel { Spacing = 4 };
        bottom.Children.Add(_progress);
        bottom.Children.Add(_status);
        bottom.Children.Add(foot);

        var page = new DockPanel { Margin = new Thickness(20, 14) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        page.Children.Add(top);
        page.Children.Add(bottom);
        page.Children.Add(new ScrollViewer { Content = _list, Margin = new Thickness(0, 8) });
        return page;
    }

    private string? SelectedTier => _choices.FirstOrDefault(c => c.IsChecked == true)?.Tag as string;

    private void Refresh(string? selectTier)
    {
        string active = LocalModelConfig.ActiveTier(_home);
        foreach (ModelTier tier in _models.Tiers)
        {
            _models.Repair(tier.Tier);
        }
        string keep = selectTier ?? SelectedTier ?? active;
        _list.Children.Clear();
        _choices.Clear();
        foreach (ModelTier tier in _models.Tiers)
        {
            bool have = _models.Downloaded(tier.Tier);
            string state;
            if (have)
            {
                state = $"已下载 {Py.FormatFixed(_models.SizeGb(tier.Tier), 1)} GB";
            }
            else if (_models.PartGb(tier.Tier) is > 0.0 and var part)
            {
                state = $"下载未完成 {Py.FormatFixed(part, 1)} / {Py.FormatFixed(tier.SizeGb, 1)} GB（{Py.FormatFixed(part / tier.SizeGb * 100, 0)}%）——点下载接着下";
            }
            else
            {
                state = $"未下载（约 {Py.FormatFixed(tier.SizeGb, 1)} GB）";
            }
            string mark = tier.Tier == active ? (have ? "★ 正在使用  " : "· 已选但未下载  ") : "";
            string recommend = tier.Tier == _recommended.Tier ? "  （推荐）" : "";
            var choice = new RadioButton
            {
                GroupName = "tier",
                Tag = tier.Tier,
                IsChecked = tier.Tier == keep,
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = $"{mark}{tier.Name}{recommend}    {state}", FontWeight = FontWeight.SemiBold },
                        Ui.Hint($"显存约 {Py.FormatFixed(tier.VramGb, 1)} GB（{(tier.Measured ? "实测" : "估算")}）· {tier.Speed}"),
                        Ui.Hint(tier.Note),
                    },
                },
            };
            _choices.Add(choice);
            _list.Children.Add(new Border { Padding = new Thickness(8, 6), Child = choice });
        }
        if (_choices.All(c => c.IsChecked != true) && _choices.Count > 0)
        {
            _choices[0].IsChecked = true;
        }
    }

    private async Task DownloadAsync()
    {
        if (SelectedTier is not { } tier)
        {
            return;
        }
        if (_models.Downloaded(tier))
        {
            _status.Text = "这个档位已经下载好了";
            return;
        }
        _models.Repair(tier);
        _running = new CancellationTokenSource();
        SetBusy(true);
        _status.Text = "正在连接下载源…";
        var progress = new Progress<(double DoneMb, double TotalMb)>(p =>
        {
            if (p.TotalMb > 0)
            {
                _progress.Value = p.DoneMb / p.TotalMb;
                _status.Text = $"下载中：{(long)p.DoneMb} MB / {(long)p.TotalMb} MB";
            }
            else
            {
                _status.Text = "这个源没下成，换下一个源…";
            }
        });
        try
        {
            await Task.Run(() => _models.DownloadAsync(tier, progress, cancel: _running.Token));
            _status.Text = "下载完成，可以点“使用这个”";
            _progress.Value = 1;
        }
        catch (OperationCanceledException)
        {
            _status.Text = "已停止；再点下载会接着下";
        }
        catch (Exception ex)
        {
            _status.Text = "下载失败：" + (ex.Message.Length > 160 ? ex.Message[..160] : ex.Message);
        }
        finally
        {
            _running.Dispose();
            _running = null;
            SetBusy(false);
            Refresh(tier);
        }
    }

    private void RefreshRuntime()
    {
        bool installed = LlamaRuntime.Installed(_home);
        long mb = LlamaRuntime.Needed(_hasGpu).Sum(a => a.Size) / 1048576;
        _runtime.Text = installed
            ? $"llama.cpp 运行库（{LlamaRuntime.Tag}）：已安装，模型剪辑会用它在本机跑所选档位。"
            : $"llama.cpp 运行库（{LlamaRuntime.Tag}）：未安装。本地模型要靠它运行，约 {mb} MB{(_hasGpu ? "（含 CUDA 版）" : "（仅 CPU 版）")}。";
        _runtimeButton.IsVisible = !installed;
    }

    private async Task RuntimeAsync()
    {
        _running = new CancellationTokenSource();
        SetBusy(true);
        _status.Text = "正在下载 llama.cpp 运行库…";
        var progress = new Progress<(string File, long Done, long Total)>(p =>
        {
            if (p.Total > 0)
            {
                _progress.Value = p.Done / (double)p.Total;
                _status.Text = $"{p.File}：{p.Done / 1048576} MB / {p.Total / 1048576} MB";
            }
        });
        var lines = new List<string>();
        try
        {
            bool ok = await Task.Run(() => LlamaRuntime.EnsureAsync(_home, lines.Add, progress, cuda: _hasGpu, cancel: _running.Token));
            _status.Text = ok ? "运行库已就绪" : "运行库没装好：" + (lines.LastOrDefault() ?? "");
        }
        catch (OperationCanceledException)
        {
            _status.Text = "已停止下载运行库";
        }
        catch (Exception ex)
        {
            _status.Text = "运行库下载失败：" + (ex.Message.Length > 160 ? ex.Message[..160] : ex.Message);
        }
        finally
        {
            _running.Dispose();
            _running = null;
            SetBusy(false);
            RefreshRuntime();
        }
    }

    private void SetBusy(bool busy)
    {
        _runtimeButton.IsEnabled = !busy;
        _download.IsEnabled = !busy;
        _use.IsEnabled = !busy;
        _delete.IsEnabled = !busy;
        _stop.IsVisible = busy;
        foreach (RadioButton choice in _choices)
        {
            choice.IsEnabled = !busy;
        }
    }

    private void Use()
    {
        if (SelectedTier is not { } tier || _models.Info(tier) is not { } info)
        {
            return;
        }
        if (!_models.Downloaded(tier))
        {
            _status.Text = "先下载这个档位再用。";
            return;
        }
        try
        {
            LocalModelConfig.Select(_home, tier, info.File);
            _status.Text = $"已切换：字幕、分析、编剧、剪辑和导演全流程统一使用{info.Name}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = "写不进 conf\\llm.json：" + ex.Message;
        }
        Refresh(tier);
    }

    private void Delete()
    {
        if (SelectedTier is not { } tier || (!_models.Downloaded(tier) && _models.PartGb(tier) <= 0))
        {
            return;
        }
        if (DateTime.UtcNow - _deleteArmed > TimeSpan.FromSeconds(5))
        {
            _deleteArmed = DateTime.UtcNow;
            _status.Text = "删掉这个档位的模型文件？下次要用得重新下载。5 秒内再点一次“删除”确认。";
            return;
        }
        _deleteArmed = DateTime.MinValue;
        try
        {
            _models.Delete(tier);
            _status.Text = "已删除";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _status.Text = "删除失败：" + ex.Message;
        }
        Refresh(tier);
    }
}
