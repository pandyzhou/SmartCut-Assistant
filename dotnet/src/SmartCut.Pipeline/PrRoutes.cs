using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Core.Analysis;
using SmartCut.Core.Premiere;

namespace SmartCut.Pipeline;

/// <summary>
/// The Premiere panel routes sync_server served in Python: the model's view of the current
/// sequence (clips with the lines they cover), the most recently cut timeline, the standalone
/// transcription's track choice and timeline audio, and pr_engine's AI step and whole-sequence plan.
/// </summary>
public static class PrRoutes
{
    public const string SubtitleCacheSchema = "smartcut.sequence-subtitle-cache.v1";

    public static string WorkRoot(string home) => Path.Combine(home, "工作目录");

    public static string IndexRoot(string home) => Path.Combine(WorkRoot(home), "索引");

    public static string SubtitleDir(string home) => Path.Combine(WorkRoot(home), "序列字幕");

    private static Dictionary<string, object?>? ReadJson(string path)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
            return PyObj.FromJson(doc.RootElement) as Dictionary<string, object?>;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>os.path.normcase(os.path.abspath(path)) on Windows.</summary>
    public static string NormCase(string path)
    {
        try
        {
            return Path.GetFullPath(path).Replace('/', '\\').ToLowerInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.ToLowerInvariant();
        }
    }

