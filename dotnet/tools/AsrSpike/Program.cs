using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SherpaOnnx;
using Whisper.net;

namespace SmartCut.AsrSpike;

/// <summary>A recognised piece with its time in the recording.</summary>
internal sealed record Unit(double Start, double End, string Text);

/// <summary>One stretch of recognised speech; Words carry the times when the engine gives them.</summary>
internal sealed record Piece(double Start, double End, string Text, List<Unit> Words);

/// <summary>
/// Runs one engine on the spike recording and writes what it heard as JSON for evaluate.py:
///
///   asrspike whispercpp --data DIR --model FILE --vad FILE --heads large-v3|large-v3-turbo --label TEXT --out FILE
///   asrspike sherpa --kind sensevoice|paraformer|fireredasr --data DIR --model-dir DIR --vad FILE --label TEXT --out FILE
///
/// Every engine gets the same chunks: Silero VAD (v6.2, whisper.cpp's ggml build) with the
/// app's faster-whisper settings — threshold 0.5, no minimum speech, 350 ms minimum silence,
/// 400 ms padding — merged into chunks of at most 28 s. Chunks stay within one Whisper
/// window, which also keeps clear of whisper.cpp dropping segments after the first window
/// when DTW timestamps are on.
/// </summary>
internal static class Program
{
    private const int Rate = 16000;
    private const double MaxChunkSeconds = 28.0;
    private const double MergeGapSeconds = 1.0;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0)
        {
            Console.Error.WriteLine("用法见 Program.cs 开头的说明");
            return 2;
        }
        Dictionary<string, string> options = Options(args[1..]);
        string outPath = options["out"];
        var result = new Dictionary<string, object?>
        {
            ["engine"] = options.GetValueOrDefault("label", args[0]),
            ["model"] = options.GetValueOrDefault("model") ?? options.GetValueOrDefault("model-dir"),
            ["threads"] = Threads(options),
        };
        try
        {
            string dataDir = options["data"];
            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dataDir, "manifest.json")));
            float[] audio = ReadWav(Path.Combine(dataDir, manifest.RootElement.GetProperty("asr_audio").GetString()!));
            List<(double Start, double End)> chunks = Chunks(options["vad"], audio, Threads(options));
            result["chunks"] = chunks.Count;
            (double load, double decode, List<Piece> pieces, List<string> notes) = args[0] switch
            {
                "whispercpp" => await WhisperCpp(options, manifest.RootElement, audio, chunks),
                "sherpa" => Sherpa(options, audio, chunks),
                _ => throw new ArgumentException($"未知引擎 {args[0]}"),
            };
            result["load_seconds"] = load;
            result["decode_seconds"] = decode;
            result["notes"] = notes;
            result["segments"] = pieces.Select(p => new Dictionary<string, object?>
            {
                ["start"] = p.Start,
                ["end"] = p.End,
                ["text"] = p.Text,
                ["words"] = p.Words.Select(w => new Dictionary<string, object?> { ["start"] = w.Start, ["end"] = w.End, ["text"] = w.Text }).ToList(),
            }).ToList();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            result["error"] = $"{ex.GetType().Name}: {ex.Message}";
        }
        result["peak_memory_mb"] = Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0;
        await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }), new UTF8Encoding(false));
        return result.ContainsKey("error") ? 1 : 0;
    }

    private static Dictionary<string, string> Options(string[] args)
    {
        var map = new Dictionary<string, string>();
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            map[args[i].TrimStart('-')] = args[i + 1];
        }
        return map;
    }

    private static int Threads(Dictionary<string, string> options) =>
        int.Parse(options.GetValueOrDefault("threads", "4"), CultureInfo.InvariantCulture);

    /// <summary>A 16 kHz mono 16-bit PCM WAV (prepare.py writes plain 44-byte headers, but chunks are walked anyway).</summary>
    private static float[] ReadWav(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            string tag = Encoding.ASCII.GetString(data, pos, 4);
            int size = BitConverter.ToInt32(data, pos + 4);
            if (tag == "data")
            {
                int count = Math.Min(size, data.Length - pos - 8) / 2;
                var samples = new float[count];
                for (int i = 0; i < count; i++)
                {
                    samples[i] = BitConverter.ToInt16(data, pos + 8 + (2 * i)) / 32768f;
                }
                return samples;
            }
            pos += 8 + size + (size & 1);
        }
        throw new InvalidDataException("WAV 里没有 data 块");
    }

    private static List<(double Start, double End)> Chunks(string vadModel, float[] audio, int threads)
    {
        using WhisperVadFactory factory = WhisperVadFactory.FromPath(vadModel);
        using WhisperVadProcessor vad = factory.CreateBuilder()
            .WithThreshold(0.5f)
            .WithMinSpeechDuration(TimeSpan.Zero)
            .WithMinSilenceDuration(TimeSpan.FromMilliseconds(350))
            .WithMaxSpeechDuration(TimeSpan.FromSeconds(MaxChunkSeconds))
            .WithSpeechPadding(TimeSpan.FromMilliseconds(400))
            .WithThreads(threads)
            .Build();
        double total = audio.Length / (double)Rate;
        var chunks = new List<(double Start, double End)>();
        foreach (VadSegmentData speech in vad.DetectSpeech(audio))
        {
            double start = Math.Max(0, speech.Start.TotalSeconds);
            double end = Math.Min(total, speech.End.TotalSeconds);
            if (end <= start)
            {
                continue;
            }
            if (chunks.Count > 0 && start - chunks[^1].End <= MergeGapSeconds && end - chunks[^1].Start <= MaxChunkSeconds)
            {
                chunks[^1] = (chunks[^1].Start, Math.Max(chunks[^1].End, end));
            }
            else
            {
                chunks.Add((start, end));
            }
        }
        return chunks;
    }

    private static float[] Slice(float[] audio, (double Start, double End) chunk)
    {
        int from = Math.Clamp((int)Math.Round(chunk.Start * Rate), 0, audio.Length);
        int to = Math.Clamp((int)Math.Round(chunk.End * Rate), from, audio.Length);
        return audio[from..to];
    }

    private static async Task<(double, double, List<Piece>, List<string>)> WhisperCpp(
        Dictionary<string, string> options, JsonElement manifest, float[] audio, List<(double Start, double End)> chunks)
    {
        JsonElement whisper = manifest.GetProperty("whisper");
        string hotwords = whisper.GetProperty("hotwords").GetString() ?? "";
        string context = whisper.GetProperty("initial_prompt").GetString() ?? "";
        // faster-whisper's first-window prompt: " " + hotwords, then the initial prompt.
        string prompt = (hotwords.Trim().Length > 0 ? " " + hotwords.Trim() : "") + context;
        int beam = whisper.GetProperty("beam_size").GetInt32();
        var heads = options.GetValueOrDefault("heads", "large-v3") == "large-v3-turbo"
            ? WhisperAlignmentHeadsPreset.LargeV3Turbo
            : WhisperAlignmentHeadsPreset.LargeV3;
        var notes = new List<string> { $"提示词：{prompt}", $"beam {beam}，温度 0 不回退，DTW 时间戳（{heads}）" };

        var load = Stopwatch.StartNew();
        using WhisperFactory factory = WhisperFactory.FromPath(options["model"], new WhisperFactoryOptions
        {
            UseGpu = false,
            UseDtwTimeStamps = true,
            HeadsPreset = heads,
        });
        await using WhisperProcessor processor = factory.CreateBuilder()
            .WithLanguage("zh")
            .WithPrompt(prompt)
            .WithThreads(Threads(options))
            .WithBeamSearchSamplingStrategy(b => b.WithBeamSize(beam))
            .WithTemperature(0f)
            .WithTemperatureInc(0f)
            .WithNoSpeechThreshold(0.6f)
            .WithTokenTimestamps()
            .WithProbabilities()
            .WithStringPool(new RawBytesPool())
            .Build();
        load.Stop();

        var decode = Stopwatch.StartNew();
        var pieces = new List<Piece>();
        int empty = 0;
        foreach ((double Start, double End) chunk in chunks)
        {
            int before = pieces.Count;
            await foreach (SegmentData segment in processor.ProcessAsync(Slice(audio, chunk)))
            {
                string text = RawBytesPool.Decode(segment.Text);
                var words = new List<Unit>();
                var bytes = new List<byte>();
                double groupStart = 0;
                WhisperToken[] tokens = segment.Tokens ?? [];
                for (int i = 0; i < tokens.Length; i++)
                {
                    WhisperToken token = tokens[i];
                    if (token.Id >= 50257)
                    {
                        continue; // special tokens: [_BEG_], timestamps, end of text
                    }
                    double tokenStart = TokenTime(token, segment.Start.TotalSeconds);
                    if (bytes.Count == 0)
                    {
                        groupStart = tokenStart;
                    }
                    bytes.AddRange(Encoding.Latin1.GetBytes(token.Text ?? ""));
                    if (!CompleteUtf8(bytes))
                    {
                        continue; // a character split across tokens: wait for the rest of its bytes
                    }
                    double tokenEnd = segment.End.TotalSeconds;
                    for (int j = i + 1; j < tokens.Length; j++)
                    {
                        if (tokens[j].DtwTimestamp >= 0 || tokens[j].Start >= 0)
                        {
                            tokenEnd = Math.Max(tokenStart, TokenTime(tokens[j], tokenEnd));
                            break;
                        }
                    }
                    words.Add(new Unit(chunk.Start + groupStart, chunk.Start + tokenEnd, Encoding.UTF8.GetString(bytes.ToArray())));
                    bytes.Clear();
                }
                pieces.Add(new Piece(chunk.Start + segment.Start.TotalSeconds, chunk.Start + segment.End.TotalSeconds, text, words));
            }
            if (pieces.Count == before)
            {
                empty++;
            }
        }
        decode.Stop();
        notes.Add($"{empty} 个语音块没有识别出文字");
        return (load.Elapsed.TotalSeconds, decode.Elapsed.TotalSeconds, pieces, notes);
    }

    /// <summary>A token's time within its chunk: the DTW timestamp when there is one, else whisper's own t0.</summary>
    private static double TokenTime(WhisperToken token, double fallback) =>
        token.DtwTimestamp >= 0 ? token.DtwTimestamp / 100.0 : token.Start >= 0 ? token.Start / 100.0 : fallback;

    /// <summary>True when the bytes end on a character boundary (no partial UTF-8 sequence at the end).</summary>
    private static bool CompleteUtf8(List<byte> bytes)
    {
        int i = bytes.Count - 1;
        int continuation = 0;
        while (i >= 0 && (bytes[i] & 0xC0) == 0x80 && continuation < 3)
        {
            continuation++;
            i--;
        }
        if (i < 0)
        {
            return false;
        }
        byte lead = bytes[i];
        int need = lead < 0x80 ? 0 : (lead & 0xE0) == 0xC0 ? 1 : (lead & 0xF0) == 0xE0 ? 2 : (lead & 0xF8) == 0xF0 ? 3 : 0;
        return continuation >= need;
    }

    private static (double, double, List<Piece>, List<string>) Sherpa(Dictionary<string, string> options, float[] audio,
        List<(double Start, double End)> chunks)
    {
        string kind = options["kind"];
        string dir = options["model-dir"];
        var config = new OfflineRecognizerConfig();
        config.ModelConfig.Tokens = Find(dir, "tokens.txt");
        config.ModelConfig.NumThreads = Threads(options);
        config.ModelConfig.Provider = "cpu";
        var notes = new List<string>();
        switch (kind)
        {
            case "sensevoice":
                config.ModelConfig.SenseVoice.Model = Find(dir, "model*.onnx");
                config.ModelConfig.SenseVoice.Language = "zh";
                config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
                notes.Add("语言 zh，开启 ITN（数字写成阿拉伯数字、加标点）");
                break;
            case "paraformer":
                config.ModelConfig.Paraformer.Model = Find(dir, "model*.onnx");
                break;
            case "fireredasr":
                config.ModelConfig.FireRedAsr.Encoder = Find(dir, "encoder*.onnx");
                config.ModelConfig.FireRedAsr.Decoder = Find(dir, "decoder*.onnx");
                break;
            default:
                throw new ArgumentException($"未知的 sherpa 模型类型 {kind}");
        }
        var load = Stopwatch.StartNew();
        using var recognizer = new OfflineRecognizer(config);
        load.Stop();

        var decode = Stopwatch.StartNew();
        var pieces = new List<Piece>();
        bool anyTimes = false;
        foreach ((double Start, double End) chunk in chunks)
        {
            float[] samples = Slice(audio, chunk);
            using OfflineStream stream = recognizer.CreateStream();
            stream.AcceptWaveform(Rate, samples);
            recognizer.Decode(stream);
            OfflineRecognizerResult result = stream.Result;
            string text = result.Text ?? "";
            var words = new List<Unit>();
            string[] tokens = result.Tokens ?? [];
            float[]? times = result.Timestamps;
            float[]? durations = result.Durations;
            if (times is { Length: > 0 } && times.Length == tokens.Length)
            {
                anyTimes = true;
                double chunkLength = samples.Length / (double)Rate;
                for (int i = 0; i < tokens.Length; i++)
                {
                    if (tokens[i].StartsWith("<|", StringComparison.Ordinal) && tokens[i].EndsWith("|>", StringComparison.Ordinal))
                    {
                        continue; // SenseVoice's language / emotion / event tags
                    }
                    double start = times[i];
                    double end = durations is { } d && d.Length == tokens.Length && d[i] > 0 ? start + d[i]
                        : i + 1 < tokens.Length ? times[i + 1]
                        : Math.Min(chunkLength, start + 0.2); // last token: no end given, assume a short syllable
                    words.Add(new Unit(chunk.Start + start, chunk.Start + Math.Max(start, end), tokens[i]));
                }
            }
            if (text.Length > 0)
            {
                pieces.Add(new Piece(chunk.Start, chunk.End, text, words));
            }
        }
        decode.Stop();
        notes.Add(anyTimes ? "有逐字时间戳（没有给时长的，用下一个字的开始当结束，最后一个字按 0.2 秒估）" : "没有逐字时间戳，只有语音块的起止");
        return (load.Elapsed.TotalSeconds, decode.Elapsed.TotalSeconds, pieces, notes);
    }

    private static string Find(string dir, string pattern)
    {
        string[] found = Directory.GetFiles(dir, pattern, SearchOption.AllDirectories)
            .OrderBy(f => f.Contains("int8", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(f => f.Length)
            .ToArray();
        return found.Length > 0 ? found[0] : throw new FileNotFoundException($"{dir} 里没有 {pattern}");
    }
}

/// <summary>
/// Hands whisper.cpp's text over byte for byte (as Latin-1), so a Chinese character split
/// across two tokens can be put back together instead of turning into U+FFFD.
/// </summary>
internal sealed class RawBytesPool : IStringPool
{
    public string? GetStringUtf8(IntPtr nativePointer)
    {
        if (nativePointer == IntPtr.Zero)
        {
            return null;
        }
        int length = 0;
        while (Marshal.ReadByte(nativePointer, length) != 0)
        {
            length++;
        }
        var bytes = new byte[length];
        Marshal.Copy(nativePointer, bytes, 0, length);
        return Encoding.Latin1.GetString(bytes);
    }

    public void ReturnString(string? returnedString)
    {
    }

    public static string Decode(string? latin1) => Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(latin1 ?? ""));
}
