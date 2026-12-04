using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmartCut.Core;
using SmartCut.Llm;
using SmartCut.Media;
using SmartCut.Pipeline;

namespace SmartCut.Tests;

/// <summary>
/// The C# workflow end to end on a golden recording: analysis with a stand-in recogniser, the
/// rule edit, the render (one decode, mixed audio, stems), subtitles, the task report, the FCP7
/// XML, and the plans, whose hashes the real Python edit_plan confirms where Python is there
/// (PythonEdition). Then the Premiere smart edit on a panel sequence.
/// </summary>
public class CutPipelineTests
{
    /// <summary>Only the talking stretches in the first 20 s and between 40 and 60 s get a transcript.</summary>
    private static StandInRecognizer Partial() => new(start => start < 20.0 || (start >= 40.0 && start < 60.0));

    private static bool Ready(out string ffmpeg, out string repo, out string python)
    {
        ffmpeg = Environment.GetEnvironmentVariable("SMARTCUT_FFMPEG") ?? "";
        repo = Environment.GetEnvironmentVariable("SMARTCUT_REPO") ?? "";
        PythonEdition.TryGet(out python);
        if (ffmpeg.Length == 0 || repo.Length == 0)
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "CI 里必须设置 SMARTCUT_FFMPEG 和 SMARTCUT_REPO");
            return false;
        }
        return true;
    }

    [Fact]
    public void CutsRendersAndWritesEverything()
    {
        if (!Ready(out string ffmpeg, out string repo, out string python))
        {
            return;
        }
        using var folder = new TempFolder();
        string source = Path.Combine(folder.Path, "录像 01.mkv");
        File.Copy(Path.Combine(GoldenData.Dir, "media", "obs.mkv"), source);
        string output = Path.Combine(folder.Path, "导出");
        string index = Path.Combine(folder.Path, "索引");
        var log = new List<string>();
        var options = new CutOptions { Source = source, Home = repo, OutputDir = output, IndexDir = index, Ffmpeg = ffmpeg, KeepRatio = 0.75 };

        var pipeline = new CutPipeline(options, Partial, log.Add);
        EditOutcome edit = pipeline.Edit();
        string logs = string.Join("\n", log);
        Assert.True(edit.Spans.Count > 0, logs);
        double kept = edit.Spans.Sum(s => s.End - s.Start);
        Assert.True(kept < 60.0, $"无对白长段应被删掉，实际保留 {kept} 秒\n{logs}");
        Assert.True(kept > 15.0, $"台词应被保留，实际保留 {kept} 秒\n{logs}");
        string[] plans = Directory.GetFiles(Path.Combine(index, "plans"), "*.json").Select(f => Path.GetFileName(f)).Order().ToArray();
        Assert.Contains(plans, p => p.StartsWith("editor-", StringComparison.Ordinal));
        Assert.Contains(plans, p => p.StartsWith("boundary-", StringComparison.Ordinal));
        Assert.Contains(plans, p => p.StartsWith("transition-", StringComparison.Ordinal));
        if (log.Any(line => line.StartsWith("⑤ 导演", StringComparison.Ordinal)))
        {
            // Gameplay mode: the director reviewed the text, wrote its plan and its audit into the index.
            Assert.Contains(plans, p => p.StartsWith("director-", StringComparison.Ordinal));
            Assert.Contains("director_audit", File.ReadAllText(Path.Combine(index, "index.json"), Encoding.UTF8), StringComparison.Ordinal);
        }
        Assert.Contains("source.sha256.json", plans);

        RenderOutcome done = pipeline.Render(edit);
        logs = string.Join("\n", log);
        MediaInfo video = MediaProbe.Probe(done.Video, ffmpeg);
        // Crossfades and sound glue overlap both sides, so the video is the kept spans less those overlaps.
        double rendered = done.Minutes * 60.0;
        Assert.True(Math.Abs(video.Duration - rendered) < 0.2, $"成片 {video.Duration} 秒，时间轴 {rendered} 秒\n{logs}");
        Assert.True(rendered <= kept + 0.01 && rendered > kept - (0.5 * edit.Seams.Count) - 0.01, $"时间轴 {rendered} 秒，保留段合计 {kept} 秒\n{logs}");
        Assert.Equal(edit.Spans.Count - 1, edit.Seams.Count);
        Assert.Contains(log, line => line.StartsWith("⑥ 转场：", StringComparison.Ordinal));
        Assert.Equal(1920, video.Width);
        Assert.Equal(1080, video.Height);
        Assert.Single(video.AudioStreams); // conf\autocut.json mixes its render.tracks [0, 1] into one stream
        Assert.Equal(2, done.Stems.Count); // ... and exports each as a stem (export_stems)
        Assert.All(done.Stems.Values, path => Assert.True(new FileInfo(path).Length > 44));
        Assert.NotNull(done.Subtitles);
        Assert.NotNull(done.Ass);
        string assText = File.ReadAllText(done.Ass!, Encoding.UTF8);
        Assert.Contains("PlayResX: 1920", assText, StringComparison.Ordinal);
        Assert.Contains("Dialogue: 0,", assText, StringComparison.Ordinal);
        string srt = File.ReadAllText(done.Subtitles!, Encoding.UTF8);
        Assert.Contains(" --> ", srt, StringComparison.Ordinal);
        Assert.Contains("子枫", srt, StringComparison.Ordinal); // conf/asr_terms.txt: 子凤 → 子枫
        Assert.True(File.Exists(done.Report));
        string xml = File.ReadAllText(pipeline.ExportXml(edit), Encoding.UTF8);
        Assert.Contains("<xmeml version=\"5\">", xml, StringComparison.Ordinal);
        Assert.Contains("<timebase>30</timebase>", xml, StringComparison.Ordinal);

        // The same material and settings again: the index is reused and every plan comes out identical.
        log.Clear();
        EditOutcome again = new CutPipeline(options, () => throw new InvalidOperationException("不应重新识别"), log.Add).Edit();
        Assert.Contains(log, line => line.Contains("跳过分析", StringComparison.Ordinal));
        Assert.Equal(edit.PlanPath, again.PlanPath);
        Assert.Equal(edit.Plan["plan_sha256"], again.Plan["plan_sha256"]);

        // Python recomputes the task seed and plan hash of every C# plan.
        if (python.Length == 0)
        {
            return;
        }
        string script = """
            import glob, json, os, sys
            sys.path.insert(0, sys.argv[1])
            import edit_plan
            rows = []
            for path in sorted(glob.glob(os.path.join(sys.argv[2], "*-*.json"))):
                with open(path, encoding="utf-8") as handle:
                    plan = json.load(handle)["plan"]
                core = {k: v for k, v in plan.items() if k not in ("task_seed", "plan_sha256")}
                hashed = {k: v for k, v in plan.items() if k != "plan_sha256"}
                rows.append({"file": os.path.basename(path),
                             "seed": edit_plan.sha256_value(core) == plan["task_seed"],
                             "sha": edit_plan.sha256_value(hashed) == plan["plan_sha256"]})
            print(json.dumps(rows))
            """;
        string scriptPath = Path.Combine(folder.Path, "check.py");
        File.WriteAllText(scriptPath, script);
        var info = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string arg in new[] { scriptPath, repo, Path.Combine(index, "plans") })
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
        Assert.Equal(plans.Count(p => p.Contains('-')), verdict.RootElement.GetArrayLength());
        foreach (JsonElement row in verdict.RootElement.EnumerateArray())
        {
            Assert.True(row.GetProperty("seed").GetBoolean() && row.GetProperty("sha").GetBoolean(), $"Python 不认 C# 计划的哈希：{row}");
        }
    }

    /// <summary>
    /// As the editor: deletes every no-speech (G) event it may write, and remembers the questions.
    /// As the writer: one summary per batch and one chapter over all of them.
    /// </summary>
    private sealed class DropGaps : IChatModel
    {
        public List<string> Questions { get; } = [];

        public List<string> WriterQuestions { get; } = [];

        public string Describe => "测试模型";

        public string ReviewedBy => "test-model";

        public string Chat(string system, string user, int maxTokens = 400, double temperature = 0.3, CancellationToken cancel = default)
        {
            if (user.Contains("时间轴段摘要：", StringComparison.Ordinal))
            {
                WriterQuestions.Add(user);
                MatchCollection chunks = Regex.Matches(user, @"^(B\d+) / ", RegexOptions.Multiline);
                return $"1|{chunks[0].Groups[1].Value}|{chunks[^1].Groups[1].Value}|整段录像|只留关键\n主线：测试主线";
            }
            if (user.Contains("时间轴事件：", StringComparison.Ordinal) && !user.Contains("只允许这些 ID", StringComparison.Ordinal))
            {
                WriterQuestions.Add(user);
                return "摘要：说话和等待\n重要度：3\n关键：" + Regex.Match(user, @"^(U\d+) \| U ", RegexOptions.Multiline).Groups[1].Value;
            }
            Questions.Add(user);
            string writable = Regex.Match(user, "只允许这些 ID：([^】]*)】").Groups[1].Value;
            var gaps = writable.Split(',').Where(id => id.StartsWith('G')).ToList();
            return JsonSerializer.Serialize(new Dictionary<string, object> { ["delete_events"] = gaps, ["delete_ranges"] = Array.Empty<string>(), ["reason"] = "删掉空场" });
        }
    }

    [Fact]
    public void ModelEditorMakesTheFirstCut()
    {
        if (!Ready(out string ffmpeg, out string repo, out _))
        {
            return;
        }
        using var folder = new TempFolder();
        string source = Path.Combine(folder.Path, "model.mkv");
        File.Copy(Path.Combine(GoldenData.Dir, "media", "obs.mkv"), source);
        string index = Path.Combine(folder.Path, "索引");
        var model = new DropGaps();
        var log = new List<string>();
        var options = new CutOptions
        {
            Source = source, Home = repo, OutputDir = Path.Combine(folder.Path, "导出"), IndexDir = index, Ffmpeg = ffmpeg,
            KeepRatio = 0.6, ChatModel = model,
        };
        EditOutcome edit = new CutPipeline(options, Partial, log.Add).Edit();
        string logs = string.Join("\n", log);
        Assert.NotEmpty(model.Questions);
        Assert.All(model.Questions, q => Assert.Contains("全片目标约保留 60%", q));
        Assert.Contains("③ 剪辑师（模型）", logs);
        // The writer went first: its script is in the index, readable beside it, and the editor was told the main line.
        Assert.True(model.WriterQuestions.Count >= 2, logs);
        Assert.Contains("② 编剧：按medium力度整理全片剧本…", logs);
        var script = (Dictionary<string, object?>)IndexData.Load(index)["script"]!;
        Assert.Equal("测试主线", script["mainline"]);
        Assert.Equal("整段录像", ((Dictionary<string, object?>)((List<object?>)script["sections"]!)[0]!)["title"]);
        Assert.Contains("**主线**：测试主线", File.ReadAllText(Path.Combine(index, "剧本.md"), Encoding.UTF8), StringComparison.Ordinal);
        Assert.All(model.Questions, q => Assert.Contains("测试主线", q));
        Assert.Contains("模型理由：第1批：删掉空场", logs);
        var evidence = (Dictionary<string, object?>)edit.Plan["evidence"]!;
        var editor = (Dictionary<string, object?>)evidence["model_editor"]!;
        Assert.Equal("test-model", editor["reviewed_by"]);
        Assert.Equal("local", editor["backend_signature"]);
        Assert.False(evidence.ContainsKey("editor"));
        double kept = edit.SemanticSpans.Sum(s => s.End - s.Start);
        Assert.True(kept < edit.Index.Duration - 5.0, $"模型删掉的空场应体现在初剪里（保留 {kept} 秒）\n{logs}");
        Assert.True(edit.Spans.Count > 0, logs);

        // The same edit again: the script still fits, so the writer is not asked.
        model.WriterQuestions.Clear();
        log.Clear();
        new CutPipeline(options, Partial, log.Add).Edit();
        Assert.Empty(model.WriterQuestions);
        Assert.Contains(log, line => line.Contains("② 编剧：现有剧本已匹配medium力度", StringComparison.Ordinal));

        // Rules asked for: the model is not consulted.
        model.Questions.Clear();
        log.Clear();
        new CutPipeline(options with { Editor = EditorChoice.Rule }, Partial, log.Add).Edit();
        Assert.Empty(model.Questions);
        Assert.Empty(model.WriterQuestions);
        Assert.Contains(log, line => line.Contains("规则初剪", StringComparison.Ordinal));

        // Another AI backend: the index made for "local" is stale (index_freshness), so analysis runs again.
        log.Clear();
        var stale = new CutPipeline(options with { BackendSignature = "api:other" }, () => throw new InvalidOperationException("需要重新识别"), log.Add);
        Assert.Equal("需要重新识别", Assert.Throws<InvalidOperationException>(() => stale.Edit()).Message);
        Assert.Contains(log, line => line.Contains("ai_backend_changed", StringComparison.Ordinal));
    }

    [Fact]
    public void RendersSelectedTracksApartWhenNotMixing()
    {
        if (!Ready(out string ffmpeg, out _, out _))
        {
            return;
        }
        using var folder = new TempFolder();
        string source = Path.Combine(GoldenData.Dir, "media", "obs.mkv");
        string output = Path.Combine(folder.Path, "成片 01.mp4");
        var render = new Dictionary<string, object?>
        {
            ["crf"] = 30L, ["x264_preset"] = "ultrafast", ["audio_bitrate"] = "96k", ["encoder"] = "x264",
            ["mix_tracks"] = false, ["scale"] = "640:-2", ["export_stems"] = false,
        };
        var spans = new List<Interval> { new(1.0, 3.5), new(10.0, 12.0), new(30.25, 31.0) };
        var progress = new List<double>();
        RenderResult result = Renderer.Render(source, spans, output, render, ffmpeg, [3, 1], progress: progress.Add);
        MediaInfo video = MediaProbe.Probe(output, ffmpeg);
        Assert.True(Math.Abs(video.Duration - 5.25) < 0.15, $"成片 {video.Duration} 秒");
        Assert.Equal(2, video.AudioStreams.Count);
        Assert.Equal(640, video.Width);
        Assert.Equal(360, video.Height);
        Assert.Equal(new[] { 3, 1 }, result.Tracks);
        Assert.Equal(3, result.Timeline.Count);
        Assert.Equal(1.0, progress[^1]);
        Assert.Empty(Directory.GetDirectories(folder.Path)); // the work folder is gone
    }

    [Fact]
    public void PremiereSmartEditPlansDeletesAndWritesBothSubtitleTracks()
    {
        if (!Ready(out string ffmpeg, out _, out _))
        {
            return;
        }
        using var folder = new TempFolder();
        string home = Path.Combine(folder.Path, "SmartCut");
        Directory.CreateDirectory(Path.Combine(home, "conf"));
        Directory.CreateDirectory(Path.Combine(home, "工作目录"));
        File.WriteAllText(Path.Combine(home, "conf", "settings.json"), """{"keep_ratio": 0.75, "autocut_tracks": "4", "edit_mode": "general"}""");
        string media = Path.Combine(folder.Path, "素材", "录像 01.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(media)!);
        File.Copy(Path.Combine(GoldenData.Dir, "media", "obs.mkv"), media);
        File.WriteAllText(Path.Combine(home, "工作目录", "pr_sequence.txt"), string.Join("\n",
            "SEQ|序列 01|1|4|75",
            "PROJECT|" + Path.Combine(folder.Path, "工程.prproj"),
            "TRACK|A|1|0",
            "TRACK|A|4|0",
            $"V|1|0|75|0|75|录像 01.mkv|{media}",
            $"A|1|0|75|0|75|录像 01.mkv|{media}",
            $"A|4|0|75|0|75|录像 01.mkv|{media}"), new UTF8Encoding(false));

        var messages = new List<Dictionary<string, object?>>();
        PremiereSmartEdit.Run(home, Partial, messages.Add);
        string logs = string.Join("\n", messages.Where(m => m.ContainsKey("log")).Select(m => m["log"]));
        Dictionary<string, object?>? error = messages.FirstOrDefault(m => m.ContainsKey("error"));
        Assert.True(error is null, $"{error?["error"]}\n{logs}");
        var result = (Dictionary<string, object?>)messages.Single(m => m.ContainsKey("result"))["result"]!;
        Assert.Equal(new long[] { 3 }, ((List<object?>)result["tracks"]!).Cast<long>());
        Assert.Equal("general", result["mode"]);
        var ranges = (List<object?>)result["ranges"]!;
        Assert.NotEmpty(ranges);
        Assert.Equal((long)ranges.Count, result["count"]);
        Assert.True((double)result["expected_shorten"]! > 10.0, logs);
        var ops = (List<object?>)result["ops"]!;
        Assert.Contains(ops, op => ((Dictionary<string, object?>)op!).TryGetValue("k", out object? key) && Equals(key, "Q"));
        string project = (string)result["project_path"]!;
        Assert.Equal(Path.Combine(folder.Path, "素材", "导出"), Path.GetDirectoryName(project));
        Assert.EndsWith("_可编辑工程.prproj", project, StringComparison.Ordinal);
        var tracks = (List<object?>)result["subtitle_tracks"]!;
        Assert.Equal(2, tracks.Count);
        foreach (Dictionary<string, object?> track in tracks.Cast<Dictionary<string, object?>>())
        {
            Assert.True(File.Exists((string)track["path"]!), logs);
            Assert.Equal(result["subtitle_count"], track["count"]);
        }
        Assert.Contains("机器", File.ReadAllText((string)((Dictionary<string, object?>)tracks[0]!)["path"]!, Encoding.UTF8), StringComparison.Ordinal);
        Assert.Contains("機器", File.ReadAllText((string)((Dictionary<string, object?>)tracks[1]!)["path"]!, Encoding.UTF8), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(home, "工作目录", "索引", "录像 01", "index.json")));
        Assert.Contains("SMART_EDIT", File.ReadAllText(Path.Combine(home, "工作目录", "sync_server.log"), Encoding.UTF8), StringComparison.Ordinal);
    }
}