    private static IEnumerable<string> Folders(string work)
    {
        try
        {
            return Directory.GetDirectories(work).OrderBy(d => d, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>find_index: the index whose source is this file.</summary>
    public static (Dictionary<string, object?> Data, string Dir)? FindIndex(string work, string source)
    {
        if (string.IsNullOrEmpty(source) || !Directory.Exists(work))
        {
            return null;
        }
        string target = NormCase(source);
        foreach (string dir in Folders(work))
        {
            string path = Path.Combine(dir, "index.json");
            if (!File.Exists(path) || ReadJson(path) is not { } data)
            {
                continue;
            }
            string found = NormCase(PyObj.Str(data.GetValueOrDefault("source") ?? ""));
            if (found.Length > 0 && found == target)
            {
                return (data, dir);
            }
        }
        return null;
    }

    /// <summary>_segment_energy: the line's mean level from the index's per-second levels.</summary>
    public static double? SegmentEnergy(Dictionary<string, object?> data, double a, double b)
    {
        IReadOnlyList<object?> levels = PyObj.Items((data.GetValueOrDefault("analysis") as Dictionary<string, object?>)?.GetValueOrDefault("audio_1s"));
        if (levels.Count == 0)
        {
            return null;
        }
        int lo = Math.Max(0, (int)a);
        int hi = Math.Min(levels.Count, Math.Max(lo + 1, (int)b + 1));
        var values = new List<double>();
        for (int i = lo; i < hi; i++)
        {
            if (PyObj.Float(levels[i]) is double v)
            {
                values.Add(v);
            }
        }
        return values.Count == 0 ? null : Py.Sum(values) / values.Count;
    }

    /// <summary>_energy_word: 响 / 中 / 轻.</summary>
    public static string EnergyWord(double? db) => db switch
    {
        null => "",
        >= -20.0 => "响",
        >= -35.0 => "中",
        _ => "轻",
    };

    private static string Squeeze(string text, int limit) => PyStr.Head(string.Join(" ", PyText.SplitWhitespace(text)), limit);

    /// <summary>_selected_transcription_tracks: the panel's chosen A tracks, else every unmuted audio track.</summary>
    public static List<long> SelectedTranscriptionTracks(PrSequence sequence, IReadOnlyList<long> configured)
    {
        var available = sequence.Audio.Select(c => c.Track).Where(t => t > 0).Distinct().Order().ToList();
        if (available.Count == 0)
        {
            throw new ArgumentException("当前序列没有可转写的音频片段");
        }
        if (configured.Count > 0)
        {
            var missing = configured.Where(t => !available.Contains(t)).ToList();
            if (missing.Count > 0)
            {
                throw new ArgumentException("所选音轨不在当前序列：" + string.Join(", ", missing.Select(t => $"A{t}")));
            }
            return configured.Distinct().Order().ToList();
        }
        var muted = new Dictionary<long, bool?>();
        foreach (PrTrack track in sequence.Tracks.Where(t => t.Kind.ToUpperInvariant() == "A"))
        {
            muted[track.Track] = track.Muted;
        }
        var active = available.Where(t => muted.GetValueOrDefault(t) != true).ToList();
        if (active.Count == 0)
        {
            throw new ArgumentException("当前序列的音频轨都已静音，请手动选择需要转写的音轨");
        }
        return active;
    }

    /// <summary>The configured track numbers of audio-settings (track_numbers).</summary>
    public static List<long> ConfiguredTracks(Dictionary<string, object?> settings) =>
        PyObj.Items(settings.GetValueOrDefault("track_numbers")).Select(v => (long)(PyObj.Float(v) ?? 0)).ToList();

    /// <summary>_sequence_duration: the real timeline length including silent gaps (at most four hours).</summary>
    public static double SequenceDuration(PrSequence sequence)
    {
        var values = new List<double>();
        if (sequence.Head.Count > 4 && double.TryParse(sequence.Head[4].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double head))
        {
            values.Add(head);
        }
        values.AddRange(sequence.Clips.Select(c => c.End));
        double duration = values.Count > 0 ? values.Max() : 0.0;
        if (!(duration > 0.0 && duration <= 4 * 3600))
        {
            throw new ArgumentException("独立字幕单次支持 4 小时以内的序列；请分段转写，避免内存不足");
        }
        return duration;
    }

    /// <summary>
    /// _assemble_sequence_audio: the selected A tracks decoded into their places on the timeline
    /// (silent gaps stay silent; clips whose source length differs are resampled to the timeline
    /// length). <paramref name="load"/>(path, source stream, in, out) decodes 16 kHz mono.
    /// </summary>
    public static (float[] Audio, double Duration, int Decoded) AssembleSequenceAudio(PrSequence sequence, IReadOnlyList<long> trackNumbers,
        Func<string, int, double, double, float[]> load, Action<string> log, List<string> warnings, int sr = 16000)
    {
        var selected = trackNumbers.ToHashSet();
        var clips = sequence.Audio.Where(c => selected.Contains(c.Track)).ToList();
        if (clips.Count == 0)
        {
            throw new ArgumentException("所选音轨在当前序列中没有音频片段");
        }
        double duration = SequenceDuration(sequence);
        var timeline = new float[(int)Math.Ceiling(duration * sr)];
        int decoded = 0;
        var overrides = new Dictionary<(string, long), int>();
        foreach (PrClip clip in clips.OrderBy(c => c.Start).ThenBy(c => c.Track))
        {
            string path = Path.GetFullPath(clip.Path);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("找不到序列音频素材：" + path);
            }
            long track = clip.Track;
            if (clip.End <= clip.Start || clip.Out <= clip.In)
            {
                continue;
            }
            log($"  取 A{track}：时间轴 {Py.FormatFixed(clip.Start, 2)}~{Py.FormatFixed(clip.End, 2)} 秒（素材 {Py.FormatFixed(clip.In, 2)}~{Py.FormatFixed(clip.Out, 2)}）");
            var key = (NormCase(path), track);
            int stream = overrides.TryGetValue(key, out int o) ? o : (int)track - 1;
            float[] samples;
            void Warn(string warning)
            {
                if (!warnings.Contains(warning))
                {
                    warnings.Add(warning);
                    log("  音轨映射提示：" + warning);
                }
            }
            try
            {
                samples = load(path, stream, clip.In, clip.Out);
            }
            catch (Exception first) when (first is not OperationCanceledException)
            {
                if (stream <= 0)
                {
                    throw;
                }
                try
                {
                    samples = load(path, 0, clip.In, clip.Out);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                    throw;
                }
                overrides[key] = 0;
                Warn($"A{track} 位于 PR 目标轨，但素材没有可读的第 {track} 条源音轨；本片段已回退素材源音轨 1");
            }
            if (samples.Length == 0 && stream > 0)
            {
                samples = load(path, 0, clip.In, clip.Out);
                overrides[key] = 0;
                Warn($"A{track} 位于 PR 目标轨，但素材第 {track} 条源音轨为空；本片段已回退素材源音轨 1");
            }
            if (samples.Length == 0)
            {
                throw new InvalidOperationException($"A{track} 音频读取为空：{path}");
            }
            int wanted = Math.Max(1, (int)Math.Round((clip.End - clip.Start) * sr, MidpointRounding.ToEven));
            if (samples.Length != wanted)
            {
                samples = Resample(samples, wanted);
            }
            int begin = Math.Max(0, (int)Math.Round(clip.Start * sr, MidpointRounding.ToEven));
            int finish = Math.Min(timeline.Length, begin + samples.Length);
            if (finish <= begin)
            {
                continue;
            }
            for (int i = begin; i < finish; i++)
            {
                timeline[i] += samples[i - begin];
            }
            decoded++;
        }
        if (decoded == 0 || !timeline.Any(v => Math.Abs(v) > 1e-7))
        {
            throw new ArgumentException("所选音轨没有可识别的声音");
        }
        return (timeline, duration, decoded);
    }

    /// <summary>np.interp(np.linspace(0, n−1, wanted), np.arange(n), samples) cast back to float32.</summary>
    private static float[] Resample(float[] samples, int wanted)
    {
        int n = samples.Length;
        var output = new float[wanted];
        double stop = Math.Max(0, n - 1);
        double step = wanted > 1 ? stop / (wanted - 1) : 0.0;
        for (int i = 0; i < wanted; i++)
        {
            double x = wanted > 1 && i == wanted - 1 ? stop : i * step;
            if (n == 1)
            {
                output[i] = samples[0];
                continue;
            }
            int j = Math.Min((int)Math.Floor(x), n - 1);
            if (j >= n - 1)
            {
                output[i] = samples[n - 1];
                continue;
            }
            double slope = samples[j + 1] - (double)samples[j];
            output[i] = (float)((slope * (x - j)) + samples[j]);
        }
        return output;
    }

    /// <summary>The cached caption rows of the standalone transcription: level and the gap to the next caption.</summary>
    public static List<Dictionary<string, object?>> CacheRows(IReadOnlyList<(double Start, double End, string Text)> captions, float[] audio, double total, int sr = 16000)
    {
        var rows = new List<Dictionary<string, object?>>();
        for (int position = 0; position < captions.Count; position++)
        {
            var (start, end, text) = captions[position];
            int i0 = Math.Max(0, (int)(start * sr)), i1 = Math.Min(audio.Length, (int)(end * sr));
            double rms = 0.0;
            if (i1 > i0)
            {
                var squares = new float[i1 - i0];
                for (int i = i0; i < i1; i++)
                {
                    squares[i - i0] = audio[i] * audio[i];
                }
                rms = MathF.Sqrt(NumpyMath.PairwiseSum(squares) / squares.Length);
            }
            double next = position + 1 < captions.Count ? captions[position + 1].Start : total;
            rows.Add(new Dictionary<string, object?>
            {
                ["a"] = Py.Round(start, 3), ["b"] = Py.Round(end, 3), ["text"] = text,
                ["db"] = Py.Round(20.0 * Math.Log10(Py.Max(rms, 1e-6)), 1), ["gap"] = Py.Round(Py.Max(0.0, next - end), 3),
            });
        }
        return rows;
    }

    /// <summary>
    /// build_view: every video clip of the sequence with the lines it covers — from the
    /// sequence-subtitle cache when it belongs to this sequence, tracks and ASR profile, else
    /// from the source's index mapped onto the timeline.
    /// </summary>
    public static Dictionary<string, object?> BuildView(PrSequence? sequence, string home, IReadOnlyList<long> configuredTracks, string asrSignature)
    {
        if (sequence is null)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "还没有 PR 序列数据（先在面板点「读取当前序列」）" };
        }
        string work = IndexRoot(home);
        string fingerprint = PrWorkflow.SequenceFingerprint(sequence);
        var availableAudio = sequence.Audio.Select(c => c.Track).Where(t => t > 0).ToHashSet();
        HashSet<long> currentTracks;
        try
        {
            currentTracks = SelectedTranscriptionTracks(sequence, configuredTracks).ToHashSet();
        }
        catch (ArgumentException)
        {
            currentTracks = [];
        }
        List<object?>? subRows = null;
        string cachePath = Path.Combine(SubtitleDir(home), "序列字幕.json");
        if (File.Exists(cachePath) && ReadJson(cachePath) is { } cached)
        {
            var cachedTracks = PyObj.Items(cached.GetValueOrDefault("track_numbers")).Select(v => (long)(PyObj.Float(v) ?? 0)).ToHashSet();
            if (cached.GetValueOrDefault("schema") as string == SubtitleCacheSchema
                && cached.GetValueOrDefault("sequence_fingerprint") as string == fingerprint
                && asrSignature.Length > 0 && cached.GetValueOrDefault("asr_profile_signature") as string == asrSignature
                && cachedTracks.Count > 0 && cachedTracks.SetEquals(currentTracks) && cachedTracks.IsSubsetOf(availableAudio)
                && cached.GetValueOrDefault("segments") is List<object?> rows)
            {
                subRows = rows;
            }
        }
        var cache = new Dictionary<string, (Dictionary<string, object?> Data, string Dir)?>();
        var clips = new List<object?>();
        int number = 0;
        foreach (PrClip clip in sequence.Video)
        {
            number++;
            string key = NormCase(clip.Path);
            if (!cache.TryGetValue(key, out var found))
            {
                found = FindIndex(work, clip.Path);
                cache[key] = found;
            }
            var segments = new List<object?>();
            long total = 0;
            if (subRows is not null)
            {
                foreach (Dictionary<string, object?> row in subRows.OfType<Dictionary<string, object?>>())
                {
                    if (PyObj.Float(row.GetValueOrDefault("a")) is not double a || PyObj.Float(row.GetValueOrDefault("b")) is not double b)
                    {
                        continue;
                    }
                    if (b <= clip.Start || a >= clip.End)
                    {
                        continue;
                    }
                    double ta = Py.Max(clip.Start, a), tb = Py.Min(clip.End, b);
                    if (tb <= ta)
                    {
                        continue;
                    }
                    total++;
                    segments.Add(new Dictionary<string, object?>
                    {
                        ["a"] = Py.Round(ta, 2), ["b"] = Py.Round(tb, 2),
                        ["text"] = Squeeze(PyObj.Truthy(row.GetValueOrDefault("text")) ? PyObj.Str(row["text"]) : "", 60),
                        ["db"] = row.GetValueOrDefault("db"), ["gap"] = row.GetValueOrDefault("gap"), ["level"] = null,
                    });
                }
            }
            else if (found is { } index)
            {
                foreach (object? item in PyObj.Items(index.Data.GetValueOrDefault("segments")))
                {
                    IReadOnlyList<object?> segment = PyObj.Items(item);
                    if (segment.Count < 2 || PyObj.Float(segment[0]) is not double a || PyObj.Float(segment[1]) is not double b)
                    {
                        continue;
                    }
                    if (b <= clip.In || a >= clip.Out)
                    {
                        continue;
                    }
                    total++;
                    string text = segment.Count > 2 ? PyObj.Str(segment[2]) : "";
                    double? energy = SegmentEnergy(index.Data, a, b);
                    double ta = clip.Start + (a - clip.In), tb = clip.Start + (b - clip.In);
                    ta = Py.Max(clip.Start, Py.Min(ta, clip.End));
                    tb = Py.Max(clip.Start, Py.Min(tb, clip.End));
                    if (tb <= ta)
                    {
                        continue;
                    }
                    segments.Add(new Dictionary<string, object?>
                    {
                        ["a"] = Py.Round(ta, 2), ["b"] = Py.Round(tb, 2), ["src_a"] = Py.Round(a, 2), ["src_b"] = Py.Round(b, 2),
                        ["text"] = Squeeze(text, 60), ["db"] = energy is double e ? Py.Round(e, 1) : null, ["level"] = EnergyWord(energy),
                    });
                }
            }
            clips.Add(new Dictionary<string, object?>
            {
                ["index"] = (long)number, ["track"] = clip.Track, ["start"] = clip.Start, ["end"] = clip.End, ["in"] = clip.In, ["out"] = clip.Out,
                ["name"] = clip.Name, ["path"] = clip.Path, ["has_index"] = found is not null, ["segments_in_clip"] = total, ["segments"] = segments,
            });
        }
        return new Dictionary<string, object?>
        {
            ["ok"] = true, ["sequence"] = sequence.Name, ["clips"] = clips,
            ["tracks"] = sequence.Tracks.Select(t => (object?)new Dictionary<string, object?> { ["kind"] = t.Kind, ["track"] = t.Track, ["muted"] = t.Muted }).ToList(),
            ["video_count"] = (long)sequence.Video.Count, ["audio_count"] = (long)sequence.Audio.Count,
        };
    }

