using System.Diagnostics;
using System.Text.Json;
using SmartCut.Analyze;
using SmartCut.Asr;
using SmartCut.Media;
using SmartCut.Core.Analysis;
using SmartCut.Core.Asr;

namespace SmartCut.Tests;

/// <summary>
/// The C# analyzer end to end on a golden media file, with a stand-in recogniser.
/// </summary>
public class AnalyzerTests
{
    [Fact]
    public void WritesAnIndexPythonAcceptsAsFresh()
    {
        string? ffmpeg = Environment.GetEnvironmentVariable("SMARTCUT_FFMPEG");
        string? repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO");
        if (string.IsNullOrEmpty(ffmpeg) || string.IsNullOrEmpty(repo))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_FFMPEG 和 SMARTCUT_REPO");
            return;
        }
        string media = Path.Combine(GoldenData.Dir, "media", "obs.mkv");
        using var folder = new TempFolder();
        string source = Path.Combine(folder.Path, "录像 01.mkv");
        File.Copy(media, source);
        string outDir = Path.Combine(folder.Path, "索引");
        var log = new List<string>();

        Dictionary<string, object?> result = Analyzer.Run(new AnalyzeOptions(source, outDir, repo, Ffmpeg: ffmpeg), new StandInRecognizer(), log.Add);

        string indexJson = Path.Combine(outDir, "index.json");
        Assert.True(File.Exists(indexJson), string.Join("\n", log));
        Assert.Equal(4, ((List<object?>)result["audio_streams"]!).Count);
        Assert.NotEmpty((List<object?>)result["segments"]!);
        Assert.Contains(log, line => line.Contains("人名/系列名纠正", StringComparison.Ordinal) || line.Contains("术语", StringComparison.Ordinal));
    }

    /// <summary>The real recogniser through the whole analysis: sherpa-onnx's Mandarin sample two seconds into a video.</summary>
    [Fact]
    public async Task AnalysesRealSpeechWithSenseVoice()
    {
        string? ffmpeg = Environment.GetEnvironmentVariable("SMARTCUT_FFMPEG");
        string? repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO");
        string? models = Environment.GetEnvironmentVariable("SMARTCUT_ASR_MODELS");
        if (string.IsNullOrEmpty(ffmpeg) || string.IsNullOrEmpty(repo) || string.IsNullOrEmpty(models))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_FFMPEG、SMARTCUT_REPO 和 SMARTCUT_ASR_MODELS");
            return;
        }
        var log = new List<string>();
        string wav = await SenseVoiceTests.EnsureModelsAndSampleAsync(models, log);
        using var folder = new TempFolder();
        string video = Path.Combine(folder.Path, "口播.mp4");
        FfmpegRun made = Ffmpeg.Run(ffmpeg,
        [
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "color=c=gray:s=160x120:r=10:d=12", "-i", wav,
            "-filter_complex", "[1:a]adelay=delays=2000:all=1,apad[a]", "-map", "0:v", "-map", "[a]", "-t", "12",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", video,
        ]);
        Assert.True(made.ExitCode == 0, System.Text.Encoding.UTF8.GetString(made.Stderr));

        using var recognizer = new SenseVoiceRecognizer(models, threads: 2);
        Dictionary<string, object?> result = Analyzer.Run(
            new AnalyzeOptions(video, Path.Combine(folder.Path, "索引"), repo, Ffmpeg: ffmpeg), recognizer, log.Add);

        var segments = ((List<object?>)result["segments"]!).Cast<List<object?>>().ToList();
        var evidence = ((List<object?>)result["segment_evidence"]!).Cast<Dictionary<string, object?>>().ToList();
        string text = string.Concat(segments.Select(s => (string)s[2]!));
        Assert.True(text.Contains("时间早上9点至下午5点", StringComparison.Ordinal), $"识别结果：{text}\n{string.Join("\n", log)}");
        Assert.Equal(segments.Count, evidence.Count);
        Assert.NotEmpty((List<object?>)evidence[0]["words"]!);
        Assert.InRange((double)segments[0][0]!, 1.4, 3.0);
        Assert.Equal("smartcut-dotnet/sherpa-onnx/sense-voice-int8-2024-07-17", ((Dictionary<string, object?>)result["asr_profile"]!)["engine"]);
    }
}
