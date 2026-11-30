using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using SmartCut.Asr;
using SmartCut.Core.Net;
using SmartCut.Core.Settings;

namespace SmartCut.App;

/// <summary>
/// Settings: the language-model provider (shared with the Python app; the API key is stored
/// encrypted for this Windows account), the speech model and the work folder.
/// </summary>
public sealed class SettingsWindow : Window
{
    private readonly string _home;
    private readonly AppSettings _settings;
    private readonly ComboBox _provider = new() { MinWidth = 240 };
    private readonly TextBox _baseUrl = new();
    private readonly TextBox _apiKey = new() { PasswordChar = '•', PlaceholderText = "服务要求时填写；加密保存在本机，不会出现在日志里" };
    private readonly CheckBox _showKey = new() { Content = "显示" };
    private readonly TextBox _model = new() { PlaceholderText = "例如 deepseek-chat" };
    private readonly NumericUpDown _timeout = new() { Minimum = AiProviders.MinTimeout, Maximum = AiProviders.MaxTimeout, Increment = 5, FormatString = "0", Width = 140 };
    private readonly TextBlock _asrState = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Button _asrDownload = new() { Content = "现在下载" };
    private readonly TextBlock _error = new() { Foreground = Avalonia.Media.Brushes.Firebrick, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private string _shownProvider;

    public SettingsWindow(string home)
    {
        _home = home;
        _settings = AppSettings.Load(home);
        Title = "设置";
        Width = 640;
        Height = 560;
        FontFamily = Ui.Font;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _provider.ItemsSource = AiProviders.All.Select(p => p.Label).ToList();
        _shownProvider = _settings.LlmProvider;
        _provider.SelectedIndex = IndexOf(_shownProvider);
        _baseUrl.Text = _settings.LlmBaseUrl.Length > 0 ? _settings.LlmBaseUrl : AiProviders.DefaultBaseUrl(_shownProvider);
        _apiKey.Text = _settings.ApiKey;
        _model.Text = _settings.LlmModel;
        _timeout.Value = _settings.LlmTimeout;

        Content = Build();
        SyncProvider();
        ShowAsrState();

        _provider.SelectionChanged += (_, _) => SyncProvider();
        _showKey.IsCheckedChanged += (_, _) => _apiKey.RevealPassword = _showKey.IsChecked == true;
        _asrDownload.Click += async (_, _) => await DownloadAsrAsync();
    }

    private static int IndexOf(string provider) =>
        Math.Max(0, AiProviders.All.ToList().FindIndex(p => p.Id == provider));

    private string SelectedProvider => AiProviders.All[Math.Max(0, _provider.SelectedIndex)].Id;

    private Control Build()
    {
        var keyRow = new DockPanel();
        DockPanel.SetDock(_showKey, Dock.Right);
        _showKey.Margin = new Thickness(8, 0, 0, 0);
        keyRow.Children.Add(_showKey);
        keyRow.Children.Add(_apiKey);

        string workRoot = WorkFolders.Root(_home);
        var openWork = new Button { Content = "打开" };
        openWork.Click += (_, _) => Open(workRoot);
        var workRow = new DockPanel();
        DockPanel.SetDock(openWork, Dock.Right);
        openWork.Margin = new Thickness(8, 0, 0, 0);
        workRow.Children.Add(openWork);
        workRow.Children.Add(new TextBlock { Text = workRoot, VerticalAlignment = VerticalAlignment.Center, TextWrapping = Avalonia.Media.TextWrapping.Wrap });

        var save = new Button { Content = "保存", IsDefault = true, MinWidth = 90 };
        save.Click += (_, _) => Save();
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 90 };
        cancel.Click += (_, _) => Close();
        var buttons = Ui.Horizontal(save, cancel);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 12, 0, 0);

