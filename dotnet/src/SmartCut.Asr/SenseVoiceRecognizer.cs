using SherpaOnnx;
using SmartCut.Core.Asr;
using SmartCut.Core.Net;

namespace SmartCut.Asr;

/// <summary>The recognition models the C# app downloads, pinned by size and SHA-256.</summary>
public static class AsrModels
{
    public const string SenseVoiceFolder = "sense-voice-int8-2024-07-17";

    private const string SenseVoiceRepo = "csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17";

    private static string[] HuggingFace(string repo, string file) =>
    [
        $"https://huggingface.co/{repo}/resolve/main/{file}",
        $"https://hf-mirror.com/{repo}/resolve/main/{file}",
    ];

    /// <summary>
    /// SenseVoice Small (int8, FunASR model licence 1.1: free to use and share with the source,
    /// authors and model name kept) and the Silero VAD sherpa-onnx ships, under models\asr.
    /// </summary>
    public static readonly IReadOnlyList<PinnedFile> SenseVoice =
    [
        new($"{SenseVoiceFolder}/model.int8.onnx", 239233841, "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51",
            HuggingFace(SenseVoiceRepo, "model.int8.onnx")),
        new($"{SenseVoiceFolder}/tokens.txt", 315894, "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc",
            HuggingFace(SenseVoiceRepo, "tokens.txt")),
        new("silero_vad.onnx", 643854, "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6",
            ["https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx"]),
    ];

    /// <summary>models\asr under SmartCut's home.</summary>
    public static string Folder(string home) => Path.Combine(home, "models", "asr");

    /// <summary>Downloads the pinned SenseVoice files when missing, then loads the recogniser.</summary>
    public static SenseVoiceRecognizer Prepare(string home, Action<string> log, CancellationToken cancel = default)
    {
        string models = Folder(home);
        log("检查语音识别模型…");
        if (!PinnedDownloader.EnsureAsync(models, SenseVoice, log, cancel: cancel).GetAwaiter().GetResult())
        {
            throw new IOException("语音识别模型下载失败，请检查网络后重试。");
        }
        return new SenseVoiceRecognizer(models);
    }
}

/// <summary>
/// SenseVoice through sherpa-onnx. Silero VAD cuts the track at pauses of 0.35 s or more into
/// sentences of at most 12 s (the app's split rule), each sentence is recognised on its own
/// with inverse text normalisation (punctuation, digits), and the per-character timestamps
/// become the words. A character's end is the next one's start; the last one ends where the
/// VAD heard the speech end.
/// </summary>
public sealed class SenseVoiceRecognizer : ISpeechRecognizer, IDisposable
{
    private const int Rate = 16000;
    private const double Padding = 0.2;
    private readonly OfflineRecognizer _recognizer;
    private readonly string _vadModel;
    private readonly int _threads;

    public SenseVoiceRecognizer(string modelsFolder, int? threads = null)
    {
        _threads = threads ?? Math.Clamp(Environment.ProcessorCount, 1, 8);
        string dir = Path.Combine(modelsFolder, AsrModels.SenseVoiceFolder);
        _vadModel = Path.Combine(modelsFolder, "silero_vad.onnx");
        var config = new OfflineRecognizerConfig();
        config.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        config.ModelConfig.NumThreads = _threads;
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.SenseVoice.Model = Path.Combine(dir, "model.int8.onnx");
        config.ModelConfig.SenseVoice.Language = "zh";
        config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
        _recognizer = new OfflineRecognizer(config);
    }

    public string EngineName => "sherpa-onnx/" + AsrModels.SenseVoiceFolder;

    /// <summary>Speech stretches (seconds) as Silero VAD hears them.</summary>
    public List<(double Start, double End)> Speech(float[] samples)
    {
        var config = new VadModelConfig();
        config.SileroVad.Model = _vadModel;
        config.SileroVad.Threshold = 0.5f;
        config.SileroVad.MinSilenceDuration = 0.35f;
        config.SileroVad.MinSpeechDuration = 0.1f;
        config.SileroVad.MaxSpeechDuration = 12f;
        config.SileroVad.WindowSize = 512;
        config.SampleRate = Rate;
        config.NumThreads = 1;
        using var vad = new VoiceActivityDetector(config, 60);
        var spans = new List<(double Start, double End)>();
        void Drain()
        {
            while (!vad.IsEmpty())
            {
                SpeechSegment segment = vad.Front();
                spans.Add((segment.Start / (double)Rate, (segment.Start + segment.Samples.Length) / (double)Rate));
                vad.Pop();
            }
        }
        const int Window = 512;
        for (int i = 0; i < samples.Length; i += Window)
        {
            vad.AcceptWaveform(samples[i..Math.Min(samples.Length, i + Window)]);
            Drain();
        }
        vad.Flush();
        Drain();
        return spans;
    }

    public IReadOnlyList<AsrSegment> Transcribe(float[] samples, Dictionary<string, object?> asrProfile, Action<string> log, CancellationToken cancel)
    {
        List<(double Start, double End)> spans = Speech(samples);
        log($"静音检测：{spans.Count} 段语音");
        var segments = new List<AsrSegment>(spans.Count);
        double total = samples.Length / (double)Rate;
        for (int k = 0; k < spans.Count; k++)
        {
            cancel.ThrowIfCancellationRequested();
            (double start, double end) = spans[k];
            // Pad soft consonants at the edges, but never into the neighbouring sentence.
            double before = k > 0 ? Math.Min(Padding, (start - spans[k - 1].End) / 2) : Padding;
            double after = k + 1 < spans.Count ? Math.Min(Padding, (spans[k + 1].Start - end) / 2) : Padding;
            double from = Math.Max(0, start - Math.Max(0, before));
            double to = Math.Min(total, end + Math.Max(0, after));
            int first = (int)Math.Round(from * Rate);
            int last = Math.Max(first, (int)Math.Round(to * Rate));
            using OfflineStream stream = _recognizer.CreateStream();
            stream.AcceptWaveform(Rate, samples[first..last]);
            _recognizer.Decode(stream);
            OfflineRecognizerResult result = stream.Result;
            string text = result.Text ?? "";
            if (text.Trim().Length == 0)
            {
                continue;
            }
            var words = new List<AsrWord>();
            string[] tokens = result.Tokens ?? [];
            float[]? times = result.Timestamps;
            if (times is { Length: > 0 } && times.Length == tokens.Length)
            {
                var kept = new List<(string Text, double Start)>();
                for (int i = 0; i < tokens.Length; i++)
                {
                    string token = tokens[i];
                    if (token.Trim().Length == 0 || (token.StartsWith("<|", StringComparison.Ordinal) && token.EndsWith("|>", StringComparison.Ordinal)))
                    {
                        continue; // blanks and SenseVoice's language / emotion / event tags
                    }
                    kept.Add((token.Replace("▁", " "), from + times[i]));
                }
                for (int i = 0; i < kept.Count; i++)
                {
                    double wordEnd = i + 1 < kept.Count ? kept[i + 1].Start : Math.Max(kept[i].Start, end);
                    words.Add(new AsrWord(kept[i].Start, Math.Max(kept[i].Start, wordEnd), kept[i].Text));
                }
            }
            double segmentStart = words.Count > 0 ? Math.Min(start, words[0].Start) : start;
            double segmentEnd = words.Count > 0 ? Math.Max(end, words[^1].End) : end;
            segments.Add(new AsrSegment(segmentStart, segmentEnd, text, words));
        }
        return segments;
    }

    public void Dispose() => _recognizer.Dispose();
}
