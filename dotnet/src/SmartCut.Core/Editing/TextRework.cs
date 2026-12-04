namespace SmartCut.Core.Editing;

/// <summary>
/// autopilot's local text rework: carry out one director instruction at a time on the real
/// timeline (bring back sentences or the pause between two halves of a seam, drop duplicates,
/// filler and retakes), keeping a round only when the review gets no worse.
/// </summary>
public static class TextRework
{
    private static readonly string[] Structural = ["add_story_chain", "add_chapter", "add_stage"];
    private static readonly string[] Actionable = [.. Structural, "add_previous", "add_next", "drop"];

    /// <summary>apply_text_findings: the timeline after these issues' instructions, and what changed.</summary>
    public static (List<Interval> Spans, Dictionary<string, object?> Changes) ApplyFindings(
        Dictionary<string, object?> data, IReadOnlyList<Interval> spans, IEnumerable<Dictionary<string, object?>> issues,
        double fps, double duration, bool apiEnabled, string level = "medium", IEnumerable<int>? protectedIndices = null)
    {
        List<Sentence> segments = StoryStages.Sentences(data);
        var expansions = new List<Interval>();
        var drops = new List<(int Index, double Start, double End)>();
        var added = new List<int>();
        var dropped = new List<int>();
        var reasons = new List<string>();
        var requested = new HashSet<int>();
        List<bool> selectedBefore = DirectorCritic.MaskFromSpans(data, spans);
        List<string> labels = DirectorCritic.ClassifyStages(data);
        List<double> scores = DirectorCritic.ScoresOf(data, apiEnabled);
        foreach (Dictionary<string, object?> issue in issues)
        {
            if (DirectorCritic.Str(issue, "severity") is not ("critical" or "major"))
            {
                continue;
            }
            List<int> indices = DirectorCritic.Indices(issue).Where(i => i >= 0 && i < segments.Count).ToList();
            string action = DirectorCritic.Str(issue, "action");
            if (action is "add_story_chain" or "add_stage" or "add_chapter" && indices.Count > 0)
            {
                List<int> additions;
                string reason;
                if (action == "add_story_chain")
                {
                    additions = indices;
                    reason = "补回章节目标/过程/结果/过渡";
                }
                else
                {
                    double weight = action == "add_stage" ? 0.16 : 0.18;
                    string[] preferred = action == "add_stage" ? ["goal", "result", "closing"] : ["goal", "result", "explain"];
                    int best = indices[0];
                    (double, int) Key(int i) => (scores[i] + (preferred.Contains(labels[i]) ? weight : 0.0), -i);
                    foreach (int i in indices.Skip(1))
                    {
                        if (Key(i).CompareTo(Key(best)) > 0)
                        {
                            best = i;
                        }
                    }
                    int before = action == "add_chapter" || labels[best] is "goal" or "explain" or "result" ? 1 : 0;
                    int after = action == "add_chapter" || labels[best] is "goal" or "result" ? 1 : 0;
                    var context = Enumerable.Repeat(false, segments.Count).ToList();
                    DirectorCritic.AddContext(context, best, segments, before, after);
                    additions = Enumerable.Range(0, context.Count).Where(i => context[i]).ToList();
                    reason = action == "add_stage" ? "补回" + labels[best] : "补回章节关键节点";
                }
                foreach (int index in additions)
                {
                    Sentence row = segments[index];
                    if (row.End > row.Start)
                    {
                        expansions.Add(new Interval(row.Start, row.End));
                        requested.Add(index);
                        if (!selectedBefore[index])
                        {
                            added.Add(index);
                        }
                    }
                }
                reasons.Add(reason);
            }
            else if (action is "add_previous" or "add_next" && indices.Count > 0)
            {
                int first = indices[0], last = indices[^1];
                Sentence firstRow = segments[first], lastRow = segments[last];
                double gap = lastRow.Start - firstRow.End;
                if (first != last && gap <= DirectorCritic.ContextMaxGap)
                {
                    expansions.Add(new Interval(firstRow.Start, lastRow.End));
                    added.AddRange(indices);
                    foreach (int i in indices)
                    {
                        requested.Add(i);
                    }
                    reasons.Add("补回接缝上下文");
                }
                else
                {
                    int index = action == "add_previous" ? first : last;
                    Sentence row = segments[index];
                    if (row.End > row.Start)
                    {
                        expansions.Add(new Interval(row.Start, row.End));
                        added.Add(index);
                        requested.Add(index);
                        reasons.Add("修复文字承接");
                    }
                }
            }
            else if (action == "drop" && DirectorCritic.Str(issue, "type") is "duplicate" or "offtopic" or "retake")
            {
                foreach (int index in indices)
                {
                    Sentence row = segments[index];
                    if (row.End > row.Start)
                    {
                        drops.Add((index, row.Start, row.End));
                    }
                }
                if (indices.Count > 0)
                {
                    reasons.Add("移除" + DirectorCritic.Str(issue, "type"));
                }
            }
        }

        List<Interval> repaired = SpanGuards.ApplyExpansions(spans, expansions);
        SortedSet<int> story = StoryStages.StoryChain(data, level, apiEnabled);
        HashSet<int> protectedSet = DirectorCritic.ProtectedIndices(labels, DirectorCritic.MaskFromSpans(data, repaired), story);
        foreach (int i in protectedIndices ?? [])
        {
            protectedSet.Add(i);
        }
        protectedSet.UnionWith(requested);
        foreach (var (index, dropStart, dropEnd) in drops.OrderBy(d => d.Index).ThenBy(d => d.Start).ThenBy(d => d.End))
        {
            if (protectedSet.Contains(index))
            {
                continue;
            }
            dropped.Add(index);
            var next = new List<Interval>();
            foreach (Interval span in repaired)
            {
                if (dropEnd <= span.Start + 1e-6 || dropStart >= span.End - 1e-6)
                {
                    next.Add(span);
                    continue;
                }
                if (dropStart > span.Start + 0.08)
                {
                    next.Add(new Interval(span.Start, Py.Min(span.End, dropStart)));
                }
                if (dropEnd < span.End - 0.08)
                {
                    next.Add(new Interval(Py.Max(span.Start, dropEnd), span.End));
                }
            }
            repaired = next;
        }
        repaired = SpanGuards.FrameSafeSpans(repaired, fps, duration);
        return (repaired, DirectorCritic.Changes(added, dropped, reasons));
    }

