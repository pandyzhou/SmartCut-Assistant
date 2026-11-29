using SmartCut.Asr;
using SmartCut.Core.Asr;
using SmartCut.Core.Net;

namespace SmartCut.Tests;

/// <summary>
/// SenseVoice for real: the product's pinned downloader fetches the model into
/// SMARTCUT_ASR_MODELS (CI keeps that folder in its cache), then sherpa-onnx's own Mandarin
/// sample is recognised.
/// </summary>
public class SenseVoiceTests
{
    private const string SampleUrl =
        "https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/test_wavs/zh.wav";

    [Fact]
    public async Task RecognisesMandarinWithCharacterTimes()
    {
        string? models = Environment.GetEnvironmentVariable("SMARTCUT_ASR_MODELS");
        if (string.IsNullOrEmpty(models))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_ASR_MODELS");
            return;
        }
        var log = new List<string>();
        string wav = await EnsureModelsAndSampleAsync(models, log);
        float[] samples = ReadPcm16(wav);

        using var recognizer = new SenseVoiceRecognizer(models, threads: 2);
        IReadOnlyList<AsrSegment> segments = recognizer.Transcribe(samples, [], log.Add, CancellationToken.None);

        string text = string.Concat(segments.Select(s => s.Text));
        Assert.True(text.Contains("开放时间早上9点至下午5点", StringComparison.Ordinal), $"识别结果：{text}\n{string.Join("\n", log)}");
        List<AsrWord> words = segments.SelectMany(s => s.Words).ToList();
        Assert.NotEmpty(words);
        Assert.All(words.Zip(words.Skip(1)), pair => Assert.True(pair.First.Start <= pair.Second.Start));
        double seconds = samples.Length / 16000.0;
        Assert.All(words, w => Assert.True(w.End >= w.Start && w.Start >= 0 && w.End <= seconds + 0.5));
        Assert.StartsWith("sherpa-onnx/", recognizer.EngineName, StringComparison.Ordinal);
    }

    /// <summary>The pinned model files and sherpa-onnx's Mandarin sample ("开放时间早上9点至下午5点。") in the models folder.</summary>
    internal static async Task<string> EnsureModelsAndSampleAsync(string models, List<string> log)
    {
        Assert.True(await PinnedDownloader.EnsureAsync(models, AsrModels.SenseVoice, log.Add), string.Join("\n", log));
        string wav = Path.Combine(models, "test", "zh.wav");
        if (!File.Exists(wav) || new FileInfo(wav).Length != 178988)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(wav)!);
            using var http = new HttpClient();
            await File.WriteAllBytesAsync(wav, await http.GetByteArrayAsync(SampleUrl));
        }
        return wav;
    }

    internal static float[] ReadPcm16(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            string tag = System.Text.Encoding.ASCII.GetString(data, pos, 4);
            int size = BitConverter.ToInt32(data, pos + 4);
            if (tag == "data")
            {
                int count = Math.Min(size, data.Length - pos - 8) / 2;
                return Enumerable.Range(0, count).Select(i => BitConverter.ToInt16(data, pos + 8 + (2 * i)) / 32768f).ToArray();
            }
            pos += 8 + size + (size & 1);
        }
        throw new InvalidDataException("没有 data 块");
    }
}
