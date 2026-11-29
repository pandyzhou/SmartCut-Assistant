using System.Text;
using SmartCut.Core;
using SmartCut.Core.Analysis;
using SmartCut.Core.Asr;
using SmartCut.Media;

namespace SmartCut.Analyze;

/// <summary>A speech recogniser for one whole track (levelled 16 kHz mono samples in, segments with source times out).</summary>
public interface ISpeechRecognizer
{
    /// <summary>Recorded in asr_profile.engine, e.g. "sherpa-onnx/sense-voice-int8-2024-07-17".</summary>
    string EngineName { get; }

    IReadOnlyList<AsrSegment> Transcribe(float[] samples, Dictionary<string, object?> asrProfile, Action<string> log, CancellationToken cancel);
}

/// <summary>What to analyse and where the index goes.</summary>
/// <param name="Source">The media file.</param>
/// <param name="OutDir">The index folder (index.json is written into it).</param>
/// <param name="Home">SmartCut's home folder (glossaries, settings).</param>
/// <param name="Step">Seconds between picture samples (autopilot passes 2).</param>
/// <param name="BackendSignature">llm_gateway.backend_signature() of the calling app; "local" when not given.</param>
/// <param name="AudioStream">Tracks chosen by the user; null picks the talking track automatically.</param>
public sealed record AnalyzeOptions(
    string Source,
    string OutDir,
    string Home,
    double Step = 2.0,
    string? BackendSignature = null,
    IReadOnlyList<int>? AudioStream = null,
    string? Ffmpeg = null);

/// <summary>
/// The C# counterpart of index.index_video for the editing path: it writes a
/// smartcut.material-index v2 that Python's index_freshness accepts and its editors read —
/// probe, track choice, loudness and talking stretches, picture change, recognition with
/// long-segment splitting, glossary corrections, evidence, per-sentence features.
/// Not done here (yet): the re-listening repair passes, the local-model semantic pass and
/// scores, cards with thumbnails, the neutral block and caption edge refinement; those keys
/// are written empty, which the Python consumers already handle.
/// </summary>
public static class Analyzer
{
    public const string SchemaName = "smartcut.material-index";
    public const long SchemaVersion = 2;
    public const long SegmentEvidenceVersion = 1;
    public const string EnginePrefix = "smartcut-dotnet/";