    private static List<(double, double)> Signature(IEnumerable<Interval> spans) =>
        spans.Select(s => (Py.Round(s.Start, 6), Py.Round(s.End, 6))).ToList();

    private sealed class SignatureComparer : IEqualityComparer<List<(double, double)>>, IComparer<List<(double, double)>>
    {
        public static readonly SignatureComparer Instance = new();

        public bool Equals(List<(double, double)>? x, List<(double, double)>? y) => x!.SequenceEqual(y!);

        public int GetHashCode(List<(double, double)> obj)
        {
            var hash = new HashCode();
            foreach (var row in obj)
            {
                hash.Add(row);
            }
            return hash.ToHashCode();
        }

        public int Compare(List<(double, double)>? x, List<(double, double)>? y)
        {
            for (int i = 0; i < Math.Min(x!.Count, y!.Count); i++)
            {
                int c = x[i].CompareTo(y[i]);
                if (c != 0)
                {
                    return c;
                }
            }
            return x.Count.CompareTo(y.Count);
        }
    }

    private static string IssueKey(Dictionary<string, object?> row) =>
        $"{DirectorCritic.Str(row, "type")}|{DirectorCritic.Str(row, "action")}|{string.Join(",", DirectorCritic.Indices(row))}";

    private static List<Dictionary<string, object?>> Serious(Dictionary<string, object?>? report) =>
        DirectorCritic.Issues(report).Where(row => DirectorCritic.Str(row, "severity") is "critical" or "major" || PyObj.Truthy(row.GetValueOrDefault("veto"))).ToList();

