using System.Diagnostics;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Pipeline;

/// <summary>
/// autopilot's audio director: relisten to every cut edge (and a budget of other windows) on
/// every selected track, repair the exact cut a serious finding came from, relisten, and stop
/// when nothing actionable is left, a repair would repeat a timeline, or an issue has used its
/// attempts. Issues live in the ledger across rounds; edges keep their identity across repairs
/// through anchors. State (attempts, rounds, anchors) carries over between calls, as on the run.
/// </summary>
public sealed class AudioDirector(
    IndexData data,
    IReadOnlyList<int> selected,
    Func<int, double, double, float[]> readSamples,
    DirectorIssueLedger ledger,
    Action<string> log,
    string taskId,
    Action<Dictionary<string, object?>>? saveSnapshot = null,
    bool enabled = true,
    int reworkRounds = 12,
    int maxWindows = 28,
    double audioGuard = 0.0,
    IReadOnlyList<string>? boundaryMemoryIds = null)
{
    private const int SampleRate = 16000;
    private readonly Dictionary<string, Dictionary<string, object?>> _reviewCache = [];
    private HashSet<(string, string)> _expectedPairs = [];
    private readonly Stopwatch _sinceSave = Stopwatch.StartNew();
    private bool _savedOnce;

    public DirectorIssueLedger Ledger => ledger;

    /// <summary>Repair attempts per issue key, over every phase of the task.</summary>
    public Dictionary<string, long> Attempts { get; } = [];

    /// <summary>How many repair rounds have run (the progress line's "第 N 次局部修复").</summary>
    public int Rounds { get; set; }

    /// <summary>Each current span with the anchors of its two edges.</summary>
    public List<(Interval Span, Dictionary<string, string> Anchors)> Lineage { get; private set; } = [];

    public long AnchorSerial { get; private set; }

    public List<Interval> ReviewSpans { get; private set; } = [];

    public HashSet<string> AppliedMemoryIds { get; } = [];

    private static string S(object? value) => PyObj.Str(value);

    /// <summary>director_progress: the "found / resolved / remaining" line.</summary>
    private void Progress(long total, long resolved, int round, string message, long reopened)
    {
        total = Math.Max(0, total);
        resolved = total > 0 ? Math.Max(0, Math.Min(total, resolved)) : 0;
        string text = $"发现 {total} 个问题，已解决 {resolved} 个，剩余 {Math.Max(0, total - resolved)} 个";
        if (round != 0)
        {
            text += $" · 第 {round} 次局部修复";
        }
        if (reopened != 0)
        {
            text += $" · 复发 {reopened} 个";
        }
        if (message.Length > 0)
        {
            text += " · " + message;
        }
        log("导演返工进度：" + text);
    }

    /// <summary>report_director_issues: log the progress and checkpoint the ledger (at most once a second unless forced).</summary>
    public Dictionary<string, object?> ReportIssues(int round, string message = "", bool force = false)
    {
        Dictionary<string, object?> counts = ledger.Counts();
        Progress((long)counts["total"]!, (long)counts["resolved"]!, round, message, (long)counts["reopened"]!);
        if (!force && _savedOnce && _sinceSave.Elapsed.TotalSeconds < 1.0)
        {
            return counts;
        }
        _savedOnce = true;
        _sinceSave.Restart();
        Dictionary<string, object?> snapshot = ledger.Snapshot();
        snapshot["task_id"] = taskId;
        snapshot["repair_count"] = (long)round;
        snapshot["spans"] = ReviewSpans.Select(s => (object?)new List<object?> { s.Start, s.End }).ToList();
        snapshot["message"] = message;
        snapshot["audio_lineage"] = LineageToPython();
        snapshot["audio_anchor_serial"] = AnchorSerial;
        snapshot["audio_attempts"] = Attempts.ToDictionary(p => p.Key, p => (object?)p.Value);
        try
        {
            saveSnapshot?.Invoke(snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("   导演问题台账保存失败：" + (ex.Message.Length > 100 ? ex.Message[..100] : ex.Message));
        }
        return counts;
    }

    public List<object?> LineageToPython() => Lineage.Select(row => (object?)new Dictionary<string, object?>
    {
        ["span"] = new List<object?> { row.Span.Start, row.Span.End },
        ["anchors"] = row.Anchors.ToDictionary(p => p.Key, p => (object?)p.Value),
    }).ToList();

    /// <summary>observe_director_issues: reconcile one reviewed scope of the current timeline.</summary>
    public List<Dictionary<string, object?>> ObserveIssues(string scope, IEnumerable<Dictionary<string, object?>> findings, IReadOnlyList<Interval> spans,
        bool complete = true, object? coverage = null)
    {
        ReviewSpans = spans.ToList();
        return ledger.Observe(scope, findings, SpanGuards.TimelineRevision(spans), coverage, complete, allowRevisit: true);
    }

    /// <summary>observe_text_issues: the text review's issues, the grouped kinds under one key each.</summary>
    public List<Dictionary<string, object?>> ObserveTextIssues(Dictionary<string, object?>? report, IReadOnlyList<Interval> spans)
    {
        var rows = new List<Dictionary<string, object?>>();
        foreach (Dictionary<string, object?> issue in DirectorCritic.Issues(report))
        {
            var row = new Dictionary<string, object?>(issue);
            row.TryAdd("modality", "text");
            row.TryAdd("suggested_interval", row.GetValueOrDefault("interval"));
            if (S(row.GetValueOrDefault("type")) is "duplicate" or "offtopic" or "retake" or "over_budget")
            {
                row.TryAdd("issue_key", "text:group:" + S(row["type"]));
            }
            rows.Add(row);
        }
        return ObserveIssues("text", rows, spans);
    }

    /// <summary>audio_boundary_anchors: carry each edge's identity through expansion, merges and reindexing.</summary>
    public List<Dictionary<string, string>> BoundaryAnchors(IReadOnlyList<Interval> spans)
    {
        var old = Lineage;
        var current = spans.Select(s => (Span: s, Anchors: new Dictionary<string, string>())).ToList();
        foreach (var (edge, kind) in new[] { (0, "cut_start"), (1, "cut_end") })
        {
            var candidates = new List<(double Distance, int Index, int Previous)>();
            for (int index = 0; index < current.Count; index++)
            {
                var (a, b) = (current[index].Span.Start, current[index].Span.End);
                for (int previous = 0; previous < old.Count; previous++)
                {
                    var (pa, pb) = (old[previous].Span.Start, old[previous].Span.End);
                    if (Py.Min(b, pb) > Py.Max(a, pa) + 1e-6)
                    {
                        double mine = edge == 0 ? a : b, theirs = edge == 0 ? pa : pb;
                        candidates.Add((Math.Abs(mine - theirs), index, previous));
                    }
                }
            }
            var usedNew = new HashSet<int>();
            var usedOld = new HashSet<int>();
            foreach (var (_, index, previous) in candidates.OrderBy(c => c.Distance).ThenBy(c => c.Index).ThenBy(c => c.Previous))
            {
                if (usedNew.Contains(index) || usedOld.Contains(previous))
                {
                    continue;
                }
                current[index].Anchors[kind] = old[previous].Anchors[kind];
                usedNew.Add(index);
                usedOld.Add(previous);
            }
            foreach (var row in current)
            {
                if (!row.Anchors.ContainsKey(kind))
                {
                    AnchorSerial++;
                    row.Anchors[kind] = $"edge:{AnchorSerial}:{kind}";
                }
            }
        }
        Lineage = current;
        return current.Select(r => r.Anchors).ToList();
    }

    /// <summary>
    /// _WorkflowRun.words as normalize_words reads it: each evidence word copied with its id, text
    /// and times, and the segment's track as source_track whenever the segment has exactly one.
    /// </summary>
    private List<object?> WordRows()
    {
        var rows = new List<(double Start, double End, string Id, Dictionary<string, object?> Row)>();
        foreach (Dictionary<string, object?> segment in data.SegmentEvidence())
        {
            object? segmentId = segment.GetValueOrDefault("segment_id");
            string id = PyObj.Truthy(segmentId) ? S(segmentId) : "segment";
            IReadOnlyList<object?> tracks = PyObj.Truthy(segment.GetValueOrDefault("source_audio_tracks")) ? PyObj.Items(segment["source_audio_tracks"]) : [];
            int order = 0;
            foreach (object? item in PyObj.Items(segment.GetValueOrDefault("words")))
            {
                order++;
                if (item is not Dictionary<string, object?> word || !word.ContainsKey("start") || !word.ContainsKey("end")
                    || PyObj.Float(word["start"]) is not double start || PyObj.Float(word["end"]) is not double end || end <= start)
                {
                    continue;
                }
                var row = new Dictionary<string, object?>(word);
                object? text = word.TryGetValue("text", out object? t) ? t : word.GetValueOrDefault("word", "");
                string wordId = $"{id}.w{order:0000}";
                row["id"] = wordId;
                row["word"] = PyObj.Truthy(text) ? S(text) : "";
                row["start"] = start;
                row["end"] = end;
                row["required"] = true;
                row["source_audio_tracks"] = tracks.ToList();
                if (tracks.Count == 1)
                {
                    row["source_track"] = tracks[0];
                }
                rows.Add((start, end, wordId, row));
            }
        }
        return rows.OrderBy(r => r.Start).ThenBy(r => r.End).ThenBy(r => r.Id, StringComparer.Ordinal).Select(r => (object?)r.Row).ToList();
    }

    /// <summary>audio_review: the review windows, and one waveform report per window and selected track.</summary>
    public (List<Dictionary<string, object?>> Windows, List<Dictionary<string, object?>> Reports) AudioReview(IReadOnlyList<Interval> spans)
    {
        if (selected.Count == 0)
        {
            return ([], []);
        }
        List<object?> words = WordRows();
        List<Dictionary<string, object?>> windows = DirectorMultimodal.SelectReviewWindows(data.Data, spans, words, false, maxWindows);
        double duration = PyObj.Truthy(data["duration"]) ? PyObj.Float(data["duration"]) ?? 0.0 : 0.0;
        foreach (Dictionary<string, object?> pending in ledger.Pending("audio"))
        {
            string kind = PyObj.Truthy(pending.GetValueOrDefault("review_kind")) ? S(pending["review_kind"]) : "";
            if (kind is "cut_start" or "cut_end" || pending.GetValueOrDefault("boundary_time") is null)
            {
                continue;
            }
            double at = PyObj.Float(pending["boundary_time"]) ?? 0.0;
            int owner = Enumerable.Range(0, spans.Count).FirstOrDefault(i => spans[i].Start <= at && at < spans[i].End, -1);
            if (owner < 0 || windows.Any(w => S(w["kind"]) == kind && Math.Abs((double)w["time"]! - at) < 1e-6))
            {
                continue;
            }
            var (a, b) = (spans[owner].Start, spans[owner].End);
            windows.Add(new Dictionary<string, object?>
            {
                ["id"] = $"review_pending_{windows.Count}",
                ["kind"] = kind,
                ["time"] = at,
                ["interval"] = new List<object?> { Py.Max(0.0, at - 0.8), Py.Min(duration != 0 ? duration : b, at + 0.8) },
                ["target_interval"] = new List<object?> { Py.Max(a, at - 0.3), Py.Min(b, at + 0.3) },
                ["span_index"] = (long)owner,
                ["evidence_refs"] = PyObj.Truthy(pending.GetValueOrDefault("window_evidence_refs")) ? pending["window_evidence_refs"] : new List<object?>(),
                ["anchor_key"] = pending.GetValueOrDefault("anchor_key"),
                ["revisit_pending"] = true,
            });
        }
        foreach (Dictionary<string, object?> window in windows)
        {
            window["expected_audio_tracks"] = selected.Select(t => (object?)t.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        }
        _expectedPairs = windows.Where(w => S(w.GetValueOrDefault("kind")) is "cut_start" or "cut_end")
            .SelectMany(w => selected.Select(t => (S(w["id"]), t.ToString(System.Globalization.CultureInfo.InvariantCulture)))).ToHashSet();
        var speech = data.SpeechTracks(selected).ToHashSet();
        List<Dictionary<string, string>> anchors = BoundaryAnchors(spans);
        List<DirectorMultimodal.Word> wordRows = DirectorMultimodal.NormalizeWords(words);
        double[] wordStarts = wordRows.Select(w => w.Start).ToArray();
        double maxWordLength = wordRows.Count > 0 ? wordRows.Max(w => w.End - w.Start) : 0.0;
        string signature = PyJson.Dumps(wordRows.Select(w => (object?)w.ToPython()).ToList());
        int reused = 0, inspected = 0;
        var reports = new List<Dictionary<string, object?>>();
        foreach (Dictionary<string, object?> window in windows)
        {
            string kind = S(window["kind"]);
            double time = PyObj.Float(window["time"]) ?? 0.0;
            IReadOnlyList<object?> interval = PyObj.Items(window["interval"]);
            double loadStart = PyObj.Float(interval[0]) ?? 0.0, loadEnd = PyObj.Float(interval[1]) ?? 0.0;
            object? spanIndexValue = window.GetValueOrDefault("span_index");
            string anchor;
            if (kind is "cut_start" or "cut_end" && spanIndexValue is long si && si >= 0 && si < anchors.Count)
            {
                anchor = anchors[(int)si][kind];
            }
            else
            {
                object? given = window.GetValueOrDefault("anchor_key");
                anchor = PyObj.Truthy(given) ? S(given)
                    : $"{kind}:{Py.FormatFixed(time, 6)}:{string.Join(",", PyObj.Items(window.GetValueOrDefault("evidence_refs")).Select(S).Order(StringComparer.Ordinal))}";
            }
            window["anchor_key"] = anchor;
            int from = LowerBound(wordStarts, loadStart - maxWordLength), to = UpperBound(wordStarts, loadEnd);
            List<object?> nearby = wordRows.Skip(from).Take(Math.Max(0, to - from)).Select(w => (object?)w.ToPython()).ToList();
            foreach (int track in selected)
            {
                string role = speech.Contains(track) ? "speech" : "game";
                (double Start, double End) target;
                (bool Start, bool End, bool Content) flags;
                if (kind == "cut_start")
                {
                    target = (time, Py.Min(loadEnd, time + 0.24));
                    flags = (true, false, false);
                }
                else if (kind == "cut_end")
                {
                    target = (Py.Max(loadStart, time - 0.24), time);
                    flags = (false, true, false);
                }
                else
                {
                    IReadOnlyList<object?> given = PyObj.Truthy(window.GetValueOrDefault("target_interval")) ? PyObj.Items(window["target_interval"]) : [];
                    target = given.Count >= 2
                        ? (PyObj.Float(given[0]) ?? 0.0, PyObj.Float(given[1]) ?? 0.0)
                        : (Py.Max(loadStart, time - 0.30), Py.Min(loadEnd, time + 0.30));
                    flags = (false, false, true);
                }
                string key = PyJson.Dumps(new List<object?>
                {
                    track.ToString(System.Globalization.CultureInfo.InvariantCulture), role, kind, target.Start, target.End, loadStart, loadEnd,
                }) + signature;
                Dictionary<string, object?> report;
                if (_reviewCache.TryGetValue(key, out var cached))
                {
                    report = (Dictionary<string, object?>)DirectorIssueLedger.Copy(cached)!;
                    reused++;
                }
                else
                {
                    float[] samples = readSamples(track, loadStart, loadEnd);
                    if (samples.Length == 0)
                    {
                        continue;
                    }
                    report = DirectorMultimodal.AnalyzeAudioSpan(samples, SampleRate, target, nearby,
                        track.ToString(System.Globalization.CultureInfo.InvariantCulture), role, timeOffset: loadStart,
                        checkStart: flags.Start, checkEnd: flags.End, checkContent: flags.Content);
                    _reviewCache[key] = (Dictionary<string, object?>)DirectorIssueLedger.Copy(report)!;
                    inspected++;
                }
                report["review_window_id"] = window["id"];
                report["anchor_key"] = anchor;
                report["review_kind"] = kind;
                report["span_index"] = spanIndexValue;
                report["boundary_time"] = time;
                foreach (Dictionary<string, object?> finding in PyObj.Items(report.GetValueOrDefault("findings")).OfType<Dictionary<string, object?>>())
                {
                    finding["span_index"] = spanIndexValue;
                    finding["review_kind"] = kind;
                    finding["boundary_time"] = time;
                    finding["anchor_key"] = anchor;
                    finding["window_evidence_refs"] = PyObj.Items(window.GetValueOrDefault("evidence_refs")).ToList();
                }
                reports.Add(report);
            }
        }
        log($"   导演局部复听：新检查 {inspected} 个音轨窗口，复用 {reused} 个未改动窗口");
        return (windows, reports);
    }

    private static int LowerBound(double[] values, double x)
    {
        int lo = 0, hi = values.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (values[mid] < x)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    private static int UpperBound(double[] values, double x)
    {
        int lo = 0, hi = values.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (x < values[mid])
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return lo;
    }

    /// <summary>observe_audio_issues: put the reports' findings in the ledger, closing what complete edge coverage proves fixed.</summary>
    public List<Dictionary<string, object?>> ObserveAudioIssues(List<Dictionary<string, object?>> reports, IReadOnlyList<Interval> spans, bool complete = true)
    {
        var rows = new List<Dictionary<string, object?>>();
        foreach (Dictionary<string, object?> report in reports)
        {
            foreach (Dictionary<string, object?> item in PyObj.Items(report.GetValueOrDefault("findings")).OfType<Dictionary<string, object?>>())
            {
                var row = new Dictionary<string, object?>(item);
                row.TryAdd("modality", "audio");
                object? trackValue = PyObj.Truthy(report.GetValueOrDefault("track_id")) ? report["track_id"] : row.GetValueOrDefault("track_id");
                string track = PyObj.Truthy(trackValue) ? S(trackValue) : "";
                row["track_id"] = track;
                object? anchor = PyObj.Truthy(report.GetValueOrDefault("anchor_key")) ? report["anchor_key"] : row.GetValueOrDefault("anchor_key");
                if (!PyObj.Truthy(anchor))
                {
                    object? kind = PyObj.Truthy(report.GetValueOrDefault("review_kind")) ? report["review_kind"]
                        : PyObj.Truthy(row.GetValueOrDefault("action")) ? row["action"] : "audio";
                    object? index = report.TryGetValue("span_index", out object? si) ? si : row.GetValueOrDefault("span_index", 0L);
                    anchor = $"legacy:{S(index)}:{S(kind)}";
                }
                row["anchor_key"] = S(anchor);
                row["issue_key"] = AudioRework.IssueKey(report, row);
                item["anchor_key"] = S(anchor);
                item["issue_key"] = row["issue_key"];
                item["track_id"] = track;
                rows.Add(row);
            }
        }
        bool Inspected(Dictionary<string, object?> r) => !r.TryGetValue("actual_audio_inspected", out object? v) || PyObj.Truthy(v);
        var reviewed = reports.Where(Inspected).Select(r =>
            (PyObj.Truthy(r.GetValueOrDefault("review_window_id")) ? S(r["review_window_id"]) : "",
             PyObj.Truthy(r.GetValueOrDefault("track_id")) ? S(r["track_id"]) : "")).ToHashSet();
        Dictionary<string, object?>? coverage = null;
        if (_expectedPairs.Count > 0)
        {
            var anchorsCovered = new List<object?>();
            var issueIds = new List<object?>();
            foreach (Dictionary<string, object?> report in reports)
            {
                if (Inspected(report) && PyObj.Truthy(report.GetValueOrDefault("anchor_key")))
                {
                    anchorsCovered.Add(new Dictionary<string, object?>
                    {
                        ["anchor_key"] = report["anchor_key"],
                        ["track_id"] = S(report.GetValueOrDefault("track_id", "")),
                    });
                }
            }
            bool allEdges = _expectedPairs.IsSubsetOf(reviewed);
            foreach (Dictionary<string, object?> pending in ledger.Pending("audio"))
            {
                string kind = PyObj.Truthy(pending.GetValueOrDefault("review_kind")) ? S(pending["review_kind"]) : "";
                bool removedEdge = kind is "cut_start" or "cut_end" && allEdges;
                IReadOnlyList<object?> interval = PyObj.Truthy(pending.GetValueOrDefault("suggested_interval")) ? PyObj.Items(pending["suggested_interval"]) : [];
                bool removedContent = kind is not ("cut_start" or "cut_end") && interval.Count == 2
                                      && !spans.Any(s => Py.Min(PyObj.Float(interval[1]) ?? 0.0, s.End) > Py.Max(PyObj.Float(interval[0]) ?? 0.0, s.Start) + 1e-6);
                if (removedEdge || removedContent)
                {
                    issueIds.Add(pending["issue_id"]);
                }
            }
            coverage = new Dictionary<string, object?> { ["anchors"] = anchorsCovered, ["issue_ids"] = issueIds };
        }
        complete = complete && reports.Count > 0;
        List<Dictionary<string, object?>> observed = ObserveIssues("audio", rows, spans, complete, coverage);
        var ids = new Dictionary<string, object?>();
        foreach (Dictionary<string, object?> row in observed)
        {
            ids[S(row.GetValueOrDefault("issue_key"))] = row.GetValueOrDefault("issue_id");
        }
        foreach (Dictionary<string, object?> report in reports)
        {
            foreach (Dictionary<string, object?> row in PyObj.Items(report.GetValueOrDefault("findings")).OfType<Dictionary<string, object?>>())
            {
                row["issue_id"] = ids.GetValueOrDefault(S(row.GetValueOrDefault("issue_key")));
            }
        }
        return observed;
    }

    /// <summary>guide_audio_finding: a learned guard widens only a boundary the current audio already rejected.</summary>
    private Dictionary<string, object?> Guide(Dictionary<string, object?> finding, double duration)
    {
        var row = new Dictionary<string, object?>(finding);
        IReadOnlyList<object?> interval = PyObj.Truthy(row.GetValueOrDefault("suggested_interval")) ? PyObj.Items(row["suggested_interval"]) : [];
        string action = PyObj.Truthy(row.GetValueOrDefault("action")) ? S(row["action"]) : "";
        if (audioGuard <= 0.0 || interval.Count != 2 || action is not ("expand_start" or "expand_end"))
        {
            return row;
        }
        if (PyObj.Float(interval[0]) is not double start || PyObj.Float(interval[1]) is not double end)
        {
            return row;
        }
        if (action == "expand_start")
        {
            start = Py.Max(0.0, start - audioGuard);
        }
        else
        {
            end = Py.Min(duration != 0 ? duration : end + audioGuard, end + audioGuard);
        }
        row["suggested_interval"] = new List<object?> { start, end };
        row["learning_guard_sec"] = audioGuard;
        foreach (string id in boundaryMemoryIds ?? [])
        {
            AppliedMemoryIds.Add(id);
        }
        return row;
    }

    /// <summary>direct_audio_rework's result.</summary>
    public sealed record ReworkResult(
        List<Interval> Spans, List<Dictionary<string, object?>> Windows, List<Dictionary<string, object?>> Reports, string? Error,
        int RoundsUsed, List<object?> Modifications, long ProgressTotal);

    /// <summary>direct_audio_rework: relisten and repair exact audio boundaries until they settle.</summary>
    public ReworkResult DirectAudioRework(IReadOnlyList<Interval> spans, long progressTotal = 0)
    {
        var windows = new List<Dictionary<string, object?>>();
        var reports = new List<Dictionary<string, object?>>();
        string? error = null;
        var modifications = new List<object?>();
        if (!enabled)
        {
            return new ReworkResult(spans.ToList(), windows, reports, error, 0, modifications, progressTotal);
        }
        try
        {
            (windows, reports) = AudioReview(spans);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = $"{ex.GetType().Name}: {(ex.Message.Length > 180 ? ex.Message[..180] : ex.Message)}";
            log("   导演听觉证据失败：" + error);
            return new ReworkResult(spans.ToList(), windows, reports, error, 0, modifications, progressTotal);
        }
        int maxRounds = Math.Max(1, Math.Min(12, reworkRounds));
        int used = 0;
        List<Interval> current = spans.ToList();
        double duration = data.Limit;
        reports = AudioRework.SettleAudioReports(reports, 0, Attempts);
        ObserveAudioIssues(reports, current);
        ReportIssues(Rounds, "核对当前听觉问题");
        var seen = new HashSet<string> { SpanGuards.TimelineRevision(current) };
        for (int round = 1; round <= maxRounds; round++)
        {
            var actionable = new List<Dictionary<string, object?>>();
            foreach (Dictionary<string, object?> report in reports)
            {
                var copied = new Dictionary<string, object?>(report) { ["findings"] = new List<object?>() };
                foreach (Dictionary<string, object?> finding in PyObj.Items(report.GetValueOrDefault("findings")).OfType<Dictionary<string, object?>>())
                {
                    if (!(finding.GetValueOrDefault("severity") as string is "critical" or "major"
                          && finding.GetValueOrDefault("action") as string is "expand_start" or "expand_end"
                          && PyObj.Truthy(finding.GetValueOrDefault("suggested_interval"))))
                    {
                        continue;
                    }
                    List<string> refs = PyObj.Items(finding.GetValueOrDefault("evidence_refs")).Select(S).ToList();
                    bool wordRef = finding.ContainsKey("boundary_word_refs")
                        ? PyObj.Truthy(finding["boundary_word_refs"])
                        : PyObj.Truthy(report.GetValueOrDefault("word_refs")) || refs.Any(r => r.StartsWith('s') && r.Contains(".w", StringComparison.Ordinal));
                    string issueKey = PyObj.Truthy(finding.GetValueOrDefault("issue_key")) ? S(finding["issue_key"]) : S(finding.GetValueOrDefault("id"));
                    long attempts = Attempts.GetValueOrDefault(issueKey, 0);
                    double confidence = PyObj.Truthy(finding.GetValueOrDefault("confidence")) ? PyObj.Float(finding["confidence"]) ?? 0.0 : 0.0;
                    string type = S(finding.GetValueOrDefault("type"));
                    bool lowUnconfirmed = type is "speech_cut_start" or "speech_cut_end" && confidence <= 0.72 + 1e-6 && !wordRef;
                    if ((lowUnconfirmed && attempts >= 1) || (type == "important_audio_tail" && attempts >= 2) || attempts >= 3)
                    {
                        continue;
                    }
                    ((List<object?>)copied["findings"]!).Add(Guide(finding, duration));
                }
                if (((List<object?>)copied["findings"]!).Count > 0)
                {
                    actionable.Add(copied);
                }
            }
            if (actionable.Count == 0)
            {
                break;
            }
            List<Interval> before = current;
            var (requested, applied) = AudioRework.ApplyBoundaryFindings(current, actionable, data.Fps, duration);
            string signature = SpanGuards.TimelineRevision(requested);
            if (applied.Count == 0 || seen.Contains(signature) || requested.SequenceEqual(before))
            {
                break;
            }
            seen.Add(signature);
            current = requested;
            var appliedIds = applied.Select(a => S(a.GetValueOrDefault("finding_id"))).ToHashSet();
            foreach (Dictionary<string, object?> report in actionable)
            {
                foreach (Dictionary<string, object?> finding in PyObj.Items(report["findings"]).OfType<Dictionary<string, object?>>())
                {
                    if (appliedIds.Contains(S(finding.GetValueOrDefault("id"))))
                    {
                        string key = PyObj.Truthy(finding.GetValueOrDefault("issue_key")) ? S(finding["issue_key"]) : S(finding.GetValueOrDefault("id"));
                        Attempts[key] = Attempts.GetValueOrDefault(key, 0) + 1;
                    }
                }
            }
            modifications.Add(new Dictionary<string, object?>
            {
                ["source"] = "audio_director",
                ["operation"] = "direct_boundary_repair",
                ["round"] = (long)(Rounds + 1),
                ["changes"] = applied.Select(a => (object?)a).ToList(),
            });
            used = round;
            Rounds++;
            try
            {
                (windows, reports) = AudioReview(current);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = $"{ex.GetType().Name}: {(ex.Message.Length > 180 ? ex.Message[..180] : ex.Message)}";
                ReviewSpans = current.ToList();
                reports = [];
                break;
            }
            ObserveAudioIssues(reports, current);
            ReportIssues(Rounds, "定点修复后复检；只继续处理未解决位置");
        }
        reports = AudioRework.SettleAudioReports(reports, used, Attempts);
        ObserveAudioIssues(reports, current, error is null);
        Dictionary<string, object?> counts = ReportIssues(Rounds, error is null ? "本轮听觉复检完成" : "复听失败，保留未解决问题", force: true);
        return new ReworkResult(current, windows, reports, error, used, modifications, (long)counts["total"]!);
    }
}