        var form = new StackPanel { Spacing = 2, Margin = new Thickness(20, 12) };
        form.Children.Add(Ui.Heading("智能剪辑模型"));
        form.Children.Add(Ui.Hint("和 Python 版共用这份设置。选了 AI API，初剪就交给它；选“本地模型”时用“本地模型档位”里下载的模型，没下载就按规则剪。"));
        form.Children.Add(Ui.Row("提供方", _provider));
        form.Children.Add(Ui.Row("接口地址", _baseUrl));
        form.Children.Add(Ui.Row("API Key", keyRow));
        form.Children.Add(Ui.Row("模型名", _model));
        form.Children.Add(Ui.Row("超时（秒）", _timeout));
        var localModels = new Button { Content = "本地模型档位…" };
        localModels.Click += async (_, _) => await new ModelWindow(_home).ShowDialog(this);
        form.Children.Add(Ui.Row("本地模型", Ui.Horizontal(localModels, Ui.Hint("提供方选“本地模型”时用；在这里下载、切换。"))));
        form.Children.Add(Ui.Heading("语音识别"));
        form.Children.Add(Ui.Row("模型", Ui.Horizontal(_asrDownload, _asrState)));
        form.Children.Add(Ui.Heading("工作目录"));
        form.Children.Add(Ui.Hint("索引、默认导出和中间文件都放这里。"));
        form.Children.Add(workRow);
        form.Children.Add(_error);
        form.Children.Add(buttons);
        return new ScrollViewer { Content = form };
    }

    /// <summary>cards_ui._sync_llm_provider: local disables the API fields; picking a provider fills in its address when the old one was a default.</summary>
    private void SyncProvider()
    {
        string provider = SelectedProvider;
        string current = (_baseUrl.Text ?? "").Trim();
        if (provider != _shownProvider && (current.Length == 0 || current == AiProviders.DefaultBaseUrl(_shownProvider)))
        {
            _baseUrl.Text = AiProviders.DefaultBaseUrl(provider);
        }
        _shownProvider = provider;
        bool remote = AiProviders.IsRemote(provider);
        foreach (Control field in new Control[] { _baseUrl, _apiKey, _showKey, _model, _timeout })
        {
            field.IsEnabled = remote;
        }
    }

    private void ShowAsrState()
    {
        string folder = AsrModels.Folder(_home);
        bool ready = AsrModels.SenseVoice.All(f => PinnedDownloader.Verified(Path.Combine(folder, f.RelativePath), f.Size, f.Sha256));
        _asrState.Text = ready
            ? "SenseVoice Small（int8）已就绪：" + folder
            : "SenseVoice Small（int8），约 240 MB，第一次剪辑时会自动下载";
        _asrDownload.IsVisible = !ready;
    }

    private async Task DownloadAsrAsync()
    {
        _asrDownload.IsEnabled = false;
        _asrState.Text = "正在下载…";
        var progress = new Progress<(string File, long Done, long Total)>(p =>
            _asrState.Text = p.Total > 0 ? $"正在下载 {Path.GetFileName(p.File)}：{p.Done * 100 / p.Total}%" : "正在下载…");
        bool ok = await Task.Run(() => PinnedDownloader.EnsureAsync(AsrModels.Folder(_home), AsrModels.SenseVoice, null, progress));
        _asrDownload.IsEnabled = true;
        if (ok)
        {
            ShowAsrState();
        }
        else
        {
            _asrState.Text = "下载失败，请检查网络后重试";
        }
    }

    private void Save()
    {
        string provider = SelectedProvider;
        string baseUrl = (_baseUrl.Text ?? "").Trim();
        string model = (_model.Text ?? "").Trim();
        if (AppSettings.ValidateApi(provider, baseUrl, model) is { } problem)
        {
            _error.Text = "设置未保存：" + problem;
            return;
        }
        _settings.LlmProvider = provider;
        _settings.LlmBaseUrl = baseUrl;
        _settings.LlmModel = model;
        _settings.LlmTimeout = (int)(_timeout.Value ?? AiProviders.DefaultTimeout);
        try
        {
            _settings.ApiKey = (_apiKey.Text ?? "").Trim();
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or System.Security.Cryptography.CryptographicException)
        {
            _error.Text = "API Key 加密失败：" + ex.Message;
            return;
        }
        if (!_settings.TrySave(out string? error))
        {
            _error.Text = $"写不进 {_settings.FilePath}：{error}";
            return;
        }
        Close();
    }

    private static void Open(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
        }
    }
}