    /// <summary>
    /// direct_text_rework: each round tries every actionable serious issue on its own and keeps
    /// the best candidate (structural fixes first, then fewest issues, highest score) that clears
    /// its target, adds no critical issue and keeps the structure scores. Returns the timeline,
    /// its review, the combined changes and the accepted rounds.
    /// </summary>
    public static (List<Interval> Spans, Dictionary<string, object?> Report, Dictionary<string, object?> Changes, List<object?> History) Direct(
        Dictionary<string, object?> data, IReadOnlyList<Interval> spans, Dictionary<string, object?>? report, bool apiEnabled,
        string level = "medium", double? targetSeconds = null, double fps = 30.0, double duration = 0.0, int maxRounds = 12,
        Action<Dictionary<string, object?>, List<Interval>>? onReview = null)
    {
        List<Interval> currentSpans = spans.ToList();
        Dictionary<string, object?> currentReport = report is null ? new() : new(report);
        var added = new List<int>();
        var dropped = new List<int>();
        var reasons = new List<string>();
        var history = new List<object?>();
        var seen = new HashSet<List<(double, double)>>(SignatureComparer.Instance) { Signature(currentSpans) };
        onReview?.Invoke(currentReport, currentSpans.ToList());
        for (int round = 1; round <= Math.Max(0, maxRounds); round++)
        {
            List<Dictionary<string, object?>> currentSerious = Serious(currentReport);
            List<Dictionary<string, object?>> currentIssues = currentSerious.Where(row => Actionable.Contains(DirectorCritic.Str(row, "action"))).ToList();
            if (currentIssues.Count == 0)
            {
                break;
            }
            (int Structural, int Count, double Score, List<(double, double)> Signature)? bestRank = null;
            (List<Interval> Spans, Dictionary<string, object?> Report, Dictionary<string, object?> Changes, Dictionary<string, object?> Issue, List<(double, double)> Signature)? best = null;
            foreach (Dictionary<string, object?> issue in currentIssues)
            {
                var (candidateSpans, changes) = ApplyFindings(data, currentSpans, [issue], fps, duration, apiEnabled, level, added);
                List<(double, double)> signature = Signature(candidateSpans);
                if (seen.Contains(signature) || candidateSpans.SequenceEqual(currentSpans))
                {
                    continue;
                }
                Dictionary<string, object?> candidateReport = DirectorCritic.Review(data, candidateSpans, apiEnabled, null, targetSeconds, level);
                List<Dictionary<string, object?>> candidateIssues = Serious(candidateReport);
                var candidateKeys = candidateIssues.Select(IssueKey).ToHashSet();
                bool removedTarget = !candidateKeys.Contains(IssueKey(issue));
                bool countOk = candidateIssues.Count < currentSerious.Count || (removedTarget && candidateIssues.Count <= currentSerious.Count);
                bool criticalOk = candidateIssues.Count(r => DirectorCritic.Str(r, "severity") == "critical")
                                  <= currentSerious.Count(r => DirectorCritic.Str(r, "severity") == "critical");
                double c(string key) => DirectorCritic.Num(candidateReport, key);
                double p(string key) => DirectorCritic.Num(currentReport, key);
                bool structureOk = c("story_score") >= p("story_score") - 1e-6
                                   && c("chapter_score") >= p("chapter_score") - 1e-6
                                   && c("stage_score") >= p("stage_score") - 1e-6
                                   && c("continuity_score") >= p("continuity_score") - 0.03
                                   && c("relevance_score") >= p("relevance_score") - 0.03
                                   && c("score") >= p("score") - 2.0;
                if (!countOk || !criticalOk || !structureOk)
                {
                    continue;
                }
                var rank = (Structural.Contains(DirectorCritic.Str(issue, "action")) ? 0 : 1, candidateIssues.Count, -c("score"), signature);
                if (bestRank is null || CompareRank(rank, bestRank.Value) < 0)
                {
                    bestRank = rank;
                    best = (candidateSpans, candidateReport, changes, issue, signature);
                }
            }
            if (best is null)
            {
                break;
            }
            var chosen = best.Value;
            currentSpans = chosen.Spans;
            currentReport = chosen.Report;
            seen.Add(chosen.Signature);
            added.AddRange(PyObj.Items(chosen.Changes["added"]).Select(v => (int)(long)v!));
            dropped.AddRange(PyObj.Items(chosen.Changes["dropped"]).Select(v => (int)(long)v!));
            reasons.AddRange(PyObj.Items(chosen.Changes["reasons"]).Select(v => (string)v!));
            history.Add(new Dictionary<string, object?>
            {
                ["round"] = (long)round,
                ["accepted"] = true,
                ["target"] = new List<object?>
                {
                    chosen.Issue.GetValueOrDefault("type"), chosen.Issue.GetValueOrDefault("action"),
                    DirectorCritic.Indices(chosen.Issue).Select(i => (object?)(long)i).ToList(),
                },
                ["report"] = currentReport,
                ["changes"] = chosen.Changes,
            });
            onReview?.Invoke(currentReport, currentSpans.ToList());
        }
        return (currentSpans, currentReport, DirectorCritic.Changes(added, dropped, reasons), history);
    }

    private static int CompareRank((int Structural, int Count, double Score, List<(double, double)> Signature) a,
        (int Structural, int Count, double Score, List<(double, double)> Signature) b)
    {
        int c = a.Structural.CompareTo(b.Structural);
        if (c != 0)
        {
            return c;
        }
        c = a.Count.CompareTo(b.Count);
        if (c != 0)
        {
            return c;
        }
        c = a.Score.CompareTo(b.Score);
        return c != 0 ? c : SignatureComparer.Instance.Compare(a.Signature, b.Signature);
    }
}