    /// <summary>_latest_plan: the newest plan in an index folder that has a timeline (final, refined or semantic spans).</summary>
    private static (List<object?> Spans, string Path, DateTime Mtime)? LatestPlan(string indexDir)
    {
        string plans = Path.Combine(indexDir, "plans");
        if (!Directory.Exists(plans))
        {
            return null;
        }
        var files = Directory.GetFiles(plans, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f => (File: f, Mtime: File.GetLastWriteTimeUtc(f))).OrderByDescending(f => f.Mtime).ToList();
        foreach (var (file, mtime) in files)
        {
            if (ReadJson(file) is not { } doc)
            {
                continue;
            }
            var body = doc.GetValueOrDefault("plan") as Dictionary<string, object?> is { Count: > 0 } p ? p : doc;
            object? spans = new[] { "final_render_spans", "refined_spans", "semantic_spans" }.Select(k => body.GetValueOrDefault(k)).FirstOrDefault(PyObj.Truthy);
            if (spans is List<object?> list && list.Count >= 1)
            {
                return (list, file, mtime);
            }
        }
        return null;
    }

    /// <summary>find_latest: the most recently cut index whose source still exists.</summary>
    public static Dictionary<string, object?>? FindLatest(string home)
    {
        string work = IndexRoot(home);
        if (!Directory.Exists(work))
        {
            return null;
        }
        (string Dir, List<object?> Spans, DateTime Mtime, string Path)? best = null;
        foreach (string dir in Folders(work))
        {
            if (LatestPlan(dir) is not { } found)
            {
                continue;
            }
            if (best is null || found.Mtime > best.Value.Mtime)
            {
                best = (dir, found.Spans, found.Mtime, found.Path);
            }
        }
        if (best is not { } chosen)
        {
            return null;
        }
        var data = ReadJson(Path.Combine(chosen.Dir, "index.json")) ?? [];
        string source = PyObj.Str(data.GetValueOrDefault("source") ?? "");
        if (source.Length == 0 || !File.Exists(source))
        {
            return null;
        }
        var spans = chosen.Spans.Select(s => PyObj.Items(s)).Select(s => (object?)new List<object?>
        {
            Py.Round(PyObj.Float(s[0]) ?? 0, 3), Py.Round(PyObj.Float(s[1]) ?? 0, 3),
        }).ToList();
        return new Dictionary<string, object?>
        {
            ["source"] = source, ["name"] = Path.GetFileName(source),
            ["duration"] = Py.Round(PyObj.Float(data.GetValueOrDefault("duration")) ?? 0.0, 3),
            ["track"] = (long)(PyObj.Float(data.GetValueOrDefault("audio_stream_used")) ?? 0),
            ["spans"] = spans, ["count"] = (long)spans.Count, ["plan"] = Path.GetFileName(chosen.Path),
            ["plan_time"] = chosen.Mtime.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            ["index_dir"] = chosen.Dir,
        };
    }

