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
using SmartCut.Pipeline;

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
                 --python-edit        完整智能剪辑改回 Python（默认用 C# 流水线）
      probe      列出媒体文件的音轨并测电平：smartcut probe 文件 [--home 目录]
      ffmpeg     检查 FFmpeg，缺了就下载固定版本并校验：smartcut ffmpeg [--home 目录]
      analyze    分析素材、写出索引（替代 index.py）：smartcut analyze 文件 --out 索引目录
                 [--home 目录] [--step 2] [--backend-signature 签名]
      cut        剪辑并出片：smartcut cut 文件
                 分析（索引还新鲜就复用）→ 初剪 → 停顿裁剪和收边 → 成片 + 字幕
                 初剪默认交给设置里的大模型（AI API，或已下载的本地模型），都没有就用规则
                 （保留全部台词、删掉无对白长段）；--editor rule 总用规则，--editor model 必须用模型
                 [--home 目录] [--out 输出目录] [--index 索引目录] [--keep 75] [--mode gameplay|general]
                 [--tracks 1,2]（音轨从 1 数） [--reindex] [--no-render] [--xml]（另存 FCP7 XML 时间轴）
                 [--editor auto|rule|model] [--backend-signature 签名]
      llm        本地大模型的运行库：smartcut llm setup [--home 目录]
                 下载并校验 llama.cpp（b12559，有 N 卡时带 CUDA 版）到 bin\llama\

    桥的完整智能剪辑默认走 C# 流水线；设环境变量 SMARTCUT_SMART_EDIT=python（或 bridge 加 --python-edit）
    就改回 Python。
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
    case "cut":
        return RunCut(args[1..]);
    case "llm":
        return await RunLlm(args[1..]);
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
    bool dotnetEdit = !string.Equals(Environment.GetEnvironmentVariable("SMARTCUT_SMART_EDIT")?.Trim(), "python", StringComparison.OrdinalIgnoreCase);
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
                case "--dotnet-edit":
                    dotnetEdit = true;
                    break;
                case "--python-edit":
                    dotnetEdit = false;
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
        string bridgeHome = Path.GetFullPath(home);
        // Every panel route runs in C#; only the full smart edit can still go to Python (--python-edit).
        Action<Action<Dictionary<string, object?>>> smartEdit;
        if (dotnetEdit)
        {
            // Model download messages go to the panel's job log like every other step.
            smartEdit = emit => PremiereSmartEdit.Run(
                bridgeHome, () => Recognizer(bridgeHome, line => emit(new Dictionary<string, object?> { ["log"] = line })), emit);
        }
        else
        {
            var pythonWorker = new PythonWorker(bridgeHome, python ?? BridgeHost.DefaultPython(bridgeHome), runScript);
            smartEdit = pythonWorker.RunSmartEdit;
        }
        IPythonWorker worker = new SmartCut.Cli.NativeBridgeWorker(bridgeHome, log => Recognizer(bridgeHome, log), smartEdit);
        host = BridgeHost.Start(new BridgeOptions(home, port, python, runScript, Worker: worker));
    }
    catch (SocketException ex)
    {
        Console.Error.WriteLine($"端口 {port} 无法使用（可能已有一个 SmartCut 在运行）：{ex.Message}");
        return 3;
    }
    using (host)
    {
        Console.WriteLine($"PR 桥已启动：http://127.0.0.1:{host.Port}/health");
        if (dotnetEdit)
        {
            Console.WriteLine("完整智能剪辑：C# 流水线");
        }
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

/// <summary>SenseVoice, after making sure its pinned model files are there (downloaded on first use).</summary>
static SenseVoiceRecognizer Recognizer(string home, Action<string> log) => AsrModels.Prepare(home, log);

static int RunCut(string[] options)
{
    string home = Path.GetFullPath(HomeFrom(options, out List<string> rest));
    string? source = null;
    string? outDir = null;
    string? indexDir = null;
    double? keep = null;
    string? mode = null;
    List<int>? tracks = null;
    bool reindex = false;
    bool render = true;
    bool xml = false;
    string? signature = null;
    EditorChoice editor = EditorChoice.Auto;
    for (int i = 0; i < rest.Count; i++)
    {
        string option = rest[i];
        string Next() => i + 1 < rest.Count ? rest[++i] : throw new ArgumentException($"{option} 缺少取值");
        try
        {
            switch (option)
            {
                case "--out":
                    outDir = Next();
                    break;
                case "--index":
                    indexDir = Next();
                    break;
                case "--keep":
                    keep = double.Parse(Next(), CultureInfo.InvariantCulture);
                    break;
                case "--mode":
                    mode = Next();
                    break;
                case "--tracks":
                    tracks = Next().Replace("，", ",").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(t => int.Parse(t, CultureInfo.InvariantCulture) - 1).ToList();
                    if (tracks.Any(t => t < 0))
                    {
                        throw new ArgumentException("音轨从 1 开始数");
                    }
                    break;
                case "--reindex":
                    reindex = true;
                    break;
                case "--no-render":
                    render = false;
                    break;
                case "--xml":
                    xml = true;
                    break;
                case "--backend-signature":
                    signature = Next();
                    break;
                case "--editor":
                    editor = Next() switch
                    {
                        "auto" => EditorChoice.Auto,
                        "rule" => EditorChoice.Rule,
                        "model" => EditorChoice.Model,
                        string other => throw new ArgumentException($"--editor 只能是 auto、rule 或 model：{other}"),
                    };
                    break;
                default:
                    if (source is null && !option.StartsWith("--", StringComparison.Ordinal))
                    {
                        source = option;
                        break;
                    }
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
    if (source is null)
    {
        Console.Error.WriteLine("用法：smartcut cut 文件 [--home 目录] [--out 输出目录] [--index 索引目录] [--keep 75] [--mode gameplay|general] [--tracks 1,2] [--reindex] [--no-render] [--xml] [--editor auto|rule|model]");
        return 2;
    }
    if (!File.Exists(source))
    {
        Console.Error.WriteLine($"文件不存在：{source}");
        return 2;
    }
    int lastShown = -1;
    var pipeline = new CutPipeline(new CutOptions
    {
        Source = source,
        Home = home,
        OutputDir = outDir,
        IndexDir = indexDir,
        KeepRatio = keep,
        Mode = mode,
        Tracks = tracks,
        ForceReindex = reindex,
        BackendSignature = signature,
        Editor = editor,
    }, () => Recognizer(home, Console.WriteLine), Console.WriteLine, fraction =>
    {
        int percent = (int)(fraction * 100);
        if (percent / 10 != lastShown / 10)
        {
            lastShown = percent;
            Console.WriteLine($"  渲染 {percent}%");
        }
    });
    try
    {
        EditOutcome edit = pipeline.Edit();
        Console.WriteLine($"剪辑计划：{edit.PlanPath}");
        if (xml)
        {
            pipeline.ExportXml(edit);
        }
        if (render)
        {
            RenderOutcome done = pipeline.Render(edit);
            Console.WriteLine($"成片：{done.Video}");
            if (done.Subtitles is not null)
            {
                Console.WriteLine($"字幕：{done.Subtitles}");
            }
            Console.WriteLine($"报告：{done.Report}");
        }
        return 0;
    }
    catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or MediaException
                                   or UnauthorizedAccessException or ArgumentException or SmartCut.Llm.ApiRequestException)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

static async Task<int> RunLlm(string[] options)
{
    string home = Path.GetFullPath(HomeFrom(options, out List<string> rest));
    if (rest.Count != 1 || rest[0] != "setup")
    {
        Console.Error.WriteLine("用法：smartcut llm setup [--home 目录]");
        return 2;
    }
    long lastMb = -1;
    var progress = new Progress<(string File, long Done, long Total)>(p =>
    {
        long mb = p.Done / (50 * 1048576);
        if (mb != lastMb)
        {
            lastMb = mb;
            Console.WriteLine($"  {p.File}：{p.Done / 1048576} / {Math.Max(1, p.Total / 1048576)} MB");
        }
    });
    bool ok = await SmartCut.Llm.LlamaRuntime.EnsureAsync(home, Console.WriteLine, progress);
    Console.WriteLine(ok ? "llama-server 已就绪：" + SmartCut.Llm.LlamaRuntime.ServerExe(home) : "llama.cpp 运行库没装好");
    string? missing = SmartCut.Llm.LlamaServer.Unavailable(home);
    if (ok && missing is not null)
    {
        Console.WriteLine(missing + "（在 SmartCutApp 的 设置 → 本地模型档位 里下载）");
    }
    return ok ? 0 : 1;
}
