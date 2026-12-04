namespace SmartCut.Core.Editing;

/// <summary>
/// The pure helpers of autopilot's audio director: which issue an audio finding is
/// (audio_issue_key), moving the exact cut each finding came from (apply_boundary_findings),
/// downgrading what repeated repairs could not settle (settle_audio_reports), and turning plain
/// picture jumps into directions for the transition role (prepare_visual_report).
/// </summary>
public static class AudioRework
{
    private static string S(object? value) => PyObj.Str(value);

    private static List<Dictionary<string, object?>> Dicts(object? value) => PyObj.Items(value).OfType<Dictionary<string, object?>>().ToList();

    /// <summary>audio_issue_key: the explicit key, else anchor|track|type.</summary>
    public static string IssueKey(Dictionary<string, object?> report, Dictionary<string, object?> row)
    {
        if (PyObj.Truthy(row.GetValueOrDefault("issue_key")))
        {
            return S(row["issue_key"]);
        }
        object? anchor = PyObj.Truthy(report.GetValueOrDefault("anchor_key")) ? report["anchor_key"] : row.GetValueOrDefault("anchor_key");
        if (!PyObj.Truthy(anchor))
        {
            object? index = report.TryGetValue("span_index", out object? si) ? si : row.GetValueOrDefault("span_index", 0L);
            object? kind = PyObj.Truthy(report.GetValueOrDefault("review_kind")) ? report["review_kind"]
                : PyObj.Truthy(row.GetValueOrDefault("action")) ? row["action"] : "audio";
            anchor = $"legacy:{S(index)}:{S(kind)}";
        }
        object? track = PyObj.Truthy(report.GetValueOrDefault("track_id")) ? report["track_id"] : row.GetValueOrDefault("track_id");
        object? type = PyObj.Truthy(row.GetValueOrDefault("issue_type")) ? row["issue_type"] : row.GetValueOrDefault("type");
        return $"{S(anchor)}|{(PyObj.Truthy(track) ? S(track) : "")}|{S(type)}";
    }

    private static int? ToIndex(object? value) => value switch
    {
        long l => (int)l,
        int i => i,
        bool b => b ? 1 : 0,
        double d when double.IsFinite(d) => (int)Math.Truncate(d),
        string s when Py.TryParseInt(s, out long parsed) => (int)parsed,
        _ => null,
    };

