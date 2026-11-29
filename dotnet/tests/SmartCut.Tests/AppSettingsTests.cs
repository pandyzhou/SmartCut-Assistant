using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SmartCut.Core.Settings;
using SmartCut.Pipeline;

namespace SmartCut.Tests;

/// <summary>conf\settings.json as the desktop app reads and writes it, checked against the Python app's rules.</summary>
public class AppSettingsTests
{
    private static string Write(TempFolder folder, string json)
    {
        string conf = Path.Combine(folder.Path, "conf");
        Directory.CreateDirectory(conf);
        File.WriteAllText(Path.Combine(conf, "settings.json"), json, new UTF8Encoding(false));
        return folder.Path;
    }

    [Fact]
    public void MissingFileGivesThePythonDefaults()
    {
        using var folder = new TempFolder();
        AppSettings settings = AppSettings.Load(folder.Path);
        Assert.Equal(0.75, settings.KeepRatio);
        Assert.Equal("gameplay", settings.EditMode);
        Assert.Null(settings.Tracks);
        Assert.True(settings.MixTracks);
        Assert.Equal("local", settings.LlmProvider);
        Assert.Equal(120, settings.LlmTimeout);
        Assert.Equal("", settings.ApiKey);
        Assert.False(settings.InFile("mix_mode"));
        Assert.Equal(AppSettings.Defaults.Select(p => p.Key), settings.Values.Keys);
    }

    [Fact]
    public void LoadFollowsCardsUiTypeRulesAndKeepsUnknownKeys()
    {
        using var folder = new TempFolder();
        string home = Write(folder, """
            {"thumbs": 1, "keep_ratio": 45, "llm_api_timeout": 211, "edit_mode": "general",
             "autocut_tracks": " 3, x, 1,3,0 ", "mix_mode": "tracks", "model": "large-v3",
             "extra": [1, 2], "card_max": "60"}
            """);
        AppSettings settings = AppSettings.Load(home);
        Assert.Equal("0", settings["thumbs"]);          // not a string: ignored, as in Python
        Assert.Equal(0.45, settings.KeepRatio);           // 45 means 45 %
        Assert.Equal(211, settings.LlmTimeout);
        Assert.Equal("general", settings.EditMode);
        Assert.Equal(new[] { 3, 1 }, settings.Tracks!);
        Assert.False(settings.MixTracks);
        Assert.True(settings.InFile("mix_mode"));
        Assert.Equal("large-v3", settings.Text("model"));
        Assert.Equal("60", settings.Text("card_max"));

        settings.KeepRatio = 0.666;
        settings.Tracks = [2, 4];
        Assert.True(settings.Save());
        AppSettings again = AppSettings.Load(home);
        Assert.Equal(0.67, again["keep_ratio"]);
        Assert.Equal("medium", again["cut_level"]);
        Assert.Equal("2,4", again["autocut_tracks"]);
        Assert.Equal(new object?[] { 1L, 2L }, (List<object?>)again["extra"]!);    // unknown keys survive, whatever their type
        Assert.False(File.Exists(settings.FilePath + ".tmp"));
    }

    [Fact]
    public void SavedFileIsJsonDumpIndentTwoWithChineseKept()
    {
        using var folder = new TempFolder();
        AppSettings settings = AppSettings.Load(folder.Path);
        settings["out_autocut"] = "D:\\成片\\{素材名}";
        Assert.True(settings.Save());
        string raw = File.ReadAllText(settings.FilePath, Encoding.UTF8);
        Assert.Equal(OperatingSystem.IsWindows(), raw.Contains("\r\n"));   // Python's text mode on Windows
        string text = raw.Replace("\r\n", "\n");
        Assert.StartsWith("{\n  \"out_single\": \"\",\n", text);
        Assert.Contains("\"out_autocut\": \"D:\\\\成片\\\\{素材名}\"", text);
        Assert.Contains("\"keep_ratio\": 0.75,", text);
        Assert.EndsWith("\"llm_api_timeout\": 120\n}", text);
        using JsonDocument doc = JsonDocument.Parse(text);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }

