using System.Text;
using SmartCut.Analyze;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Core.Asr;
using SmartCut.Core.Premiere;
using SmartCut.Core.Subtitles;
using SmartCut.Llm;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>
/// sync_server.transcribe_sequence: transcribe the current Premiere sequence's chosen audio
/// tracks on their own — the clips decoded into their timeline places, recognised, proofread
/// in context, converted to Simplified Chinese, edges refined on the waveform, split into
/// semantic cues — and write Simplified and Traditional SRTs beside the project, plus the
/// sequence-subtitle cache the view reads and a report. The timeline is never edited.
/// The re-listen repairs Python's faster-whisper runs (alignment, loops, missed speech, the
/// opening) are not part of the C# recogniser.
/// </summary>
public static class PrTranscription
{
    private static readonly SemaphoreSlim Running = new(1, 1);

    /// <summary>_safe_project_stem: Windows-reserved characters to "_", no trailing spaces or dots, at most 96 characters.</summary>
    public static string SafeStem(string? value)
    {
        string text = Py.Strip(string.IsNullOrEmpty(value) ? "SmartCut" : value);
        foreach (char ch in "<>:\"/\\|?*")
        {
            text = text.Replace(ch, '_');
        }
        text = PyStr.Head(text.TrimEnd(' ', '.'), 96);
        return text.Length > 0 ? text : "SmartCut";
    }

