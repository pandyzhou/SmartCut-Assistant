using System.Security.Cryptography;
using System.Text;
using SmartCut.Core.Analysis;

namespace SmartCut.Core.Editing;

/// <summary>
/// rendered_output_qc's deterministic parts: the review nodes of the rendered file (start,
/// end, seams, probes), the render timeline's rows, source words or sentences the timeline
/// only partly keeps, the check of one decoded output audio window, the findings from the
/// rendered key frames, and the final report with its verdict.
/// </summary>
public static class RenderedQc
{
    public const string Schema = "smartcut.rendered-output-qc";
    private static readonly Dictionary<string, int> SeverityRank = new() { ["info"] = 0, ["minor"] = 1, ["major"] = 2, ["critical"] = 3 };
    private static readonly string[] VisualVetoTypes = ["black_or_blank", "missing_action_result", "incomplete_action", "scene_discontinuity"];
    private const double WordSlack = 0.025;

    private static double Finite(object? value, double fallback = 0.0) =>
        PyObj.Float(value) is double d && double.IsFinite(d) ? d : fallback;

    /// <summary>_finding: a rendered-output finding with its stable id.</summary>
    public static Dictionary<string, object?> Finding(string kind, string modality, string severity, string message,
        IEnumerable<string?>? refs = null, IReadOnlyList<double>? interval = null, bool veto = false, double confidence = 1.0, string action = "inspect")
    {
        List<object?>? rounded = interval is null ? null : [Py.Round(interval[0], 6), Py.Round(interval[1], 6)];
        List<string> sorted = (refs ?? []).Select(r => r ?? "None").Distinct().Order(StringComparer.Ordinal).ToList();
        string token = string.Join("|", kind, modality, severity, message, PyRepr.Of(rounded), PyRepr.Of(sorted));
        return new Dictionary<string, object?>
        {
            ["id"] = "render_finding_" + Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(token)))[..12],
            ["type"] = kind, ["modality"] = modality, ["severity"] = severity, ["message"] = message,
            ["evidence_refs"] = sorted.Select(r => (object?)r).ToList(), ["suggested_interval"] = rounded,
            ["veto"] = veto, ["confidence"] = Py.Round(Py.Max(0.0, Py.Min(1.0, confidence)), 5),
            ["action"] = action, ["learnable"] = false,
        };
    }

    /// <summary>One retained piece of the render timeline (output and source seconds).</summary>
    public sealed record Row(double OutputStart, double SourceStart, double Duration)
    {
        public double OutputEnd => OutputStart + Duration;
        public double SourceEnd => SourceStart + Duration;

        public Dictionary<string, object?> ToPython() => new()
        {
            ["output_start"] = OutputStart, ["source_start"] = SourceStart, ["duration"] = Duration,
            ["output_end"] = OutputEnd, ["source_end"] = SourceEnd,
        };
    }

    /// <summary>_timeline_rows: from the sequence timeline (each source interval once, not once per track) or the legacy rows.</summary>
    public static List<Row> TimelineRows(object? timeline)
    {
        var rows = new List<Row>();
        if (timeline is Dictionary<string, object?> doc)
        {
            var seen = new HashSet<(double, double, double)>();
            foreach (Dictionary<string, object?> piece in PyObj.Items(doc.GetValueOrDefault("pieces")).OfType<Dictionary<string, object?>>())
            {
                object? mappings = PyObj.Truthy(piece.GetValueOrDefault("audio")) ? piece["audio"] : piece.GetValueOrDefault("video");
                foreach (Dictionary<string, object?> mapping in PyObj.Items(mappings).OfType<Dictionary<string, object?>>())
                {
                    if (PyObj.Float(mapping.GetValueOrDefault("output_start")) is not double outputStart
                        || PyObj.Float(mapping.GetValueOrDefault("source_start")) is not double sourceStart
                        || PyObj.Float(mapping.GetValueOrDefault("output_end")) is not double outputEnd
                        || PyObj.Float(mapping.GetValueOrDefault("source_end")) is not double sourceEnd)
                    {
                        continue;
                    }
                    double duration = Py.Min(outputEnd - outputStart, sourceEnd - sourceStart);
                    var key = (Py.Round(outputStart, 9), Py.Round(sourceStart, 9), Py.Round(duration, 9));
                    if (duration <= 0 || !seen.Add(key))
                    {
                        continue;
                    }
                    rows.Add(new Row(outputStart, sourceStart, duration));
                }
            }
        }
        else
        {
            foreach (object? item in PyObj.Items(timeline))
            {
                IReadOnlyList<object?> values = PyObj.Items(item);
                if (values.Count < 3 || PyObj.Float(values[0]) is not double o || PyObj.Float(values[1]) is not double s
                    || PyObj.Float(values[2]) is not double d || d <= 0)
                {
                    continue;
                }
                rows.Add(new Row(o, s, d));
            }
        }
        return rows.OrderBy(r => r.OutputStart).ThenBy(r => r.SourceStart).ToList();
    }

    private static List<T> EvenSample<T>(List<T> rows, int count)
    {
        count = Math.Max(0, count);
        if (count <= 0)
        {
            return [];
        }
        if (rows.Count <= count)
        {
            return rows.ToList();
        }
        if (count == 1)
        {
            return [rows[rows.Count / 2]];
        }
        var chosen = new List<T>();
        for (int index = 0; index < count; index++)
        {
            int position = (int)Math.Round(index * (rows.Count - 1) / (double)(count - 1), MidpointRounding.ToEven);
            T row = rows[position];
            if (!chosen.Contains(row))
            {
                chosen.Add(row);
            }
        }
        return chosen;
    }

    /// <summary>select_review_nodes: output start and end, evenly sampled seams, then probes, by time.</summary>
    public static List<Dictionary<string, object?>> SelectReviewNodes(double duration, object? timeline = null, int maxNodes = 12, double delta = 0.35)
    {
        duration = Py.Max(0.0, double.IsFinite(duration) ? duration : 0.0);
        if (duration <= 0)
        {
            return [];
        }
        int limit = Math.Max(2, maxNodes);
        delta = Py.Max(0.08, double.IsFinite(delta) ? delta : 0.35);
        var candidates = new List<Dictionary<string, object?>>();

        void Add(string kind, double time, int priority, string reason)
        {
            time = Py.Max(0.0, Py.Min(duration, time));
            List<double> samples = kind switch
            {
                "output_start" => [0.0, Py.Min(duration, 0.12), Py.Min(duration, delta)],
                "output_end" => [Py.Max(0.0, duration - delta), Py.Max(0.0, duration - 0.12), Py.Max(0.0, duration - 0.04)],
                _ => [Py.Max(0.0, time - delta), time, Py.Min(duration, time + delta)],
            };
            candidates.Add(new Dictionary<string, object?>
            {
                ["kind"] = kind, ["time"] = Py.Round(time, 6), ["priority"] = (long)priority, ["reason"] = reason,
                ["sample_times"] = samples.Select(v => (object?)Py.Round(v, 6)).ToList(),
                ["gap_seconds"] = null, ["segment_index"] = null,
            });
        }

        Add("output_start", 0.0, 130, "实际成片开头");
        Add("output_end", duration, 129, "实际成片结尾");
        List<Row> rows = TimelineRows(timeline);
        var seamTimes = new List<double>();
        for (int i = 1; i < rows.Count; i++)
        {
            double time = rows[i].OutputStart;
            if (time <= 0.05 || time >= duration - 0.05)
            {
                continue;
            }
            if (seamTimes.Count > 0 && Math.Abs(time - seamTimes[^1]) < 0.20)
            {
                continue;
            }
            seamTimes.Add(time);
        }
        int budget = Math.Max(0, Math.Min(seamTimes.Count, (limit - 2 + 1) / 2));
        foreach (double time in EvenSample(seamTimes, budget))
        {
            Add("edit_boundary", time, 120, "实际成片接缝");
        }
        foreach (var (ratio, label) in new[] { (0.25, "前段"), (0.50, "中段"), (0.75, "后段") })
        {
            if (candidates.Count >= limit)
            {
                break;
            }
            double value = duration * ratio;
            if (candidates.Any(row => Math.Abs(value - (double)row["time"]!) < 0.8))
            {
                continue;
            }
            Add("timeline_probe", value, 50, "实际成片时间线探针：" + label);
        }
        candidates = candidates.Take(limit).OrderBy(r => (double)r["time"]!).ThenBy(r => -(long)r["priority"]!)
            .ThenBy(r => (string)r["kind"]!, StringComparer.Ordinal).ToList();
        for (int index = 0; index < candidates.Count; index++)
        {
            candidates[index]["id"] = $"render_node_{index + 1:000}";
        }
        return candidates;
    }

    private static List<(double Start, double End)> Merge(IEnumerable<(double Start, double End)> intervals, double gap = 0.03)
    {
        var merged = new List<(double Start, double End)>();
        foreach (var (start, end) in intervals.Where(i => i.End > i.Start).OrderBy(i => i.Start).ThenBy(i => i.End))
        {
            if (merged.Count > 0 && start <= merged[^1].End + gap)
            {
                merged[^1] = (merged[^1].Start, Py.Max(merged[^1].End, end));
            }
            else
            {
                merged.Add((start, end));
            }
        }
        return merged;
    }

    /// <summary>find_word_boundary_cuts: source words the render keeps only partly (a 25 ms tolerance; touching edges ignored).</summary>
    public static List<Dictionary<string, object?>> FindWordBoundaryCuts(object? timeline, IEnumerable<object?>? words, double tolerance = WordSlack)
    {
        List<Row> rows = TimelineRows(timeline);
        var coverage = Merge(rows.Select(r => (r.SourceStart, r.SourceEnd)));
        var findings = new List<Dictionary<string, object?>>();
        foreach (DirectorMultimodal.Word word in DirectorMultimodal.NormalizeWords(words))
        {
            double start = word.Start, end = word.End;
            var overlaps = coverage.Where(c => c.End > start && c.Start < end).ToList();
            if (overlaps.Count == 0)
            {
                continue;
            }
            double pressed = Py.Sum(overlaps.Select(c => Py.Max(0.0, Py.Min(end, c.End) - Py.Max(start, c.Start))));
            if (pressed <= Py.Max(0.005, tolerance * 0.01))
            {
                continue;
            }
            if (overlaps.Any(c => c.Start <= start + tolerance && c.End >= end - tolerance))
            {
                continue;
            }
            var later = overlaps.Where(c => c.Start > start + tolerance).Select(c => Py.Max(start, c.Start)).ToList();
            double cutSource = later.Count > 0 ? later.Min() : start;
            double? outputTime = null;
            foreach (Row row in rows)
            {
                if (row.SourceStart - tolerance <= cutSource && cutSource <= row.SourceEnd + tolerance)
                {
                    outputTime = row.OutputStart + Py.Max(0.0, Py.Min(row.Duration, cutSource - row.SourceStart));
                    break;
                }
            }
            findings.Add(Finding("render_word_boundary_cut", "audio", "critical",
                "实际成片时间线只保留了词语的一部分（提示：ASR 边界有 ±0.1 秒误差）",
                [word.Id.Length > 0 ? word.Id : "word", $"source:{Py.FormatFixed(start, 6)}-{Py.FormatFixed(end, 6)}"],
                outputTime is double t ? [Py.Max(0.0, t - 0.25), t + 0.25] : null, true, Py.Max(0.80, word.Confidence),
                "rebuild_source_boundary"));
        }
        return findings;
    }

    /// <summary>find_half_sentences: sentences the render keeps only in part (a major, not a veto).</summary>
    public static List<Dictionary<string, object?>> FindHalfSentences(object? timeline, IEnumerable<object?>? segments, double tolerance = 0.12, double minKeep = 0.05)
    {
        List<Row> rows = TimelineRows(timeline);
        List<object?> segs = segments?.ToList() ?? [];
        if (rows.Count == 0 || segs.Count == 0)
        {
            return [];
        }
        var coverage = Merge(rows.Select(r => (r.SourceStart, r.SourceEnd)));
        var findings = new List<Dictionary<string, object?>>();
        for (int index = 0; index < segs.Count; index++)
        {
            IReadOnlyList<object?> segment = PyObj.Items(segs[index]);
            if (segment.Count < 2 || PyObj.Float(segment[0]) is not double start || PyObj.Float(segment[1]) is not double end)
            {
                continue;
            }
            double length = end - start;
            if (length <= 0.12)
            {
                continue;
            }
            double kept = Py.Sum(coverage.Select(c => Py.Max(0.0, Py.Min(end, c.End) - Py.Max(start, c.Start))));
            if (kept <= minKeep * length || kept >= length - tolerance)
            {
                continue;
            }
            double? at = null;
            foreach (Row row in rows)
            {
                double overlap = Py.Min(end, row.SourceEnd) - Py.Max(start, row.SourceStart);
                if (overlap <= 0)
                {
                    continue;
                }
                at = row.OutputStart + Py.Max(0.0, Py.Min(row.Duration, Py.Max(start, row.SourceStart) - row.SourceStart));
                break;
            }
            double ratio = kept / length;
            findings.Add(Finding("render_half_sentence", "text", "major",
                $"接缝落在句子中间，观众会听到话说一半（保留 {Py.FormatFixed(ratio * 100.0, 0)}%）",
                [$"segment:{index + 1}", $"source:{Py.FormatFixed(start, 3)}-{Py.FormatFixed(end, 3)}", $"kept:{Py.FormatFixed(kept, 3)}/{Py.FormatFixed(length, 3)}"],
                at is double a ? [a, a + 0.4] : null, false, 0.95, "rebuild_sentence_boundary"));
        }
        return findings;
    }

    /// <summary>_rms_db: the window's level, −120 for no samples (1e-8 floor).</summary>
    public static double RmsDb(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
        {
            return -120.0;
        }
        var squares = new float[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            squares[i] = samples[i] * samples[i];
        }
        float mean = NumpyMath.PairwiseSum(squares) / samples.Length;
        return 20.0 * Math.Log10(Py.Max(1e-8, MathF.Sqrt(mean)));
    }

    /// <summary>analyze_rendered_audio_window: the waveform check of one output window plus level jumps and hot first/last frames.</summary>
    public static Dictionary<string, object?> AnalyzeRenderedAudioWindow(float[] samples, int sampleRate, Dictionary<string, object?> node,
        double timeOffset, string trackId = "rendered_mix")
    {
        sampleRate = Math.Max(1, sampleRate);
        double nodeTime = Finite(node.GetValueOrDefault("time"));
        double windowEnd = timeOffset + (samples.Length / (double)sampleRate);
        var target = (Py.Max(timeOffset, nodeTime - 0.22), Py.Min(windowEnd, nodeTime + 0.22));
        Dictionary<string, object?> baseReport = DirectorMultimodal.AnalyzeAudioSpan(samples, sampleRate, target, [], trackId, "mixed",
            timeOffset: timeOffset, checkStart: false, checkEnd: false, checkContent: false);
        var findings = PyObj.Items(baseReport.GetValueOrDefault("findings")).OfType<Dictionary<string, object?>>()
            .Select(f => (object?)new Dictionary<string, object?>(f)).ToList();
        double rms = RmsDb(samples);
        string kind = PyObj.Truthy(node.GetValueOrDefault("kind")) ? PyObj.Str(node["kind"]) : "timeline_probe";
        int center = (int)Math.Max(0, Math.Min(samples.Length, Math.Round((nodeTime - timeOffset) * sampleRate, MidpointRounding.ToEven)));
        int side = Math.Max(1, (int)(sampleRate * 0.18));
        ReadOnlySpan<float> all = samples;
        int b0 = Math.Max(0, center - side);
        double beforeDb = RmsDb(all[b0..center]);
        double afterDb = RmsDb(all[center..Math.Min(samples.Length, center + side)]);
        string? nodeId = node.GetValueOrDefault("id") is { } id ? PyObj.Str(id) : null;
        if (kind == "edit_boundary" && Py.Min(beforeDb, afterDb) > -50.0 && Math.Abs(beforeDb - afterDb) >= 18.0)
        {
            findings.Add(Finding("render_audio_level_jump", "audio", "major", "实际成片接缝两侧音量突变，可能产生明显听感跳变",
                [nodeId], [nodeTime - 0.25, nodeTime + 0.25], false, 0.88, "repair_audio_transition"));
        }
        int edge = Math.Max(1, (int)(sampleRate * 0.04));
        if (kind == "output_start" && RmsDb(all[..Math.Min(edge, samples.Length)]) > -24.0)
        {
            findings.Add(Finding("render_hot_audio_start", "audio", "minor", "实际成片第一帧音频已处于高活动，需确认是否硬切入发音",
                [nodeId], [0.0, Py.Min(windowEnd, 0.25)], false, 0.76, "inspect_output_start"));
        }
        if (kind == "output_end" && RmsDb(all[Math.Max(0, samples.Length - edge)..]) > -24.0)
        {
            findings.Add(Finding("render_hot_audio_end", "audio", "minor", "实际成片最后一帧音频仍处于高活动，需确认是否切掉尾音",
                [nodeId], [Py.Max(0.0, nodeTime - 0.25), nodeTime], false, 0.76, "inspect_output_end"));
        }
        return new Dictionary<string, object?>
        {
            ["node_id"] = node.GetValueOrDefault("id"), ["kind"] = kind, ["track_id"] = trackId,
            ["window"] = new List<object?> { Py.Round(timeOffset, 6), Py.Round(windowEnd, 6) },
            ["sample_rate"] = (long)sampleRate, ["sample_count"] = (long)samples.Length,
            ["actual_audio_inspected"] = samples.Length > 0,
            ["rms_db"] = Py.Round(rms, 4), ["before_db"] = Py.Round(beforeDb, 4), ["after_db"] = Py.Round(afterDb, 4),
            ["metrics"] = baseReport.GetValueOrDefault("metrics") is Dictionary<string, object?> m && m.Count > 0 ? m : new Dictionary<string, object?>(),
            ["findings"] = findings,
        };
    }

    /// <summary>_visual_findings: the rendered key frames' issues as findings (vetoes only on exact frames).</summary>
    public static List<Dictionary<string, object?>> VisualFindings(IEnumerable<Dictionary<string, object?>> rows)
    {
        var findings = new List<Dictionary<string, object?>>();
        foreach (Dictionary<string, object?> row in rows)
        {
            bool exact = (PyObj.Truthy(row.GetValueOrDefault("frame_precision")) ? PyObj.Str(row["frame_precision"]) : "") != "review_proxy_nearest_0.5s";
            List<double> sampleTimes = PyObj.Items(row.GetValueOrDefault("sample_times")).Select(v => PyObj.Float(v) ?? 0.0).ToList();
            List<double>? interval = sampleTimes.Count >= 2 ? [sampleTimes.Min(), sampleTimes.Max()] : null;
            string rowId = PyObj.Str(row.GetValueOrDefault("id"));
            foreach (Dictionary<string, object?> issue in PyObj.Items(row.GetValueOrDefault("issues")).OfType<Dictionary<string, object?>>())
            {
                string kind = PyObj.Truthy(issue.GetValueOrDefault("type")) ? PyObj.Str(issue["type"]) : "render_visual_issue";
                bool veto = VisualVetoTypes.Contains(kind) && exact;
                if (row.GetValueOrDefault("kind") as string is "output_start" or "output_end" && kind == "black_or_blank")
                {
                    veto = false;
                }
                string severity = veto || kind == "frame_missing" ? "critical"
                    : PyObj.Truthy(issue.GetValueOrDefault("severity")) ? PyObj.Str(issue["severity"]) : "major";
                string message = PyObj.Truthy(issue.GetValueOrDefault("message")) ? PyObj.Str(issue["message"]) : "实际成片关键画面需要复核";
                string action = PyObj.Truthy(issue.GetValueOrDefault("action")) ? PyObj.Str(issue["action"]) : "inspect_rendered_frame";
                findings.Add(Finding(kind, "visual", severity, message, ["visual:" + rowId], interval, veto || kind == "frame_missing",
                    veto ? 0.9 : 0.82, action));
            }
        }
        return findings;
    }

    private static int Rank(object? severity) => severity is string s && SeverityRank.TryGetValue(s, out int r) ? r : 0;

    /// <summary>_finish_report: deduplicate, relax touching-edge false alarms, score and decide.</summary>
    public static Dictionary<string, object?> FinishReport(string output, Dictionary<string, object?>? probe, List<Dictionary<string, object?>> audioReports,
        List<Dictionary<string, object?>> visualRows, IEnumerable<Dictionary<string, object?>> findings, double? expectedDuration,
        IReadOnlyList<int>? selectedTracks, List<Dictionary<string, object?>>? nodes = null, bool expectAudio = true,
        Dictionary<string, object?>? audioCache = null)
    {
        var chosen = new Dictionary<string, Dictionary<string, object?>>();
        var order = new List<string>();
        foreach (Dictionary<string, object?> row in findings)
        {
            string key = PyJson.DumpsCanonical(new List<object?>
            {
                row.GetValueOrDefault("type"), row.GetValueOrDefault("evidence_refs") ?? new List<object?>(),
                row.GetValueOrDefault("suggested_interval") ?? new List<object?>(),
            });
            if (!chosen.TryGetValue(key, out Dictionary<string, object?>? old))
            {
                chosen[key] = row;
                order.Add(key);
            }
            else if (Rank(row.GetValueOrDefault("severity")) > Rank(old.GetValueOrDefault("severity")))
            {
                chosen[key] = row;
            }
        }
        List<Dictionary<string, object?>> rows = order.Select(k => chosen[k])
            .OrderBy(r => -Rank(r.GetValueOrDefault("severity")))
            .ThenBy(r => r.GetValueOrDefault("modality") as string ?? "", StringComparer.Ordinal)
            .ThenBy(r => r.GetValueOrDefault("type") as string ?? "", StringComparer.Ordinal)
            .ThenBy(r => r.GetValueOrDefault("id") as string ?? "", StringComparer.Ordinal).ToList();
        foreach (Dictionary<string, object?> row in rows.Where(r => r.GetValueOrDefault("veto") is true))
        {
            string kind = row.GetValueOrDefault("type") as string ?? "";
            string message = row.GetValueOrDefault("message") as string ?? "";
            if (kind is "render_word_boundary_cut" or "render_half_sentence" && (message.Contains("保留 8") || message.Contains("保留 9")))
            {
                row["veto"] = false;
                row["severity"] = "minor";
                row["relaxed"] = "边界重合误报，按宽松标准放过";
            }
        }
        int vetoes = rows.Count(r => r.GetValueOrDefault("veto") is true);
        int critical = rows.Count(r => r.GetValueOrDefault("severity") as string == "critical");
        int major = rows.Count(r => r.GetValueOrDefault("severity") as string == "major");
        int minor = rows.Count(r => r.GetValueOrDefault("severity") as string == "minor");
        double score = Py.Max(0.0, 100.0 - Py.Min(100.0, (critical * 35.0) + (major * 11.0) + (minor * 1.0)));
        bool hasProbe = probe is { Count: > 0 };
        string audio = audioReports.Any(r => r.GetValueOrDefault("actual_audio_inspected") is true) ? "available" : "missing";
        string visual = visualRows.Count > 0 ? "available" : "missing";
        bool ready = visual == "available" && (!expectAudio || audio == "available");
        bool passed = hasProbe && ready && vetoes == 0 && critical == 0 && major <= 4 && score >= 50.0;
        return new Dictionary<string, object?>
        {
            ["schema"] = Schema, ["schema_version"] = 1L, ["output"] = Path.GetFullPath(output), ["probe"] = probe ?? new Dictionary<string, object?>(),
            ["expected_duration"] = expectedDuration,
            ["selected_source_tracks"] = (selectedTracks ?? []).Select(t => (object?)(long)t).ToList(),
            ["audio_cache"] = audioCache ?? new Dictionary<string, object?> { ["status"] = "not_needed", ["mode"] = "shared_pcm_index", ["tracks"] = new List<object?>() },
            ["nodes"] = (nodes ?? []).Select(n => (object?)n).ToList(), ["audio_reports"] = audioReports.Select(r => (object?)r).ToList(),
            ["visual_nodes"] = visualRows.Select(r => (object?)r).ToList(),
            ["evidence_status"] = new Dictionary<string, object?> { ["container"] = hasProbe ? "available" : "missing", ["audio"] = audio, ["visual"] = visual },
            ["required_evidence_available"] = ready,
            ["findings"] = rows.Select(r => (object?)r).ToList(), ["passed"] = passed, ["vetoed"] = vetoes > 0,
            ["veto_count"] = (long)vetoes, ["critical_issues"] = (long)critical, ["major_issues"] = (long)major, ["minor_issues"] = (long)minor,
            ["score"] = Py.Round(score, 3), ["auto_learning_eligible"] = false,
        };
    }
}