    /// <summary>
    /// apply_boundary_findings: each report's serious expand findings move only the cut of the
    /// span the window belongs to, outward, when the evidence touches that cut. Returns the
    /// frame-safe timeline and the changes made.
    /// </summary>
    public static (List<Interval> Spans, List<Dictionary<string, object?>> Applied) ApplyBoundaryFindings(
        IReadOnlyList<Interval> spans, IEnumerable<Dictionary<string, object?>> reports, double fps = 30.0, double duration = 0.0)
    {
        List<double[]> rows = spans.Select(s => new[] { s.Start, s.End }).ToList();
        var applied = new List<Dictionary<string, object?>>();
        foreach (Dictionary<string, object?> report in reports)
        {
            int spanIndex = ToIndex(report.GetValueOrDefault("span_index")) ?? -1;
            if (!(spanIndex >= 0 && spanIndex < rows.Count))
            {
                string kind = PyObj.Truthy(report.GetValueOrDefault("review_kind")) ? S(report["review_kind"]) : "";
                object? boundary = report.GetValueOrDefault("boundary_time");
                if (boundary is null)
                {
                    IReadOnlyList<object?> reviewed = PyObj.Truthy(report.GetValueOrDefault("span")) ? PyObj.Items(report["span"]) : [];
                    if (reviewed.Count == 2)
                    {
                        boundary = kind == "cut_start" ? reviewed[0] : reviewed[1];
                    }
                }
                double? boundaryTime = PyObj.Float(boundary);
                if (boundaryTime is double bt && rows.Count > 0)
                {
                    int edge = kind == "cut_start" ? 0 : 1;
                    spanIndex = Enumerable.Range(0, rows.Count).Aggregate((x, y) => Math.Abs(rows[y][edge] - bt) < Math.Abs(rows[x][edge] - bt) ? y : x);
                }
                else if (rows.Count > 0)
                {
                    foreach (Dictionary<string, object?> candidate in Dicts(report.GetValueOrDefault("findings")))
                    {
                        IReadOnlyList<object?> interval = PyObj.Truthy(candidate.GetValueOrDefault("suggested_interval")) ? PyObj.Items(candidate["suggested_interval"]) : [];
                        string action = S(candidate.GetValueOrDefault("action"));
                        if (interval.Count != 2 || action is not ("expand_start" or "expand_end"))
                        {
                            continue;
                        }
                        double left = PyObj.Float(interval[0])!.Value, right = PyObj.Float(interval[1])!.Value;
                        int edge = action == "expand_start" ? 0 : 1;
                        List<int> touching = Enumerable.Range(0, rows.Count).Where(i => left - 0.06 <= rows[i][edge] && rows[i][edge] <= right + 0.06).ToList();
                        if (touching.Count > 0)
                        {
                            double Distance(int i) => Py.Min(Math.Abs(rows[i][edge] - left), Math.Abs(rows[i][edge] - right));
                            spanIndex = touching.Aggregate((x, y) => Distance(y) < Distance(x) ? y : x);
                            break;
                        }
                    }
                }
            }
            if (!(spanIndex >= 0 && spanIndex < rows.Count))
            {
                continue;
            }
            foreach (Dictionary<string, object?> finding in Dicts(report.GetValueOrDefault("findings")))
            {
                string action = PyObj.Truthy(finding.GetValueOrDefault("action")) ? S(finding["action"]) : "";
                IReadOnlyList<object?> interval = PyObj.Truthy(finding.GetValueOrDefault("suggested_interval")) ? PyObj.Items(finding["suggested_interval"]) : [];
                if (action is not ("expand_start" or "expand_end") || interval.Count != 2
                    || finding.GetValueOrDefault("severity") as string is not ("critical" or "major"))
                {
                    continue;
                }
                if (PyObj.Float(interval[0]) is not double suggestedStart || PyObj.Float(interval[1]) is not double suggestedEnd)
                {
                    continue;
                }
                double oldStart = rows[spanIndex][0], oldEnd = rows[spanIndex][1];
                if (action == "expand_start")
                {
                    if (suggestedEnd < oldStart - 0.06)
                    {
                        continue;
                    }
                    double newStart = Py.Min(oldStart, suggestedStart);
                    if (newStart < oldStart - 1e-4)
                    {
                        rows[spanIndex][0] = newStart;
                        applied.Add(Change(spanIndex, action, oldStart, newStart, finding));
                    }
                }
                else
                {
                    if (suggestedStart > oldEnd + 0.06)
                    {
                        continue;
                    }
                    double newEnd = Py.Max(oldEnd, suggestedEnd);
                    if (newEnd > oldEnd + 1e-4)
                    {
                        rows[spanIndex][1] = newEnd;
                        applied.Add(Change(spanIndex, action, oldEnd, newEnd, finding));
                    }
                }
            }
        }
        List<Interval> safe = SpanGuards.FrameSafeSpans(rows.Select(r => new Interval(r[0], r[1])), fps, duration);
        return (safe, applied);
    }

    private static Dictionary<string, object?> Change(int index, string action, double before, double after, Dictionary<string, object?> finding) => new()
    {
        ["span_index"] = (long)index, ["action"] = action, ["before"] = before, ["after"] = after, ["finding_id"] = finding.GetValueOrDefault("id"),
    };

    private static bool HasWordRef(Dictionary<string, object?> report, Dictionary<string, object?> row)
    {
        if (row.ContainsKey("boundary_word_refs"))
        {
            return PyObj.Truthy(row["boundary_word_refs"]);
        }
        List<string> refs = PyObj.Items(row.GetValueOrDefault("evidence_refs")).Select(S).ToList();
        return PyObj.Truthy(report.GetValueOrDefault("word_refs")) || refs.Any(r => r.StartsWith('s') && r.Contains(".w", StringComparison.Ordinal));
    }

