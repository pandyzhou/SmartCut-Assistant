using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using SmartCut.Analyze;
using SmartCut.Asr;
using SmartCut.Bridge;
using SmartCut.Core;
using SmartCut.Core.Net;
using SmartCut.Media;

Console.OutputEncoding = Encoding.UTF8;

const string Usage = """
    用法：smartcut <命令>

    命令：
      version    显示版本
      bridge     启动 Premiere 桥（替代 sync_server.py）
                 --home 目录          SmartCut 所在目录（默认 SMARTCUT_HOME 或当前目录）
                 --port 端口          默认 SMARTCUT_BRIDGE_PORT 或 17890
                 --python 程序        运行 bridge_worker.py 的 Python（默认 .venv 里的）
                 --python-run-script  Python 程序是打包版 SmartCut（用 --run-script 跑脚本）
                 --parent-pid 进程号  这个进程退出时桥也退出
      probe      列出媒体文件的音轨并测电平：smartcut probe 文件 [--home 目录]
      ffmpeg     检查 FFmpeg，缺了就下载固定版本并校验：smartcut ffmpeg [--home 目录]
      analyze    分析素材、写出索引（替代 index.py）：smartcut analyze 文件 --out 索引目录
                 [--home 目录] [--step 2] [--backend-signature 签名]
    """;

string version = typeof(Program).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage);
    return 0;
}

switch (args[0])
{
    case "version" or "--version":
        Console.WriteLine(version);
        return 0;
    case "bridge":
        return RunBridge(args[1..]);
    case "probe":
        return RunProbe(args[1..]);
    case "ffmpeg":
        return await RunFfmpeg(args[1..]);
    case "analyze":
        return await RunAnalyze(args[1..]);
    default:
        Console.Error.WriteLine($"未知命令：{args[0]}");
        Console.Error.WriteLine(Usage);
        return 2;
}

static int RunBridge(string[] options)
{
    string home = Environment.GetEnvironmentVariable("SMARTCUT_HOME") is { Length: > 0 } envHome ? envHome : Environment.CurrentDirectory;
    int port = int.TryParse(Environment.GetEnvironmentVariable("SMARTCUT_BRIDGE_PORT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int envPort) ? envPort : 17890;
    string? python = null;
    bool runScript = false;
    int? parentPid = null;
    for (int i = 0; i < options.Length; i++)
    {
        string option = options[i];
        string Next() => i + 1 < options.Length ? options[++i] : throw new ArgumentException($"{option} 缺少取值");
        try
        {
            switch (option)
            {
                case "--home":
                    home = Next();
                    break;
                case "--port":
                    port = int.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
                case "--python":
                    python = Next();
                    break;
                case "--python-run-script":
                    runScript = true;
                    break;
                case "--parent-pid":
                    parentPid = int.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
                default:
                    Console.Error.WriteLine($"未知选项：{option}");
                    return 2;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    BridgeHost host;
    try
    {
        host = BridgeHost.Start(new BridgeOptions(home, port, python, runScript));
    }
    catch (SocketException ex)
    {
        Console.Error.WriteLine($"端口 {port} 无法使用（可能已有一个 SmartCut 在运行）：{ex.Message}");
        return 3;
    }
    using (host)
    {
        Console.WriteLine($"PR 桥已启动：http://127.0.0.1:{host.Port}/health");
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        };
        if (parentPid is int pid)
        {
            BridgeHost.WaitForParentExit(pid, stop.Token);
        }
        else
        {
            stop.Token.WaitHandle.WaitOne();
        }
    }
    return 0;
}

static string HomeFrom(string[] options, out List<string> rest)
{
    string home = Environment.GetEnvironmentVariable("SMARTCUT_HOME") is { Length: > 0 } envHome ? envHome : Environment.CurrentDirectory;
    rest = [];
    for (int i = 0; i < options.Length; i++)
    {
        if (options[i] == "--home" && i + 1 < options.Length)
        {
            home = options[++i];
        }
        else
        {
            rest.Add(options[i]);
        }
    }
    return home;
}

static int RunProbe(string[] options)
{
    string home = HomeFrom(options, out List<string> rest);
    if (rest.Count != 1)
    {
        Console.Error.WriteLine("用法：smartcut probe 媒体文件 [--home 目录]");
        return 2;
    }
    string path = rest[0];
    if (!File.Exists(path))
    {
        Console.Error.WriteLine($"文件不存在：{path}");
        return 2;
    }
    try
    {
        string ffmpeg = Ffmpeg.Find(home);
        MediaInfo info = MediaProbe.Probe(path, ffmpeg);
        List<TrackLevel> levels = TrackLevels.Probe(path, ffmpeg: ffmpeg, info: info);
        var report = new Dictionary<string, object?>
        {
            ["file"] = Path.GetFullPath(path),
            ["info"] = info.ToPython(),
            ["levels"] = levels.Select(level => (object?)level.ToPython()).ToList(),
        };
        Console.WriteLine(PyJson.DumpsIndented(report));
        return 0;
    }
    catch (FileNotFoundException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 3;
    }
}

static async Task<int> RunFfmpeg(string[] options)
{
    string home = HomeFrom(options, out List<string> rest);
    if (rest.Count != 0)
    {
        Console.Error.WriteLine("用法：smartcut ffmpeg [--home 目录]");
        return 2;
    }
    long lastShown = -1;
    var progress = new Progress<(long Done, long Total)>(p =>
    {
        long percent = p.Total > 0 ? p.Done * 100 / p.Total : -1;
        if (percent != lastShown && percent % 10 == 0)
        {
            lastShown = percent;
            Console.WriteLine($"  {percent}%");
        }
    });
    bool ok = await FfmpegInstaller.InstallAsync(Path.GetFullPath(home), Console.WriteLine, progress);
    return ok ? 0 : 1;
}

static async Task<int> RunAnalyze(string[] options)
{
    string home = Path.GetFullPath(HomeFrom(options, out List<string> rest));
    string? source = null;
    string? outDir = null;
    double step = 2.0;
    string? signature = null;
    for (int i = 0; i < rest.Count; i++)
    {
        string option = rest[i];
        if (option is "--out" or "--step" or "--backend-signature" && i + 1 < rest.Count)
        {
            string value = rest[++i];
            switch (option)
            {
                case "--out":
                    outDir = value;
                    break;
                case "--step":
                    step = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                    break;
                default:
                    signature = value;
                    break;
            }
        }
        else if (source is null && !option.StartsWith("--", StringComparison.Ordinal))
        {
            source = option;
        }
        else
        {
            Console.Error.WriteLine($"未知选项：{option}");
            return 2;
        }
    }
    if (source is null || outDir is null)
    {
        Console.Error.WriteLine("用法：smartcut analyze 文件 --out 索引目录 [--home 目录] [--step 2] [--backend-signature 签名]");
        return 2;
    }
    string models = AsrModels.Folder(home);
    Console.WriteLine("检查语音识别模型…");
    if (!await PinnedDownloader.EnsureAsync(models, AsrModels.SenseVoice, Console.WriteLine))
    {
        Console.Error.WriteLine("语音识别模型下载失败，请检查网络后重试。");
        return 4;
    }
    try
    {
        using var recognizer = new SenseVoiceRecognizer(models);
        Analyzer.Run(new AnalyzeOptions(source, outDir, home, step, signature), recognizer, Console.WriteLine);
        return 0;
    }
    catch (Exception ex) when (ex is InvalidDataException or IOException or MediaException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}
