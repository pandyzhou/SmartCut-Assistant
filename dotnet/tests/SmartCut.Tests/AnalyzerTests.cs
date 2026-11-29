using System.Diagnostics;
using System.Text.Json;
using SmartCut.Analyze;
using SmartCut.Asr;
using SmartCut.Media;
using SmartCut.Core.Analysis;
using SmartCut.Core.Asr;

namespace SmartCut.Tests;

/// <summary>
/// The C# analyzer end to end on a golden media file, with a stand-in recogniser; then the
/// real Python code judges the index: index_freshness must accept it as fresh, and the
/// editors' loaders must read it (same sentence and evidence counts).
/// </summary>
public class AnalyzerTests
{
    /// <summary>Hears one sentence per talking stretch, one "word" per character, evenly timed.</summary>
    private sealed class StandIn : ISpeechRecognizer
    {
        public string EngineName => "test-stand-in";

        public IReadOnlyList<AsrSegment> Transcribe(float[] samples, Dictionary<string, object?> asrProfile, Action<string> log, CancellationToken cancel)
        {
            (float[] rms, double hop) = AudioAnalysis.Energy(samples);
            var segments = new List<AsrSegment>();
            int n = 0;
            foreach ((double start, double end) in AudioAnalysis.SpeechRuns(rms, hop))
            {
                string text = n++ % 3 == 0 ? "子凤说的硅盐定" : "我们先做好机器";
                double each = (end - start) / text.Length;
                var words = text.Select((c, i) => new AsrWord(start + (i * each), start + ((i + 1) * each), c.ToString(), 0.9)).ToList();
                segments.Add(new AsrSegment(start, end, text, words, -0.2, 0.01));
            }
            return segments;
        }
    }

    [Fact]
    public void WritesAnIndexPythonAcceptsAsFresh()
    {
        string? ffmpeg = Environment.GetEnvironmentVariable("SMARTCUT_FFMPEG");
        string? repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO");
        string? python = Environment.GetEnvironmentVariable("SMARTCUT_PYTHON");
        if (string.IsNullOrEmpty(ffmpeg) || string.IsNullOrEmpty(repo) || string.IsNullOrEmpty(python))
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_FFMPEG、SMARTCUT_REPO 和 SMARTCUT_PYTHON");
            return;
        }
        string media = Path.Combine(GoldenData.Dir, "media", "obs.mkv");
        using var folder = new TempFolder();
        string source = Path.Combine(folder.Path, "录像 01.mkv");
        File.Copy(media, source);
        string outDir = Path.Combine(folder.Path, "索引");
        var log = new List<string>();

        Dictionary<string, object?> result = Analyzer.Run(new AnalyzeOptions(source, outDir, repo, Ffmpeg: ffmpeg), new StandIn(), log.Add);

        string indexJson = Path.Combine(outDir, "index.json");
        Assert.True(File.Exists(indexJson), string.Join("\n", log));
        Assert.Equal(4, ((List<object?>)result["audio_streams"]!).Count);
        Assert.NotEmpty((List<object?>)result["segments"]!);
        Assert.Contains(log, line => line.Contains("人名/系列名纠正", StringComparison.Ordinal) || line.Contains("术语", StringComparison.Ordinal));

        string script = """
            import json, sys
            sys.path.insert(0, sys.argv[1])
            import autocut, index
            path, source, folder = sys.argv[2], sys.argv[3], sys.argv[4]
            fresh = index.index_freshness(path, source, index_path=path)
            data = autocut.load_index(folder)
            evidence = index.get_segment_evidence(data)
            print(json.dumps({"reusable": fresh.get("reusable"), "reason": fresh.get("reason"),
                              "segments": len(data.get("segments") or []), "evidence": len(evidence),
                              "ids": [row["segment_id"] for row in evidence][:3],
                              "texts": [row[2] for row in data["segments"]][:3]}, ensure_ascii=False))
            """;
        string scriptPath = Path.Combine(folder.Path, "check.py");
        File.WriteAllText(scriptPath, script);
        var info = new ProcessStartInfo(python)
        {
            WorkingDirectory = repo,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        foreach (string arg in new[] { scriptPath, repo, indexJson, source, outDir })
        {
            info.ArgumentList.Add(arg);
        }
        info.Environment["PYTHONUTF8"] = "1";
        using Process process = Process.Start(info)!;
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stderr);
        using JsonDocument verdict = JsonDocument.Parse(stdout.Trim().Split('\n')[^1]);
        JsonElement v = verdict.RootElement;
        Assert.True(v.GetProperty("reusable").GetBoolean(), $"Python 认为索引过期：{v.GetProperty("reason").GetString()}");
        Assert.Equal(((List<object?>)result["segments"]!).Count, v.GetProperty("segments").GetInt32());
        Assert.Equal(v.GetProperty("segments").GetInt32(), v.GetProperty("evidence").GetInt32());
        Assert.Equal("s000001", v.GetProperty("ids")[0].GetString());
        Assert.StartsWith("子枫", v.GetProperty("texts")[0].GetString(), StringComparison.Ordinal); // conf/asr_terms.txt: 子凤 → 子枫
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