    [Fact]
    public void OutputFolderPlaceholdersAndDefault()
    {
        using var folder = new TempFolder();
        AppSettings settings = AppSettings.Load(folder.Path);
        string source = Path.Combine(folder.Path, "录像", "第 1 集.mkv");
        string work = Path.Combine(folder.Path, "工作目录");
        Assert.Equal(Path.Combine(work, "导出", "第 1 集"), settings.ResolveOutDir("out_autocut", source, work));
        settings["out_autocut"] = "{源目录}\\成片\\{素材名}";
        Assert.Equal(Path.Combine(folder.Path, "录像") + "\\成片\\第 1 集", settings.ResolveOutDir("out_autocut", source, work));
        settings["out_autocut"] = "%SMARTCUT_TEST_OUT%\\{name}";
        Environment.SetEnvironmentVariable("SMARTCUT_TEST_OUT", "E:\\out");
        try
        {
            Assert.Equal("E:\\out\\第 1 集", settings.ResolveOutDir("out_autocut", source, work));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SMARTCUT_TEST_OUT", null);
        }
    }

    [Fact]
    public void ApiChecksMatchThePythonSettingsPage()
    {
        Assert.Null(AppSettings.ValidateApi("local", "", ""));
        Assert.Contains("http", AppSettings.ValidateApi("deepseek", "api.deepseek.com", "deepseek-chat"));
        Assert.Contains("模型名", AppSettings.ValidateApi("deepseek", "https://api.deepseek.com/v1", ""));
        Assert.Null(AppSettings.ValidateApi("openai", "https://api.openai.com/v1", "gpt"));
        Assert.Equal("local", AiProviders.Normalize("nope"));
        Assert.Equal("gemini", AiProviders.Normalize(" Gemini "));
        Assert.Equal("http://127.0.0.1:11434/v1", AiProviders.DefaultBaseUrl("ollama"));
        Assert.Equal(5, AiProviders.NormalizeTimeout("1"));
        Assert.Equal(600, AiProviders.NormalizeTimeout(9999L));
        Assert.Equal(120, AiProviders.NormalizeTimeout("abc"));
        Assert.Equal(187, AiProviders.NormalizeTimeout(187.9));
    }

    [Fact]
    public void ApiKeyIsStoredEncryptedAndPythonReadsIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var folder = new TempFolder();
        AppSettings settings = AppSettings.Load(folder.Path);
        const string secret = "sk-测试-0123456789";
        settings.LlmProvider = "deepseek";
        settings.LlmBaseUrl = "https://api.deepseek.com/v1";
        settings.LlmModel = "deepseek-chat";
        settings.ApiKey = secret;
        Assert.True(settings.Save());
        string text = File.ReadAllText(settings.FilePath);
        Assert.DoesNotContain(secret, text);
        Assert.DoesNotContain("0123456789", text);
        Assert.Equal(secret, AppSettings.Load(folder.Path).ApiKey);

        // A key typed into the Python settings page (plain text) wins over the encrypted one.
        AppSettings python = AppSettings.Load(folder.Path);
        python[AppSettings.ApiKeyField] = "plain-from-python";
        Assert.Equal("plain-from-python", python.ApiKey);

