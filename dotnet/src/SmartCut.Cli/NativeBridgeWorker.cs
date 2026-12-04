using System.Text;
using System.Text.Json;
using SmartCut.Bridge;
using SmartCut.Core;
using SmartCut.Core.Asr;
using SmartCut.Core.Premiere;
using SmartCut.Llm;
using SmartCut.Media;
using SmartCut.Pipeline;

namespace SmartCut.Cli;

/// <summary>
/// The panel routes bridge_worker.py served, in C#: /transcribe (standalone subtitles),
/// /timeline, /view, /step and /plan (the AI edit in Premiere), /key and /focus. The full smart
/// edit goes to <paramref name="smartEdit"/>.
/// </summary>
internal sealed class NativeBridgeWorker(string home, Func<Action<string>, ISpeechRecognizer> recognizer,
    Action<Action<Dictionary<string, object?>>> smartEdit) : IPythonWorker
{
    private string SequenceFile => Path.Combine(PrRoutes.WorkRoot(home), "pr_sequence.txt");

    private void ServerLog(string line)
    {
        try
        {
            string path = Path.Combine(PrRoutes.WorkRoot(home), "sync_server.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss} {line}\n", new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private PrSequence? Sequence()
    {
        try
        {
            return File.Exists(SequenceFile) ? SequenceText.Parse(Encoding.UTF8.GetString(File.ReadAllBytes(SequenceFile))) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string AsrSignature()
    {
        try
        {
            return PyObj.Str(AsrProfile.Compute(home, AsrHints.ConfiguredModel(home, Environment.GetEnvironmentVariable)).GetValueOrDefault("signature") ?? "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "";
        }
    }

    private Dictionary<string, object?> View() =>
        PrRoutes.BuildView(Sequence(), home, PrRoutes.ConfiguredTracks(AudioSettings.Load(home)), AsrSignature());

    /// <summary>ui.llm_bridge.LLM: the AI API under <paramref name="role"/> when configured, else the local model.</summary>
    private IChatModel OpenModel(string role)
    {
        ApiSettings api = ApiSettings.Load(home);
        if (api.Enabled)
        {
            return new ApiClient(api, Path.Combine(home, "logs", "ai-api.log"), role);
        }
        string? missing = LlamaServer.Unavailable(home);
        if (missing is not null)
        {
            throw new InvalidOperationException(missing);
        }
        return new LlamaServer(home);
    }

    private static Dictionary<string, object?> Error(string message) => new() { ["ok"] = false, ["error"] = message };

    public (int Status, object? Payload) Run(string command, string input = "")
    {
        try
        {
            switch (command)
            {
                case "transcribe":
                    return Transcribe(input);
                case "timeline":
                    var latest = PrRoutes.FindLatest(home);
                    return latest is null
                        ? (200, Error("还没有剪好的时间轴（先在软件里剪一条）"))
                        : (200, new Dictionary<string, object?> { ["ok"] = true, ["timeline"] = latest });
                case "view":
                    return (200, View());
                case "step":
                case "plan":
                    return StepOrPlan(command);
                case "key":
                {
                    var (ok, message) = PremiereKeys.SendKeys(Py.Strip(input));
                    ServerLog($"KEY {Py.Strip(input)} → {message}");
                    return (200, new Dictionary<string, object?> { ["ok"] = ok, ["message"] = message });
                }
                case "focus":
                {
                    var (ok, message) = PremiereKeys.ClickTimeline();
                    ServerLog($"FOCUS → {message}");
                    return (200, new Dictionary<string, object?> { ["ok"] = ok, ["message"] = message });
                }
                default:
                    return (404, Error("未知的桥接命令：" + command));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (200, Error("服务异常：" + ex.Message));
        }
    }

    private (int Status, object? Payload) Transcribe(string raw)
    {
        IReadOnlyList<long>? requested = null;
        try
        {
            if (Py.Strip(raw).Length > 0)
            {
                using JsonDocument doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new BridgeInputException("字幕音轨参数格式无效");
                }
                object? tracks = doc.RootElement.TryGetProperty("tracks", out JsonElement t) ? PyObj.FromJson(t) : "";
                string normalised = AudioSettings.NormaliseTracks(tracks);
                requested = normalised.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToList();
            }
        }
        catch (Exception ex) when (ex is BridgeInputException or JsonException)
        {
            return (400, Error(ex.Message));
        }
        try
        {
            Dictionary<string, object?> result = PrTranscription.Run(home, Sequence(), requested, AudioSettings.Load(home),
                () => recognizer(Console.WriteLine), () => OpenModel("analyst"), Ffmpeg.Find(home), Console.WriteLine);
            return (200, result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (200, Error("转写失败：" + ex.Message));
        }
    }

    private (int Status, object? Payload) StepOrPlan(string command)
    {
        Dictionary<string, object?> view = View();
        if (view.GetValueOrDefault("ok") is not true)
        {
            return (200, view);
        }
        Dictionary<string, object?> result;
        try
        {
            using var model = new LazyModel(() => OpenModel("editor"));
            Func<string, string, int, string> chat = (system, user, tokens) => model.Value.Chat(system, user, tokens, 0.3);
            result = command == "step"
                ? PrRoutes.Step(view, chat, Console.WriteLine)
                : PrRoutes.Plan(view, home, chat, Console.WriteLine);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (200, Error($"{(command == "step" ? "AI 出方案失败" : "AI 剪辑失败")}：{ex.Message}"));
        }
        if (command == "plan")
        {
            try
            {
                var clips = PyObj.Items(view["clips"]).OfType<Dictionary<string, object?>>().ToList();
                var cache = new Dictionary<string, object?>(result)
                {
                    ["source"] = clips.Count > 0 ? clips[0].GetValueOrDefault("path") : "",
                    ["media_duration"] = clips.Count > 0 ? clips.Max(c => PyObj.Float(c["out"]) ?? 0.0) : 0.0,
                };
                File.WriteAllText(Path.Combine(PrRoutes.WorkRoot(home), "last_plan.json"), PyJson.Dumps(cache), new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return (200, result);
    }

    public void RunSmartEdit(Action<Dictionary<string, object?>> onMessage) => smartEdit(onMessage);

    /// <summary>Opens the model on first use and closes it afterwards (the local server is a process).</summary>
    private sealed class LazyModel(Func<IChatModel> open) : IDisposable
    {
        private IChatModel? _model;

        public IChatModel Value => _model ??= open();

        public void Dispose() => (_model as IDisposable)?.Dispose();
    }
}