    // ------------------------------------------------------------------ pr_engine

    private const double MinKeepSeconds = 0.10;

    private const string PlanSystem = """
        你在剪一条已经排好的视频。下面是片段的台词，格式「序号 起点~终点 文本」（素材时间）。

        当前力度：{level}（目标保留台词 {keep_low}%~{keep_high}%，即最多删 {drop_pct}%）。
        全片台词共 {speech_sec} 秒，本力度最多删 {budget_sec} 秒。

        只找**最该删的 1~3 处**，只认这两种：
        1. 同一件事明确说了两遍（保留讲得最完整的那一遍）；
        2. 口误且后面马上自己纠正了（只删说错的那一次）。

        其余一律不动——这是教程，每一步操作都有用，**宁可不删，也不要删错**。
        不许删开头第一句，不许删到步骤的目标/过程/结果。

        输出 JSON（不要多余文字）：
        {"delete_ranges": [[起点, 终点]], "reason": "一句话说明删了哪一处、为什么"}

        如果找不到明确的重复或口误，就输出 {"delete_ranges": [], "reason": "没有明确该删的"}。
        """;

    private const string StepSystem = """
        你在剪 Premiere Pro 的时间轴。下面给出当前序列。

        你只需要判断「哪一段该删」，给出区间的起点和终点（时间轴秒数）。
        程序会自动这样执行：
          1. 把播放头移到起点，切一刀（Ctrl+K）；
          2. 把播放头移到终点，做「波纹修剪上一个编辑点到播放头」——
             也就是把起点到终点这段删掉，后面的内容自动补上。

        输出 JSON（不要多余文字）：
          {"delete_ranges": [[起点秒, 终点秒], ...], "reason": "一句话说明为什么删这段"}
        或者已经剪完：
          {"done": true, "reason": "说明为什么剪完了"}

        规则：
        · 只删你确定的内容（重复、口误、跑题、明显废话）；
        · 不要删开头第一句；
        · 一次可以给多个区间，程序会从后往前删（避免坐标错位）。
        """;