        string? interpreter = Environment.GetEnvironmentVariable("SMARTCUT_PYTHON");
        string? repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO");
        if (string.IsNullOrEmpty(interpreter) || string.IsNullOrEmpty(repo))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_PYTHON 和 SMARTCUT_REPO");
            return;
        }
        string script = Path.Combine(folder.Path, "read_key.py");
        File.WriteAllText(script, """
            import json, sys
            sys.path.insert(0, sys.argv[1])
            import llm_config
            s = llm_config.api_settings(base_dir=sys.argv[2])
            sys.stdout.write(json.dumps({k: s[k] for k in ("provider", "base_url", "api_key", "model", "timeout")}, ensure_ascii=False))
            """, new UTF8Encoding(false));
        var info = new ProcessStartInfo(interpreter)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add(script);
        info.ArgumentList.Add(repo);
        info.ArgumentList.Add(folder.Path);
        info.Environment["PYTHONUTF8"] = "1";
        foreach (string name in new[] { "SMARTCUT_AI_PROVIDER", "SMARTCUT_AI_BASE_URL", "SMARTCUT_AI_API_KEY", "SMARTCUT_AI_MODEL", "SMARTCUT_AI_TIMEOUT", "SMARTCUT_HOME" })
        {
            info.Environment.Remove(name);
        }
        using Process process = Process.Start(info)!;
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stderr);
        using JsonDocument doc = JsonDocument.Parse(stdout);
        Assert.Equal("deepseek", doc.RootElement.GetProperty("provider").GetString());
        Assert.Equal(secret, doc.RootElement.GetProperty("api_key").GetString());
        Assert.Equal("deepseek-chat", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(120, doc.RootElement.GetProperty("timeout").GetInt32());
    }

    [Fact]
    public void HomeIsTheFirstFolderWithConf()
    {
        using var folder = new TempFolder();
        Directory.CreateDirectory(Path.Combine(folder.Path, "conf"));
        string exe = Path.Combine(folder.Path, "bin", "smartcut");
        Directory.CreateDirectory(exe);
        string? saved = Environment.GetEnvironmentVariable("SMARTCUT_HOME");
        Environment.SetEnvironmentVariable("SMARTCUT_HOME", null);
        try
        {
            Assert.Equal(folder.Path.TrimEnd('\\'), HomeFolder.Find(exe));
            Assert.Equal(folder.Path.TrimEnd('\\'), HomeFolder.Find(folder.Path));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SMARTCUT_HOME", saved);
        }
    }

    [Fact]
    public void PipelineTakesTheTrackChoiceFromSettingsUnlessGivenOne()
    {
        using var folder = new TempFolder();
        string home = Write(folder, """{"autocut_tracks": "2,3"}""");
        string source = Path.Combine(folder.Path, "a.mkv");
        Assert.Equal(new[] { 1, 2 }, new CutPipeline(new CutOptions { Source = source, Home = home }).Tracks!);
        Assert.Equal(new[] { 0 }, new CutPipeline(new CutOptions { Source = source, Home = home, Tracks = [0] }).Tracks!);
        using var empty = new TempFolder();
        Assert.Null(new CutPipeline(new CutOptions { Source = source, Home = empty.Path }).Tracks);
    }

    [Fact]
    public void DesktopJobRemembersChoicesAndSharesThePythonIndexFolder()
    {
        using var folder = new TempFolder();
        string home = Write(folder, """{"llm_provider": "openai", "custom": "keep"}""");
        string source = Path.Combine(folder.Path, "素材 A.mp4");
        var request = new DesktopRequest(source, 0.4, "general", [2, 1], false, "{源目录}\\导出", ExportXml: false);
        AppSettings saved = DesktopJob.Remember(home, request);
        AppSettings settings = AppSettings.Load(home);
        Assert.Equal(0.4, settings.KeepRatio);
        Assert.Equal("heavy", settings["cut_level"]);
        Assert.Equal("general", settings.EditMode);
        Assert.Equal("2,1", settings["autocut_tracks"]);
        Assert.Equal("tracks", settings["mix_mode"]);
        Assert.Equal("{源目录}\\导出", settings["out_autocut"]);
        Assert.Equal("openai", settings.LlmProvider);
        Assert.Equal("keep", settings["custom"]);

        string work = Path.Combine(folder.Path, "工作目录");
        CutOptions options = DesktopJob.Options(home, work, request, saved);
        Assert.Equal(Path.Combine(work, "索引", "素材 A"), options.IndexDir);
        Assert.Equal(folder.Path + "\\导出", options.OutputDir);
        Assert.Equal(new[] { 1, 0 }, options.Tracks!);
        Assert.False(options.MixTracks);
        Assert.Equal(0.4, options.KeepRatio);
    }
}