    public static Dictionary<string, object?> Run(AnalyzeOptions options, ISpeechRecognizer recognizer, Action<string>? log = null,
        CancellationToken cancel = default)
    {
        log ??= _ => { };
        string source = Path.GetFullPath(options.Source);
        string ffmpeg = options.Ffmpeg ?? Ffmpeg.Find(options.Home);
        string modelSize = AsrHints.ConfiguredModel(options.Home, Environment.GetEnvironmentVariable);
        Dictionary<string, object?> profile = AsrProfile.Compute(options.Home, modelSize);
        profile["engine"] = EnginePrefix + recognizer.EngineName; // outside the signature: Python compares signatures only

        log($"读取素材信息：{Path.GetFileName(source)}");
        MediaInfo info = MediaProbe.Probe(source, ffmpeg);
        if (info.Duration <= 0)
        {
            throw new InvalidDataException("读不出时长，可能不是有效的视频文件。");
        }
        if (!info.HasAudio)
        {
            throw new InvalidDataException("这个文件里没有任何音轨。");
        }
        Dictionary<string, object?> identityAtStart = MediaIdentity.SourceIdentity(source);
        IReadOnlyList<AudioStreamInfo> streams = info.AudioStreams;

        // Which track carries the talking (index_video: probe_tracks, then pick_audio_stream).
        var trackKinds = new Dictionary<int, Dictionary<string, object?>>();
        List<int>? chosen = options.AudioStream is { Count: > 0 } given ? [.. given] : null;
        if (streams.Count > 1 && chosen is null)
        {
            log($"检测到 {streams.Count} 条音轨，正在分辨哪条在说话…");
            foreach (AudioStreamInfo stream in streams)
            {
                cancel.ThrowIfCancellationRequested();
                float[] head = AudioDecoder.Decode(source, [stream.Ordinal], 180, ffmpeg: ffmpeg, cancel: cancel);
                trackKinds[stream.Ordinal] = AudioAnalysis.TrackKind(head);
            }
            List<int> speech = trackKinds.Where(p => Equals(p.Value["kind"], "speech")).Select(p => p.Key).Order().ToList();
            if (speech.Count > 0)
            {
                chosen = [speech[0]];
                log($"说话在第 {speech[0] + 1} 条");
            }
        }
        if (chosen is null)
        {
            if (streams.Count > 1)
            {
                log($"检测到 {streams.Count} 条音轨，正在自动挑说话那条…");
                var candidates = new List<StreamCandidate>();
                foreach (AudioStreamInfo stream in streams)
                {
                    float[] head = AudioDecoder.Decode(source, [stream.Ordinal], 180, ffmpeg: ffmpeg, cancel: cancel);
                    if (AudioAnalysis.StreamStats(stream.Ordinal, stream.Label, head) is { } candidate)
                    {
                        candidates.Add(candidate);
                    }
                }
                chosen = [AudioAnalysis.PickStream(candidates, streams[0].Ordinal, log)];
            }
            else
            {
                chosen = [streams[0].Ordinal];
            }
        }
        object audioStreamUsed = chosen.Count == 1 && options.AudioStream is not { Count: > 1 } ? (object)(long)chosen[0] : chosen.Select(t => (object?)(long)t).ToList();
        AudioStreamInfo used = streams.FirstOrDefault(s => s.Ordinal == chosen[0]) ?? streams[0];
        log($"使用 {used.Label}");

        string outDir = Path.GetFullPath(options.OutDir);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(Path.Combine(outDir, "thumbs"));

        log("抽取音轨…");
        float[] audio = AudioDecoder.Decode(source, chosen, ffmpeg: ffmpeg, cancel: cancel);
        if (audio.Length == 0)
        {
            throw new InvalidDataException($"抽不出音轨：{used.Label}");
        }
        log("分析音量，找说话段落和高光…");
        (float[] rms, double hop) = AudioAnalysis.Energy(audio);
        float[] db = AudioAnalysis.Db(rms);
        List<(double Start, double End)> runs = AudioAnalysis.SpeechRuns(rms, hop);
        log($"检测到 {runs.Count} 段说话");
        List<double> audio1s = AudioAnalysis.FoldDb(db, hop);

        log("抽样画面，算画面变化…");
        (List<double> times, List<double> diffs) = MotionSampler.Sample(source, options.Step, 96, ffmpeg, info, cancel);

        log($"语音识别（{recognizer.EngineName}）…");
        var evidence = new List<Dictionary<string, object?>>();
        List<(double Start, double End, string Text)> textSegs = Recognize(recognizer, audio, profile, chosen.Select(t => (long)t).ToList(), evidence, log, cancel);
        var blockers = new List<Dictionary<string, object?>>();
        foreach (int other in trackKinds.Where(p => Equals(p.Value["kind"], "speech") && !chosen.Contains(p.Key)).Select(p => p.Key))
        {
            try
            {
                log($"其余说话轨：转第 {other + 1} 条…");
                float[] extra = AudioDecoder.Decode(source, [other], ffmpeg: ffmpeg, cancel: cancel);
                if (extra.Length < 16000)
                {
                    continue;
                }
                var extraEvidence = new List<Dictionary<string, object?>>();
                List<(double Start, double End, string Text)> extraSegs = Recognize(recognizer, extra, profile, [other], extraEvidence, log, cancel);
                if (extraSegs.Count > 0)
                {
                    var (mergedSegs, mergedRows, issues) = SegmentEvidence.SortPairs([.. textSegs, .. extraSegs], [.. evidence, .. extraEvidence]);
                    textSegs = mergedSegs;
                    evidence = mergedRows;
                    blockers.AddRange(issues);
                    log($"第 {other + 1} 条转出 {extraSegs.Count} 句，合并后共 {textSegs.Count} 句");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"第 {other + 1} 条转写跳过：{PyText.Slice(ex.Message, 0, 60)}");
            }
        }
        if (textSegs.Count > 0)
        {
            log($"识别出 {textSegs.Count} 句台词");
            textSegs = TermRules.Apply(options.Home, textSegs, log);
        }
        {
            var (sortedSegs, sortedRows, issues) = SegmentEvidence.SortPairs(textSegs, evidence);
            textSegs = sortedSegs;
            blockers.AddRange(issues);
            evidence = SegmentEvidence.Align(textSegs, sortedRows, chosen.Select(t => (long)t).ToList());
        }

        string backend = string.IsNullOrEmpty(options.BackendSignature) ? "local" : options.BackendSignature;
        var segmentTimes = textSegs.Select(s => (s.Start, s.End)).ToList();
        (List<double> scores, List<bool> flags) = SegmentFeatures.Completeness(textSegs.Select(s => s.Text).ToList());
        var result = new Dictionary<string, object?>
        {
            ["schema"] = new Dictionary<string, object?>
            {
                ["name"] = SchemaName,
                ["version"] = SchemaVersion,
                ["segment_evidence_version"] = SegmentEvidenceVersion,
                ["legacy_segments_preserved"] = true,
            },
            ["source"] = source,
            ["ai_backend_signature"] = backend,
            ["source_identity"] = identityAtStart,
            ["name"] = Path.GetFileNameWithoutExtension(source),
            ["duration"] = Py.Round(info.Duration, 2),
            ["duration_exact"] = info.Duration,
            ["width"] = info.Width,
            ["height"] = info.Height,
            ["fps"] = info.Fps,
            ["video_codec"] = info.VideoCodec,
            ["audio_streams"] = info.AudioStreams.Select(s => (object?)s.ToPython()).ToList(),
            ["audio_stream_used"] = audioStreamUsed,
            ["track_kinds"] = trackKinds.ToDictionary(p => p.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), p => (object?)p.Value),
            ["speech_tracks"] = trackKinds.Where(p => Equals(p.Value["kind"], "speech")).Select(p => (object?)(long)p.Key).ToList(),
            ["asr_requested"] = true,
            ["asr_profile"] = profile,
            ["has_speech"] = textSegs.Count > 0,
            ["thumb_failures"] = 0L,
            ["index_dir"] = outDir,
            ["segments"] = textSegs.Select(s => (object?)new List<object?> { Py.Round(s.Start, 2), Py.Round(s.End, 2), s.Text }).ToList(),
            ["segments_refined"] = new List<object?>(),
            ["segments_refined_version"] = null,
            ["segments_refined_metadata"] = new Dictionary<string, object?>(),
            ["segment_evidence"] = evidence.Cast<object?>().ToList(),
            ["subtitle_alignment_blockers"] = blockers
                .GroupBy(PyJson.DumpsCanonical)
                .Select(g => (object?)g.Last())
                .ToList(),
            ["subtitle_alignment_diagnostics"] = new List<object?>(),
            ["semantic"] = new List<object?>(),
            ["seg_feat"] = SegmentFeatures.FeatureRows(segmentTimes, diffs, audio1s, info.Duration)
                .Select(r => (object?)r.Cast<object?>().ToList()).ToList(),
            ["complete"] = textSegs.Count > 0
                ? new Dictionary<string, object?> { ["score"] = scores.Cast<object?>().ToList(), ["flag"] = flags.Cast<object?>().ToList() }
                : new Dictionary<string, object?>(),
            ["scores"] = new List<object?>(),
            ["scores_source"] = backend == "local" ? "local" : "api_neutral",
            ["analysis"] = new Dictionary<string, object?>
            {
                ["step"] = options.Step,
                ["times"] = times.Select(t => (object?)Py.Round(t, 2)).ToList(),
                ["diffs"] = diffs.Select(d => (object?)Py.Round(d, 3)).ToList(),
                ["runs"] = runs.Select(r => (object?)new List<object?> { Py.Round(r.Start, 2), Py.Round(r.End, 2) }).ToList(),
                ["audio_1s"] = audio1s.Cast<object?>().ToList(),
                ["visual_cache"] = null,
            },
            ["cards"] = new List<object?>(),
        };