    private static string SubtitleDirectory(PrSequence sequence, string home)
    {
        var candidates = new List<string>();
        if (Py.Strip(sequence.ProjectPath ?? "").Length > 0)
        {
            candidates.Add(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sequence.ProjectPath!))!, "SmartCut字幕"));
        }
        candidates.Add(PrRoutes.SubtitleDir(home));
        Exception? last = null;
        foreach (string folder in candidates)
        {
            try
            {
                Directory.CreateDirectory(folder);
                return folder;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                last = ex;
            }
        }
        throw new IOException("无法创建字幕输出目录：" + last?.Message);
    }

    private static void AtomicJson(string path, object payload)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp." + Environment.ProcessId;
        File.WriteAllText(temp, PyJson.DumpsIndented(payload, 2) + "\n", new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    private static Dictionary<string, object?> Fail(string error) => new() { ["ok"] = false, ["error"] = error };

    /// <summary>
    /// The /transcribe route. <paramref name="requestedTracks"/> are the panel's normalised track
    /// numbers (null: the saved audio settings). <paramref name="model"/> opens the proofreading model (null: none).
    /// </summary>
    public static Dictionary<string, object?> Run(string home, PrSequence? sequence, IReadOnlyList<long>? requestedTracks, Dictionary<string, object?> savedSettings,
        Func<ISpeechRecognizer> recognizer, Func<IChatModel>? model, string ffmpeg, Action<string> log, CancellationToken cancel = default)
    {
        if (!Running.Wait(0))
        {
            return Fail("已有一项字幕转写正在运行，请等待完成");
        }
        try
        {
            if (sequence is null)
            {
                return Fail("还没有 PR 序列数据，请先读取当前序列");
            }
            List<long> configured = requestedTracks?.ToList() ?? PrRoutes.ConfiguredTracks(savedSettings);
            List<long> tracks = PrRoutes.SelectedTranscriptionTracks(sequence, configured);
            log($"独立字幕转写：只读取 {string.Join("、", tracks.Select(t => $"A{t}"))}，不运行剪辑角色、不修改 PR 时间轴");
            var warnings = new List<string>();
            var (audio, total, decoded) = PrRoutes.AssembleSequenceAudio(sequence, tracks,
                (path, stream, start, end) => AudioDecoder.DecodeWindow(path, [stream], start, end, ffmpeg, cancel), log, warnings);
            log($"  时间轴音频：{Py.FormatFixed(total, 1)} 秒，{decoded} 个片段（空隙保持静音）");

            ISpeechRecognizer engine = recognizer();
            Dictionary<string, object?> profile;
            List<(double Start, double End, string Text)> segments;
            var evidence = new List<Dictionary<string, object?>>();
            List<long> sourceTracks = tracks.Select(t => t - 1).ToList();
            try
            {
                string modelSize = AsrHints.ConfiguredModel(home, Environment.GetEnvironmentVariable);
                profile = AsrProfile.Compute(home, modelSize);
                profile["engine"] = Analyzer.EnginePrefix + engine.EngineName;
                segments = Analyzer.Recognize(engine, audio, profile, sourceTracks, evidence, log, cancel);
            }
            finally
            {
                (engine as IDisposable)?.Dispose();
            }
            segments = segments.Where(s => Py.Strip(s.Text).Length > 0).Select(s => (s.Start, s.End, Py.Strip(s.Text))).ToList();
            if (segments.Count == 0)
            {
                return Fail("所选音轨没有转写出可靠文字");
            }

            var rows = segments.Select(s => new Dictionary<string, object?> { ["a"] = s.Start, ["b"] = s.End, ["text"] = s.Text }).ToList();
            try
            {
                Proofreader.CorrectRows(rows, home, model, log);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ApiRequestException)
            {
                rows = segments.Select(s => new Dictionary<string, object?> { ["a"] = s.Start, ["b"] = s.End, ["text"] = s.Text }).ToList();
                warnings.Add("上下文校对未完成，已保留原始 ASR：" + PyStr.Head(ex.Message, 100));
            }
            segments = rows.Select(r => ((double)r["a"]!, (double)r["b"]!, PyObj.Str(r["text"]))).ToList();
            var (sortedSegs, sortedRows, _) = SegmentEvidence.SortPairs(segments, evidence);
            List<Dictionary<string, object?>> aligned = SegmentEvidence.Align(sortedSegs, sortedRows, sourceTracks);
            segments = sortedSegs;

            List<Caption> simplified = segments.Select(s => new Caption(s.Start, s.End, OpenCcConverter.ToSimplified(s.Text))).ToList();
            try
            {
                List<(double Start, double End)> bounds = CaptionBounds.Refine(audio, simplified, aligned.Cast<object?>().ToList(),
                    sourceTracks.Select(t => (object?)t).ToList());
                if (bounds.Count != simplified.Count)
                {
                    throw new InvalidOperationException("波形边界数量与字幕数量不一致");
                }
                simplified = simplified.Select((c, i) => c with { Start = bounds[i].Start, End = bounds[i].End }).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add("波形边界细化未完成，已保留词级时间：" + PyStr.Head(ex.Message, 100));
            }
            var (cues, cueEvidence) = SemanticCues.Build(simplified, aligned.Cast<object?>().ToList(), targetChars: 15, maxChars: 15);
            List<Caption> pages = Captions.Paginate(cues, 15, 1, cueEvidence.Cast<object?>().ToList());
            var (normalized, overlapRepairs) = Captions.NormalizeOverlaps(pages);
            if (normalized.Count == 0)
            {
                return Fail("语义断句后没有可安全写入的字幕");
            }
            List<Caption> traditional = normalized.Select(c => c with { Text = OpenCcConverter.ToTraditional(c.Text) }).ToList();

            string folder = SubtitleDirectory(sequence, home);
            string stem = SafeStem(sequence.Name.Length > 0 ? sequence.Name : "当前序列");
            string simplifiedPath = Path.Combine(folder, stem + "_简体中文字幕.srt");
            string traditionalPath = Path.Combine(folder, stem + "_繁体中文字幕.srt");
            string token = ".tmp." + Environment.ProcessId;
            int simplifiedCount, traditionalCount;
            try
            {
                simplifiedCount = Captions.WriteSrt(simplifiedPath + token, normalized, 15, 1, paginated: true);
                traditionalCount = Captions.WriteSrt(traditionalPath + token, traditional, 15, 1, paginated: true);
                if (simplifiedCount != traditionalCount)
                {
                    throw new InvalidOperationException("简体和繁体字幕条数不一致");
                }
                File.Move(simplifiedPath + token, simplifiedPath, overwrite: true);
                File.Move(traditionalPath + token, traditionalPath, overwrite: true);
            }
            finally
            {
                foreach (string temp in new[] { simplifiedPath + token, traditionalPath + token })
                {
                    try
                    {
                        File.Delete(temp);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
            List<Dictionary<string, object?>> cacheRows = PrRoutes.CacheRows(normalized.Select(c => (c.Start, c.End, c.Text)).ToList(), audio, total);
            string fingerprint = PrWorkflow.SequenceFingerprint(sequence);
            string signature = PyObj.Str(profile.GetValueOrDefault("signature") ?? "");
            AtomicJson(Path.Combine(PrRoutes.SubtitleDir(home), "序列字幕.json"), new Dictionary<string, object?>
            {
                ["schema"] = PrRoutes.SubtitleCacheSchema, ["sequence_fingerprint"] = fingerprint,
                ["track_numbers"] = tracks.Select(t => (object?)t).ToList(), ["asr_profile_signature"] = signature,
                ["segments"] = cacheRows.Select(r => (object?)r).ToList(),
            });
            string modelName = PyObj.Str(profile.GetValueOrDefault("model") ?? "");
            AtomicJson(Path.Combine(folder, stem + "_字幕转写报告.json"), new Dictionary<string, object?>
            {
                ["schema"] = "smartcut.standalone-subtitles.v1", ["sequence"] = sequence.Name, ["duration"] = total,
                ["sequence_fingerprint"] = fingerprint, ["model"] = modelName, ["track_numbers"] = tracks.Select(t => (object?)t).ToList(),
                ["asr_profile_signature"] = signature,
                ["audio_mapping"] = "PR destination A# -> source stream ordinal, stream-1 fallback",
                ["segments"] = cacheRows.Select(r => (object?)r).ToList(), ["warnings"] = warnings.Select(w => (object?)w).ToList(),
                ["alignment_blockers"] = new List<object?>(), ["alignment_diagnostics"] = new List<object?>(),
                ["caption_overlap_repairs"] = (long)overlapRepairs,
            });
            return new Dictionary<string, object?>
            {
                ["ok"] = true, ["count"] = (long)simplifiedCount, ["duration"] = Py.Round(total, 2), ["model"] = modelName,
                ["sequence_fingerprint"] = fingerprint, ["track_numbers"] = tracks.Select(t => (object?)t).ToList(),
                ["tracks"] = new List<object?>
                {
                    new Dictionary<string, object?> { ["name"] = "简体中文", ["language"] = "zh-Hans", ["path"] = simplifiedPath, ["count"] = (long)simplifiedCount },
                    new Dictionary<string, object?> { ["name"] = "繁体中文", ["language"] = "zh-Hant", ["path"] = traditionalPath, ["count"] = (long)traditionalCount },
                },
                ["srt"] = simplifiedPath, ["simplified_srt"] = simplifiedPath, ["traditional_srt"] = traditionalPath,
                ["segments"] = cacheRows.Select(r => (object?)r).ToList(), ["warning"] = string.Join("；", warnings.Distinct()),
            };
        }
        catch (ArgumentException ex)
        {
            return Fail(ex.Message);
        }
        finally
        {
            Running.Release();
        }
    }
}