    private static readonly Regex JsonBlock = new(@"\{.*\}", RegexOptions.Singleline);

    private static Dictionary<string, object?>? ParseJson(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        Match match = JsonBlock.Match(text);
        if (!match.Success)
        {
            return null;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(match.Value);
            return PyObj.FromJson(doc.RootElement) as Dictionary<string, object?>;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (string Level, double Ratio) ReadStrength(string home)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(home, "conf", "settings.json")));
            double ratio = CutStrength.RatioFromSettings(doc.RootElement);
            return (CutStrength.LevelForRatio(ratio), ratio);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return ("medium", 0.75);
        }
    }

    private static List<Dictionary<string, object?>> Clips(Dictionary<string, object?> view) =>
        PyObj.Items(view.GetValueOrDefault("clips")).OfType<Dictionary<string, object?>>().ToList();

    private static List<Dictionary<string, object?>> Segs(Dictionary<string, object?> clip) =>
        PyObj.Items(clip.GetValueOrDefault("segments")).OfType<Dictionary<string, object?>>().ToList();

    private static double F(Dictionary<string, object?> row, string key) => PyObj.Truthy(row.GetValueOrDefault(key)) ? PyObj.Float(row[key]) ?? 0.0 : 0.0;

    private static Dictionary<string, object?> Fail(string error) => new() { ["ok"] = false, ["error"] = error };

    /// <summary>pr_engine.plan: the model marks the clearest repeats and slips; code applies budget, guards and the timeline mapping.</summary>
    public static Dictionary<string, object?> Plan(Dictionary<string, object?>? view, string home, Func<string, string, int, string> chat, Action<string> log)
    {
        if (view is null || view.GetValueOrDefault("ok") is not true)
        {
            return Fail("没有可读的 PR 序列");
        }
        List<Dictionary<string, object?>> clips = Clips(view);
        if (clips.Count == 0)
        {
            return Fail("序列里没有视频片段");
        }
        if (clips.Sum(c => Segs(c).Count) == 0)
        {
            return Fail("这条素材还没有索引（模型看不到台词），先建索引再剪");
        }
        var rows = new List<string>();
        int number = 0;
        foreach (Dictionary<string, object?> seg in clips.SelectMany(Segs))
        {
            string text = Py.Strip(PyObj.Truthy(seg.GetValueOrDefault("text")) ? PyObj.Str(seg["text"]) : "");
            if (text.Length == 0)
            {
                continue;
            }
            number++;
            string level0 = Py.Strip(PyObj.Truthy(seg.GetValueOrDefault("level")) ? PyObj.Str(seg["level"]) : "");
            string head = $"{number:0000} {Py.FormatFixed(PyObj.Float(seg["a"])!.Value, 2)}~{Py.FormatFixed(PyObj.Float(seg["b"])!.Value, 2)}";
            if (level0.Length > 0)
            {
                head += $" [{level0}]";
            }
            rows.Add(head + " " + text);
        }
        if (rows.Count == 0)
        {
            return Fail("这条素材没有台词（索引里没有内容）");
        }
        var (_, storedRatio) = ReadStrength(home);
        double keepRatio = CutStrength.NormalizeRatio(null, storedRatio);
        string level = CutStrength.LevelForRatio(keepRatio);
        double keepLow = Py.Max(0.15, keepRatio - 0.05), keepHigh = Py.Min(1.0, keepRatio + 0.05);
        double speech = 0.0;
        foreach (Dictionary<string, object?> seg in clips.SelectMany(Segs))
        {
            speech += Py.Max(0.0, PyObj.Float(seg["b"])!.Value - PyObj.Float(seg["a"])!.Value);
        }
        double budget = Py.Max(0.0, speech * (1.0 - keepLow));
        string system = PlanSystem.TrimEnd('\n')
            .Replace("{level}", level switch { "light" => "轻度", "medium" => "中度", "heavy" => "重度", _ => level })
            .Replace("{keep_low}", ((int)(keepLow * 100)).ToString(CultureInfo.InvariantCulture))
            .Replace("{keep_high}", ((int)(keepHigh * 100)).ToString(CultureInfo.InvariantCulture))
            .Replace("{drop_pct}", ((int)Math.Round((1.0 - keepLow) * 100, MidpointRounding.ToEven)).ToString(CultureInfo.InvariantCulture))
            .Replace("{speech_sec}", Py.FormatFixed(speech, 1)).Replace("{budget_sec}", Py.FormatFixed(budget, 1));
        var muted = PyObj.Items(view.GetValueOrDefault("tracks")).OfType<Dictionary<string, object?>>().Where(t => PyObj.Truthy(t.GetValueOrDefault("muted"))).ToList();
        string mutedNote = muted.Count > 0
            ? $"当前 PR 里被静音的轨：{string.Join("、", muted.Select(t => PyObj.Str(t["kind"]) + (long)(PyObj.Float(t["track"]) ?? 0)))}（用户不想用这些轨的声音，判断时不要把它们当有效内容）。\n"
            : "";
        const int BatchSize = 120;
        var batches = new List<List<string>>();
        for (int i = 0; i < rows.Count; i += BatchSize)
        {
            batches.Add(rows.Skip(i).Take(BatchSize).ToList());
        }
        log($"   AI 看 {rows.Count} 句台词（分 {batches.Count} 批），目标保留 {Py.FormatFixed(keepRatio * 100.0, 0)}%（最多删 {Py.FormatFixed(budget, 1)} 秒）…");
        var answers = new List<string>();
        for (int index = 0; index < batches.Count; index++)
        {
            string note = batches.Count == 1 ? "" : $"\n（这是第 {index + 1}/{batches.Count} 批，只判断这一批里的内容。）";
            string user = $"目标保留约{Py.FormatFixed(keepRatio * 100.0, 0)}%有效内容；全片有效台词{Py.FormatFixed(speech, 1)}秒，最多删除{Py.FormatFixed(budget, 1)}秒。长时间无台词的等待不计入保留比例。\n";
            user += mutedNote + note + "\n" + string.Join("\n", batches[index]);
            answers.Add(chat(system, user, 1200));
        }
        var raw = new List<(double A, double B)>();
        var reasons = new List<string>();
        int usable = 0;
        foreach (string answer in answers)
        {
            Dictionary<string, object?>? planData = ParseJson(answer);
            if (planData?.GetValueOrDefault("delete_ranges") is not List<object?> items)
            {
                continue;
            }
            usable++;
            string reason = Py.Strip(PyObj.Truthy(planData.GetValueOrDefault("reason")) ? PyObj.Str(planData["reason"]) : "");
            if (reason.Length > 0)
            {
                reasons.Add(PyStr.Head(reason, 80));
            }
            foreach (object? item in items)
            {
                IReadOnlyList<object?> pair = PyObj.Items(item);
                if (pair.Count < 2 || PyObj.Float(pair[0]) is not double a || PyObj.Float(pair[1]) is not double b || pair[0] is string || pair[1] is string)
                {
                    continue;
                }
                if (b > a)
                {
                    raw.Add((a, b));
                }
            }
        }
        if (usable <= 0)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = false, ["error"] = "模型没给出可用的删除区间", ["raw"] = PyStr.Head(answers.Count > 0 ? answers[0] : "", 300),
            };
        }
        raw = raw.Where(r => r.A >= 5.0).Select(r => (r.A, Py.Min(r.B, r.A + 30.0))).ToList();
        var bounds = new List<double>();
        foreach (Dictionary<string, object?> seg in clips.SelectMany(Segs))
        {
            foreach (double v in new[] { Py.Round(PyObj.Float(seg["a"])!.Value, 2), Py.Round(PyObj.Float(seg["b"])!.Value, 2) })
            {
                if (!bounds.Contains(v))
                {
                    bounds.Add(v);
                }
            }
        }
        double Snap(double value)
        {
            double? best = null;
            double bestD = 0.6;
            foreach (double bound in bounds)
            {
                double delta = Math.Abs(bound - value);
                if (delta < bestD)
                {
                    best = bound;
                    bestD = delta;
                }
            }
            return best ?? value;
        }
        raw = raw.Select(r => (Snap(r.A), Snap(r.B))).Where(r => r.Item2 - r.Item1 > 0.3).ToList();
        var kept = new List<(double A, double B)>();
        double used = 0.0;
        foreach (var (a, b) in raw)
        {
            if (used + (b - a) > budget + 0.01)
            {
                continue;
            }
            kept.Add((a, b));
            used += b - a;
        }
        var outRanges = new List<List<object?>>();
        foreach (Dictionary<string, object?> clip in clips)
        {
            double clipIn = PyObj.Float(clip["in"])!.Value, clipOut = PyObj.Float(clip["out"])!.Value, clipStart = PyObj.Float(clip["start"])!.Value;
            foreach (var (a, b) in kept)
            {
                double lo = Py.Max(a, clipIn), hi = Py.Min(b, clipOut);
                if (hi - lo < 0.3)
                {
                    continue;
                }
                outRanges.Add([Py.Round(clipStart + (lo - clipIn), 3), Py.Round(clipStart + (hi - clipIn), 3)]);
            }
        }
        var keepSegments = new List<object?>();
        foreach (Dictionary<string, object?> clip in clips)
        {
            double clipIn = PyObj.Float(clip["in"])!.Value, clipOut = PyObj.Float(clip["out"])!.Value;
            var cuts = new List<(double, double)>();
            foreach (var (a, b) in kept)
            {
                double lo = Py.Max(a, clipIn), hi = Py.Min(b, clipOut);
                if (hi > lo)
                {
                    cuts.Add((lo, hi));
                }
            }
            double cursor = clipIn;
            foreach (var (a, b) in cuts.OrderBy(c => c.Item1).ThenBy(c => c.Item2))
            {
                if (a - cursor >= MinKeepSeconds)
                {
                    keepSegments.Add(new List<object?> { Py.Round(cursor, 3), Py.Round(a, 3) });
                }
                cursor = Py.Max(cursor, b);
            }
            if (clipOut - cursor >= MinKeepSeconds)
            {
                keepSegments.Add(new List<object?> { Py.Round(cursor, 3), Py.Round(clipOut, 3) });
            }
        }
        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["ranges"] = outRanges.OrderBy(r => -(double)r[0]!).Select(r => (object?)r).ToList(),
            ["source"] = PyObj.Truthy(clips[0].GetValueOrDefault("path")) ? PyObj.Str(clips[0]["path"]) : "",
            ["keep_segments"] = keepSegments, ["count"] = (long)outRanges.Count, ["level"] = level,
            ["speech_sec"] = Py.Round(speech, 1), ["budget_sec"] = Py.Round(budget, 1), ["used_sec"] = Py.Round(used, 1),
            ["reason"] = PyStr.Head(string.Join("；", reasons), 200), ["segments_seen"] = (long)rows.Count,
        };
    }

    /// <summary>_sequence_digest: the sequence as the step model reads it (eight lines per clip at most).</summary>
    private static string Digest(Dictionary<string, object?> view)
    {
        var lines = new List<string>();
        foreach (Dictionary<string, object?> clip in Clips(view))
        {
            List<Dictionary<string, object?>> segs = Segs(clip);
            lines.Add($"片段{(long)F(clip, "index")}：时间轴 {Py.FormatFixed(F(clip, "start"), 2)}~{Py.FormatFixed(F(clip, "end"), 2)} 秒，素材 {Py.FormatFixed(F(clip, "in"), 2)}~{Py.FormatFixed(F(clip, "out"), 2)} 秒，{segs.Count} 句台词");
            foreach (Dictionary<string, object?> seg in segs.Take(8))
            {
                string text = PyStr.Head(PyObj.Truthy(seg.GetValueOrDefault("text")) ? PyObj.Str(seg["text"]) : "", 36);
                string extra = "";
                if (seg.GetValueOrDefault("db") is { } db && PyObj.Float(db) is double dbv)
                {
                    extra += " " + Py.FormatFixed(dbv, 1).PadLeft(5) + "dB";
                }
                if (seg.GetValueOrDefault("gap") is { } gap && PyObj.Float(gap) is double gv)
                {
                    extra += $" 空隙{Py.FormatFixed(gv, 2)}s";
                }
                lines.Add($"   {Py.FormatFixed(PyObj.Float(seg["a"])!.Value, 2)}~{Py.FormatFixed(PyObj.Float(seg["b"])!.Value, 2)}{extra} {text}");
            }
            if (segs.Count > 8)
            {
                lines.Add($"   …（还有 {segs.Count - 8} 句）");
            }
        }
        return string.Join("\n", lines);
    }

    /// <summary>pr_engine.step: the model names stretches to delete; they become seek / Ctrl+K / seek / Q operations, last first.</summary>
    public static Dictionary<string, object?> Step(Dictionary<string, object?>? view, Func<string, string, int, string> chat, Action<string> log)
    {
        if (view is null || view.GetValueOrDefault("ok") is not true)
        {
            return Fail("没有可读的 PR 序列");
        }
        List<Dictionary<string, object?>> clips = Clips(view);
        if (clips.Count == 0)
        {
            return Fail("序列里没有视频片段");
        }
        if (clips.Sum(c => Segs(c).Count) == 0)
        {
            return Fail("这条素材还没有索引（模型看不到台词），先建索引再剪");
        }
        double totalLen = clips.Count > 0 ? clips.Max(c => F(c, "end")) : 0.0;
        string digest = $"序列总长 {Py.FormatFixed(totalLen, 2)} 秒。时间坐标必须落在 0~{Py.FormatFixed(totalLen, 2)} 之间。\n{Digest(view)}";
        log($"   AI 看当前序列（{clips.Count} 个片段）…");
        string answer = chat(StepSystem.TrimEnd('\n'), digest, 600);
        Dictionary<string, object?>? plan = ParseJson(answer);
        if (plan is null)
        {
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = "模型输出不是 JSON", ["raw"] = PyStr.Head(answer ?? "None", 300) };
        }
        string reason = PyStr.Head(PyObj.Truthy(plan.GetValueOrDefault("reason")) ? PyObj.Str(plan["reason"]) : "", 200);
        if (PyObj.Truthy(plan.GetValueOrDefault("done")))
        {
            return new Dictionary<string, object?> { ["ok"] = true, ["done"] = true, ["reason"] = reason, ["ops"] = new List<object?>() };
        }
        var ranges = new List<(double A, double B)>();
        foreach (object? item in PyObj.Items(plan.GetValueOrDefault("delete_ranges")))
        {
            IReadOnlyList<object?> pair = PyObj.Items(item);
            if (pair.Count < 2 || PyObj.Float(pair[0]) is not double a || PyObj.Float(pair[1]) is not double b || pair[0] is string || pair[1] is string)
            {
                continue;
            }
            a = Py.Max(0.0, Py.Min(a, totalLen));
            b = Py.Max(0.0, Py.Min(b, totalLen));
            if (b > a + 0.5)
            {
                ranges.Add((a, b));
            }
        }
        if (ranges.Count == 0)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = true, ["done"] = false, ["ops"] = new List<object?>(), ["reason"] = "",
                ["note"] = "模型没给出有效区间（或区间越界被丢弃）", ["clips_seen"] = (long)clips.Count,
            };
        }
        ranges = ranges.OrderBy(r => -r.A).ToList();
        var ops = new List<object?>();
        foreach (var (a, b) in ranges)
        {
            ops.Add(new Dictionary<string, object?> { ["op"] = "seek", ["t"] = Py.Round(a, 3) });
            ops.Add(new Dictionary<string, object?> { ["op"] = "key", ["k"] = "Ctrl+K" });
            ops.Add(new Dictionary<string, object?> { ["op"] = "seek", ["t"] = Py.Round(b, 3) });
            ops.Add(new Dictionary<string, object?> { ["op"] = "key", ["k"] = "Q" });
        }
        return new Dictionary<string, object?>
        {
            ["ok"] = true, ["done"] = false, ["ops"] = ops,
            ["ranges"] = ranges.Select(r => (object?)new List<object?> { Py.Round(r.A, 3), Py.Round(r.B, 3) }).ToList(),
            ["reason"] = reason, ["clips_seen"] = (long)clips.Count,
        };
    }
}