        if (!MediaIdentity.Matches(identityAtStart, MediaIdentity.SourceIdentity(source)))
        {
            throw new IOException("分析期间素材发生变化；已拒绝保存过期索引，请重新分析。");
        }
        WriteIndex(Path.Combine(outDir, "index.json"), result);
        log($"完成：{textSegs.Count} 句台词，索引在 {outDir}");
        return result;
    }

    /// <summary>One track through the recogniser, long segments split at word gaps (index.transcribe's loop).</summary>
    private static List<(double Start, double End, string Text)> Recognize(ISpeechRecognizer recognizer, float[] audio,
        Dictionary<string, object?> profile, List<long> tracks, List<Dictionary<string, object?>> evidence, Action<string> log,
        CancellationToken cancel)
    {
        float[] levelled = AudioAnalysis.NormalizeForAsr(audio);
        var textSegs = new List<(double Start, double End, string Text)>();
        int loops = 0;
        foreach (AsrSegment segment in recognizer.Transcribe(levelled, profile, log, cancel))
        {
            cancel.ThrowIfCancellationRequested();
            string text = Py.Strip(segment.Text ?? "");
            if (text.Length == 0)
            {
                continue;
            }
            if (SegmentEvidence.LooksLikeLoop(text))
            {
                loops++;
            }
            textSegs.AddRange(SegmentEvidence.SplitLongSegment(segment, text, evidenceOut: evidence, tracks: tracks));
        }
        if (loops > 0)
        {
            log($"保留 {loops} 句重复疑点和原词置信度，供后续复核");
        }
        return textSegs;
    }

    /// <summary>json.dump(result, ensure_ascii=False, indent=1), UTF-8 without a byte-order mark, replaced atomically.</summary>
    public static void WriteIndex(string path, Dictionary<string, object?> result)
    {
        string temp = path + ".tmp." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        File.WriteAllText(temp, PyJson.DumpsIndented(result, 1), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}