    /// <summary>
    /// settle_audio_reports: a waveform-only speech signal without a word that one repair did not
    /// settle becomes transition guidance, and so does a game-sound tail after two repairs; each
    /// report is rescored. <paramref name="repairAttempts"/> null means "repaired if any rework ran".
    /// </summary>
    public static List<Dictionary<string, object?>> SettleAudioReports(IEnumerable<Dictionary<string, object?>> reports, int reworkRounds = 0,
        IReadOnlyDictionary<string, long>? repairAttempts = null)
    {
        var settled = new List<Dictionary<string, object?>>();
        foreach (Dictionary<string, object?> original in reports)
        {
            var report = (Dictionary<string, object?>)DirectorIssueLedger.Copy(original)!;
            var findings = new List<object?>();
            foreach (Dictionary<string, object?> finding in Dicts(report.GetValueOrDefault("findings")))
            {
                var row = new Dictionary<string, object?>(finding);
                if (!row.ContainsKey("issue_type"))
                {
                    row["issue_type"] = row.GetValueOrDefault("type");
                }
                bool wordRef = HasWordRef(report, row);
                string key = IssueKey(report, row);
                long repairedCount = repairAttempts is null ? (reworkRounds > 0 ? 1 : 0) : repairAttempts.GetValueOrDefault(key, 0);
                bool repaired = repairedCount > 0;
                double confidence = PyObj.Truthy(row.GetValueOrDefault("confidence")) ? PyObj.Float(row["confidence"]) ?? 0.0 : 0.0;
                string type = S(row.GetValueOrDefault("type"));
                bool lowConfidenceSpeech = type is "speech_cut_start" or "speech_cut_end" && confidence <= 0.72 + 1e-6 && !wordRef && repaired;
                bool persistentTail = type == "important_audio_tail" && (repairAttempts is null ? repaired : repairedCount >= 2);
                if (lowConfidenceSpeech)
                {
                    row["type"] = "unconfirmed_boundary_activity";
                    row["severity"] = "minor";
                    row["veto"] = false;
                    row["action"] = "transition_guard";
                    row["learnable"] = false;
                    row["message"] = "切口附近有持续声音但没有词级证据，已加保护并交由转场复核";
                }
                else if (persistentTail)
                {
                    row["severity"] = "minor";
                    row["veto"] = false;
                    row["action"] = "audio_crossfade";
                    row["learnable"] = false;
                    row["message"] = "游戏声音尾部已扩展保护，剩余连续声交由音频转场处理";
                }
                findings.Add(row);
            }
            report["findings"] = findings;
            report["score"] = Py.Round(Py.Max(0.0, 100.0 - Py.Sum(findings.Cast<Dictionary<string, object?>>().Select(r => r.GetValueOrDefault("severity") as string switch
            {
                "critical" => 35.0, "major" => 12.0, "minor" => 4.0, "info" => 0.0, _ => 12.0,
            }))), 3);
            settled.Add(report);
        }
        return settled;
    }

    /// <summary>prepare_visual_report: ordinary hard picture jumps become directions for the transition role.</summary>
    public static (Dictionary<string, object?>? Report, List<object?> Directives) PrepareVisualReport(Dictionary<string, object?>? visualReport)
    {
        var report = visualReport is null ? null : (Dictionary<string, object?>)DirectorIssueLedger.Copy(visualReport)!;
        var directives = new List<object?>();
        foreach (Dictionary<string, object?> node in Dicts(report?.GetValueOrDefault("nodes")))
        {
            foreach (Dictionary<string, object?> issue in Dicts(node.GetValueOrDefault("issues")))
            {
                if (S(issue.GetValueOrDefault("type")) == "hard_visual_jump" && S(issue.GetValueOrDefault("action")) == "inspect_transition")
                {
                    directives.Add(new Dictionary<string, object?>
                    {
                        ["node_id"] = node.GetValueOrDefault("id"),
                        ["interval"] = (PyObj.Truthy(node.GetValueOrDefault("sample_times")) ? PyObj.Items(node["sample_times"]) : []).ToList(),
                        ["operation"] = "choose_safe_transition",
                    });
                    issue["severity"] = "minor";
                    issue["action"] = "apply_transition";
                    issue["message"] = "画面跳变已交由转场岗位选择硬切或短叠化";
                }
            }
        }
        return (report, directives);
    }
}
