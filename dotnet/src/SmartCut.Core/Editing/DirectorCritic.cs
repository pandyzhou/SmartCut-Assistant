using System.Globalization;
using System.Text;

namespace SmartCut.Core.Editing;

/// <summary>
/// director_critic: the whole-video story review of a candidate cut. It checks the structure
/// (hook, goal, progress, explanation, result, closing), every chapter's story chain, the seams
/// (cuts in the middle of a sentence or after a connector), near duplicates, failed retakes and
/// filler, and the soft duration budget, turning problems into add/drop instructions; rebuild
/// applies them while the review improves. Reports are the dicts Python returns.
/// </summary>
public static class DirectorCritic
{
    private static readonly string[] HookWords = [.. StoryStages.Greet, "这期", "本期", "今天"];
    private static readonly string[] GoalWords = [.. StoryStages.GoalWords, "先做", "准备做", "要弄", "要造"];
    private static readonly string[] ProgressWords = ["接下来", "下一步", "首先", "然后", "开始", "放进去", "拿出来",
        "连接", "合成", "制作", "搭建", "安装", "升级", "测试", "调整"];
    private static readonly string[] ExplainWords = ["因为", "所以", "原理", "原因", "也就是说", "意思是", "需要",
        "必须", "用来", "这样可以", "这样就", "配方", "步骤", "方法", "先把", "再把", "如果", "相当于", "区别"];
    private static readonly string[] ResultWords = [.. StoryStages.ResultWords, "终于", "获得", "解锁", "达成", "完成了"];
    private static readonly string[] ClosingWords = [.. StoryStages.TeaseWords, "感谢观看", "这期就", "本期就", "到这里",
        "结束", "总结", "一键三连"];
    private static readonly string[] LostWords = ["在哪", "找不到", "找一下", "找找", "等一下", "等等", "看一下",
        "翻一下", "忘了", "记不清", "想不起来", "不知道放哪"];
    private static readonly string[] RetakeWords = ["重来", "再来一次", "重新来", "刚才不算", "说错了", "不对不对",
        "录错", "白录", "重新说", "从头来"];
    private static readonly string[] FillerWords = ["嗯", "啊", "呃", "额", "那个", "这个", "就是", "然后", "其实"];
    private static readonly string[] ConnectorStart = ["然后", "所以", "但是", "而且", "因为", "不过", "还有", "接着"];
    private static readonly string[] UnfinishedEnd = ["然后", "所以", "因为", "但是", "而且", "就是", "那个", "这个",
        "的话", "还有", "接下来", "比如"];

    /// <summary>BOUNDARY_GAP: a pause longer than this between two kept sentences is a seam of its own.</summary>
    public const double BoundaryGap = 1.6;

    /// <summary>CONTEXT_MAX_GAP: text continuity only holds across pauses up to this long.</summary>
    public const double ContextMaxGap = 5.0;

    private static readonly string[] StageOrder = ["hook", "goal", "progress", "explain", "result", "closing"];
    private static readonly Dictionary<string, double> StageWeights = new()
    {
        ["hook"] = 0.12, ["goal"] = 0.17, ["progress"] = 0.18, ["explain"] = 0.13, ["result"] = 0.23, ["closing"] = 0.17,
    };

    private sealed record Policy(double Overflow, double PassScore, double StoryMin, double ContinuityMin);

    private static readonly Dictionary<string, Policy> LevelPolicy = new()
    {
        ["light"] = new Policy(0.25, 72.0, 0.90, 0.92),
        ["medium"] = new Policy(0.12, 74.0, 0.95, 0.94),
        ["heavy"] = new Policy(0.20, 74.0, 0.98, 0.94),
    };

    public static string Level(string? level) => level is not null && LevelPolicy.ContainsKey(level) ? level : "medium";

    private static readonly string[] Actionable = ["add_stage", "add_chapter", "add_story_chain", "add_previous", "add_next", "drop"];

    /// <summary>_norm: only CJK, ASCII letters and digits, lower case.</summary>
    public static string Norm(string? text)
    {
        var sb = new StringBuilder();
        foreach (char c in text ?? "")
        {
            if (c is >= '一' and <= '鿿' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    private static HashSet<string> Grams(string text, int n = 3)
    {
        text = Norm(text);
        var grams = new HashSet<string>();
        for (int i = 0; i + n <= text.Length; i++)
        {
            grams.Add(text.Substring(i, n));
        }
        return grams;
    }

    /// <summary>similarity: Dice coefficient of character trigrams.</summary>
    public static double Similarity(string a, string b)
    {
        HashSet<string> aa = Grams(a), bb = Grams(b);
        if (aa.Count == 0 || bb.Count == 0)
        {
            return 0.0;
        }
        return 2.0 * aa.Count(bb.Contains) / (aa.Count + bb.Count);
    }

    private static bool Has(string text, IEnumerable<string> words)
    {
        string clean = Norm(text);
        return words.Any(word => clean.Contains(Norm(word), StringComparison.Ordinal));
    }

    /// <summary>classify_stages: one structural role per sentence, the scarce opening, goal, closing and result first.</summary>
    public static List<string> ClassifyStages(Dictionary<string, object?> data)
    {
        List<Sentence> segs = StoryStages.Sentences(data);
        if (segs.Count == 0)
        {
            return [];
        }
        object? durationValue = data.GetValueOrDefault("duration");
        double duration = PyObj.Truthy(durationValue) ? PyObj.Float(durationValue) ?? 1.0
            : segs[^1].End != 0 ? segs[^1].End : 1.0;
        List<string> baseLabels = StoryStages.LabelSentences(data);
        var labels = new List<string>();
        for (int index = 0; index < segs.Count; index++)
        {
            double a = segs[index].Start;
            string clean = Norm(segs[index].Text);
            string label = index < baseLabels.Count ? baseLabels[index] : "progress";
            if (a <= Py.Min(75.0, duration * 0.08) && (label == "hook" || Has(clean, HookWords)))
            {
                labels.Add("hook");
            }
            else if (a <= Py.Min(210.0, duration * 0.18) && (label == "goal" || Has(clean, GoalWords)))
            {
                labels.Add("goal");
            }
            else if (a >= Py.Max(0.0, duration - 210.0) && (label == "tease" || Has(clean, ClosingWords)))
            {
                labels.Add("closing");
            }
            else if (label == "result" || Has(clean, ResultWords))
            {
                labels.Add("result");
            }
            else if (clean.Length >= 6 && Has(clean, ExplainWords))
            {
                labels.Add("explain");
            }
            else
            {
                labels.Add("progress");
            }
        }
        return labels;
    }

    /// <summary>_scores_of: given (or index) scores clamped to 0..1, else a keyword heuristic; neutral with an API.</summary>
    public static List<double> ScoresOf(Dictionary<string, object?> data, bool apiEnabled, IReadOnlyList<double>? sentenceScores = null)
    {
        List<Sentence> segs = StoryStages.Sentences(data);
        if (apiEnabled)
        {
            return Enumerable.Repeat(0.5, segs.Count).ToList();
        }
        IReadOnlyList<double>? source = sentenceScores;
        if (source is null && data.GetValueOrDefault("scores") is List<object?> stored)
        {
            source = stored.Select(v => PyObj.Float(v) ?? 0.0).ToList();
        }
        if (source is not null && source.Count == segs.Count)
        {
            return source.Select(v => Py.Max(0.0, Py.Min(1.0, v))).ToList();
        }
        var scores = new List<double>();
        foreach (Sentence s in segs)
        {
            string clean = Norm(s.Text);
            double duration = Py.Max(0.3, s.End - s.Start);
            double value = 0.42;
            value += clean.Length is >= 5 and <= 42 ? 0.16 : -0.08;
            value += duration is >= 1.5 and <= 10 ? 0.10 : -0.05;
            value += Has(clean, [.. ResultWords, .. GoalWords]) ? 0.13 : 0.0;
            value += Has(clean, [.. ExplainWords, .. ProgressWords]) ? 0.08 : 0.0;
            value -= Has(clean, [.. LostWords, .. RetakeWords]) ? 0.20 : 0.0;
            scores.Add(Py.Max(0.0, Py.Min(1.0, value)));
        }
        return scores;
    }

    /// <summary>mask_from_spans: a sentence counts as kept when the spans cover at least half of it.</summary>
    public static List<bool> MaskFromSpans(Dictionary<string, object?> data, IReadOnlyList<Interval> spans, double overlapRatio = 0.5)
    {
        var mask = new List<bool>();
        foreach (Sentence s in StoryStages.Sentences(data))
        {
            double length = Py.Max(0.2, s.End - s.Start);
            double overlap = Py.Sum(spans.Select(span => Py.Max(0.0, Py.Min(s.End, span.End) - Py.Max(s.Start, span.Start))));
            mask.Add(overlap / length >= overlapRatio);
        }
        return mask;
    }

    /// <summary>spans_from_mask: kept sentences as spans, neighbours bridged across short pauses, short spans dropped.</summary>
    public static List<Interval> SpansFromMask(Dictionary<string, object?> data, IReadOnlyList<bool> mask, double bridgeGap = 1.6, double minSpan = 0.7)
    {
        List<Sentence> segs = StoryStages.Sentences(data);
        var spans = new List<Interval>();
        double[]? current = null;
        int? previous = null;
        for (int index = 0; index < mask.Count; index++)
        {
            if (!mask[index] || index >= segs.Count)
            {
                continue;
            }
            double a = segs[index].Start, b = segs[index].End;
            if (current is not null && previous is int p && index == p + 1 && a - current[1] <= bridgeGap)
            {
                current[1] = Py.Max(current[1], b);
            }
            else
            {
                if (current is not null && current[1] - current[0] >= minSpan)
                {
                    spans.Add(new Interval(current[0], current[1]));
                }
                current = [a, b];
            }
            previous = index;
        }
        if (current is not null && current[1] - current[0] >= minSpan)
        {
            spans.Add(new Interval(current[0], current[1]));
        }
        return spans;
    }

    private sealed record Chapter(double Start, double End, string Title, string Advice);

    /// <summary>_chapter_ranges: the script's chapters, else five equal stretches.</summary>
    private static List<Chapter> ChapterRanges(Dictionary<string, object?> data)
    {
        List<Dictionary<string, object?>> sections = StoryStages.ScriptSections(data);
        if (PyObj.Truthy((data.GetValueOrDefault("script") as Dictionary<string, object?>)?.GetValueOrDefault("sections")))
        {
            return sections.Select(sec => new Chapter(
                PyObj.Float(sec.GetValueOrDefault("start", 0L)) ?? 0.0,
                PyObj.Float(sec.GetValueOrDefault("end", 0L)) ?? 0.0,
                PyObj.Truthy(sec.GetValueOrDefault("title")) ? PyObj.Str(sec["title"]) : "未命名章节",
                PyObj.Truthy(sec.GetValueOrDefault("advice")) ? PyObj.Str(sec["advice"]) : "")).ToList();
        }
        object? durationValue = data.GetValueOrDefault("duration");
        double duration = PyObj.Truthy(durationValue) ? PyObj.Float(durationValue) ?? 0.0 : 0.0;
        if (duration <= 0)
        {
            return [];
        }
        const int count = 5;
        return Enumerable.Range(0, count)
            .Select(i => new Chapter(duration * i / count, duration * (i + 1) / count, $"时间段{i + 1}", "")).ToList();
    }

    private static List<int> IndicesInRange(List<Sentence> segs, double start, double end) =>
        Enumerable.Range(0, segs.Count).Where(i => start <= (segs[i].Start + segs[i].End) / 2.0 && (segs[i].Start + segs[i].End) / 2.0 <= end).ToList();

    private static double FillerDensity(string text)
    {
        string clean = Norm(text);
        int count = FillerWords.Sum(word => StoryStages.CountOccurrences(clean, Norm(word)));
        return count / Py.Max(1.0, clean.Length / 6.0);
    }

    private static Dictionary<string, object?> Issue(string kind, string severity, string message, IEnumerable<int>? indices = null,
        string action = "inspect", string? issueKey = null)
    {
        var row = new Dictionary<string, object?>
        {
            ["type"] = kind,
            ["severity"] = severity,
            ["message"] = message,
            ["indices"] = (indices ?? []).Select(i => (object?)(long)i).ToList(),
            ["action"] = action,
        };
        if (issueKey is not null)
        {
            row["issue_key"] = issueKey;
        }
        return row;
    }

    /// <summary>The issue's sentence indices.</summary>
    public static List<int> Indices(Dictionary<string, object?> issue) =>
        PyObj.Items(issue.GetValueOrDefault("indices")).Where(v => v is long or int).Select(v => (int)Convert.ToInt64(v, CultureInfo.InvariantCulture)).ToList();

    public static string Str(Dictionary<string, object?> row, string key) =>
        row.GetValueOrDefault(key) is string s ? s : "";

    public static double Num(Dictionary<string, object?> row, string key) =>
        PyObj.Truthy(row.GetValueOrDefault(key)) ? PyObj.Float(row[key]) ?? 0.0 : 0.0;

    public static List<Dictionary<string, object?>> Issues(Dictionary<string, object?>? report) =>
        PyObj.Items(report?.GetValueOrDefault("issues")).OfType<Dictionary<string, object?>>().ToList();

    private static string Pct(double value) => Py.FormatFixed(value, 1);

    /// <summary>review: the structured issues and a 0–100 score of the whole candidate timeline.</summary>
    public static Dictionary<string, object?> Review(Dictionary<string, object?> data, IReadOnlyList<Interval> spans, bool apiEnabled,
        IReadOnlyList<double>? sentenceScores = null, double? targetSeconds = null, string? level = "medium")
    {
        level = Level(level);
        Policy policy = LevelPolicy[level];
        List<Sentence> segs = StoryStages.Sentences(data);
        List<double> scores = ScoresOf(data, apiEnabled, sentenceScores);
        bool useLocalScores = !apiEnabled;
        List<string> labels = ClassifyStages(data);
        List<bool> mask = MaskFromSpans(data, spans);
        List<int> picked = Enumerable.Range(0, mask.Count).Where(i => mask[i]).ToList();
        var issues = new List<Dictionary<string, object?>>();

        List<int> chronological = Enumerable.Range(0, segs.Count)
            .OrderBy(i => segs[i].Start).ThenBy(i => segs[i].End).ThenBy(i => i).ToList();
        bool monotonic = chronological.SequenceEqual(Enumerable.Range(0, segs.Count));
        if (!monotonic)
        {
            issues.Add(Issue("timeline_out_of_order", "critical", "逐句索引没有按绝对源时间排列，不能按文本数组顺序审片",
                chronological, "rebuild_timeline"));
        }

        var stageRows = new Dictionary<string, object?>();
        double weightedCoverage = 0.0, availableWeight = 0.0;
        foreach (string kind in StageOrder)
        {
            List<int> source = Enumerable.Range(0, labels.Count).Where(i => labels[i] == kind).ToList();
            List<int> selected = source.Where(i => mask[i]).ToList();
            int required;
            double coverage;
            if (source.Count == 0)
            {
                required = 0;
                if (kind is "hook" or "goal" or "result" or "closing")
                {
                    coverage = 0.0;
                    availableWeight += StageWeights[kind];
                    issues.Add(Issue("missing_source_stage", "info", $"原素材中未识别到{kind}，无法确认整片结构完整", [], "inspect"));
                }
                else
                {
                    coverage = 1.0;
                }
            }
            else
            {
                required = kind == "result" && source.Count >= 4 ? 2 : 1;
                if (kind is "progress" or "explain" or "result")
                {
                    double ratio = kind switch { "progress" => 0.16, "explain" => 0.22, _ => 0.35 };
                    int desired = Math.Max(required, (int)Math.Ceiling(source.Count * ratio));
                    coverage = Py.Min(1.0, selected.Count / (double)Math.Max(1, desired));
                }
                else
                {
                    coverage = Py.Min(1.0, selected.Count / (double)required);
                }
                availableWeight += StageWeights[kind];
                weightedCoverage += StageWeights[kind] * coverage;
            }
            stageRows[kind] = new Dictionary<string, object?>
            {
                ["source"] = (long)source.Count,
                ["selected"] = (long)selected.Count,
                ["required"] = (long)required,
                ["coverage"] = Py.Round(coverage, 4),
            };
            if (source.Count > 0 && selected.Count < required)
            {
                string severity = kind is "goal" or "result" or "closing" ? "critical" : "major";
                issues.Add(Issue("missing_stage", severity, $"缺少{kind}（素材中有 {source.Count} 句，候选命中 {selected.Count} 句）", source, "add_stage"));
            }
        }
        double stageScore = availableWeight != 0 ? weightedCoverage / availableWeight : 1.0;

        SortedSet<int> storyRequired = StoryStages.StoryChain(data, level, apiEnabled);
        var chapters = new List<object?>();
        var chapterScores = new List<double>();
        foreach (Chapter chapter in ChapterRanges(data))
        {
            List<int> source = IndicesInRange(segs, chapter.Start, chapter.End);
            List<int> selected = source.Where(i => mask[i]).ToList();
            double coverage = selected.Count / (double)Math.Max(1, source.Count);
            List<int> requiredStory = source.Where(storyRequired.Contains).ToList();
            List<int> selectedStory = requiredStory.Where(i => mask[i]).ToList();
            double storyCoverage = requiredStory.Count > 0 ? selectedStory.Count / (double)requiredStory.Count : (selected.Count > 0 ? 1.0 : 0.0);
            bool optional = level == "heavy" && StoryStages.StoryOptional(chapter.Advice);
            chapters.Add(new Dictionary<string, object?>
            {
                ["title"] = chapter.Title,
                ["start"] = chapter.Start,
                ["end"] = chapter.End,
                ["source"] = (long)source.Count,
                ["selected"] = (long)selected.Count,
                ["retention"] = Py.Round(coverage, 4),
                ["advice"] = chapter.Advice,
                ["optional"] = optional,
                ["required_story"] = (long)requiredStory.Count,
                ["selected_story"] = (long)selectedStory.Count,
                ["story_coverage"] = Py.Round(storyCoverage, 4),
            });
            if (!optional)
            {
                chapterScores.Add(storyCoverage);
            }
            if (requiredStory.Count > 0 && selectedStory.Count < requiredStory.Count)
            {
                List<int> missing = requiredStory.Where(i => !mask[i]).ToList();
                issues.Add(Issue("story_chain_gap", storyCoverage < 0.55 ? "critical" : "major",
                    $"章节故事链不完整：{chapter.Title}（{selectedStory.Count}/{requiredStory.Count}）", missing, "add_story_chain",
                    $"text:story_chain:{Py.FormatFixed(chapter.Start, 6)}:{Py.FormatFixed(chapter.End, 6)}"));
            }
            if (source.Count > 0 && selected.Count == 0 && !optional)
            {
                issues.Add(Issue("chapter_gap", "critical", "整章缺失：" + chapter.Title, source, "add_chapter"));
            }
            else if (source.Count > 0 && coverage < 0.055 && !optional)
            {
                issues.Add(Issue("chapter_thin", "major", $"章节过薄：{chapter.Title}（仅保留 {Pct(coverage * 100)}%）", source, "add_chapter"));
            }
        }
        double chapterScore = chapterScores.Count > 0 ? Py.Sum(chapterScores) / chapterScores.Count : 1.0;
        int selectedStoryAll = storyRequired.Count(i => i < mask.Count && mask[i]);
        double storyScore = selectedStoryAll / (double)Math.Max(1, storyRequired.Count);

        int badBoundaries = 0, boundaryCount = 0;
        bool SameRetainedSpan(int left, int right)
        {
            double leftEnd = segs[left].End, rightStart = segs[right].Start;
            return spans.Any(s => s.Start <= leftEnd + 0.08 && s.End >= rightStart - 0.08);
        }
        string[] connectors = ConnectorStart.Select(Norm).ToArray();
        string[] unfinished = UnfinishedEnd.Select(Norm).ToArray();
        foreach (int i in picked)
        {
            string text = Norm(segs[i].Text);
            double previousGap = i > 0 ? segs[i].Start - segs[i - 1].End : 0.0;
            double nextGap = i + 1 < segs.Count ? segs[i + 1].Start - segs[i].End : 0.0;
            bool startsSpan = i == 0 || !mask[i - 1] || (BoundaryGap < previousGap && previousGap <= ContextMaxGap && !SameRetainedSpan(i - 1, i));
            bool endsSpan = i == mask.Count - 1 || !mask[i + 1] || (BoundaryGap < nextGap && nextGap <= ContextMaxGap && !SameRetainedSpan(i, i + 1));
            if (startsSpan)
            {
                boundaryCount++;
                if (i > 0 && previousGap <= ContextMaxGap
                    && (connectors.Any(c => text.StartsWith(c, StringComparison.Ordinal))
                        || unfinished.Any(u => Norm(segs[i - 1].Text).EndsWith(u, StringComparison.Ordinal))))
                {
                    badBoundaries++;
                    issues.Add(Issue("abrupt_start", "major", "片段从承接词或半句话中间开始", [i - 1, i], "add_previous"));
                }
            }
            if (endsSpan)
            {
                boundaryCount++;
                if (nextGap <= ContextMaxGap
                    && (unfinished.Any(u => text.EndsWith(u, StringComparison.Ordinal))
                        || (i + 1 < segs.Count && connectors.Any(c => Norm(segs[i + 1].Text).StartsWith(c, StringComparison.Ordinal)))))
                {
                    badBoundaries++;
                    issues.Add(Issue("abrupt_end", "major", "片段在未说完或强承接处结束", [i, Math.Min(i + 1, segs.Count - 1)], "add_next"));
                }
            }
        }
        double continuityScore = 1.0 - (badBoundaries / (double)Math.Max(1, boundaryCount));

        var duplicates = new SortedSet<int>();
        var lastSelected = new List<int>();
        foreach (int i in picked)
        {
            int? duplicateOf = null;
            foreach (int j in lastSelected.Skip(Math.Max(0, lastSelected.Count - 45)))
            {
                if (Similarity(segs[i].Text, segs[j].Text) >= 0.84)
                {
                    duplicateOf = j;
                    break;
                }
            }
            if (duplicateOf is int d && labels[i] is not ("hook" or "goal" or "result" or "closing"))
            {
                duplicates.Add(scores[i] <= scores[d] ? i : d);
            }
            lastSelected.Add(i);
        }
        if (duplicates.Count > 0)
        {
            issues.Add(Issue("duplicate", "major", $"候选中有 {duplicates.Count} 句近重复内容", duplicates, "drop"));
        }
        double uniqueScore = 1.0 - (duplicates.Count / (double)Math.Max(1, picked.Count));

        var retakes = new List<int>();
        var offtopic = new List<int>();
        foreach (int i in picked)
        {
            string text = segs[i].Text;
            bool isProtected = labels[i] is "hook" or "goal" or "result" or "closing";
            if (!isProtected && Has(text, RetakeWords))
            {
                retakes.Add(i);
            }
            else if (useLocalScores && !isProtected && scores[i] < 0.52 && (Has(text, LostWords) || FillerDensity(text) >= 0.75))
            {
                offtopic.Add(i);
            }
        }
        if (retakes.Count > 0)
        {
            issues.Add(Issue("retake", "critical", $"仍保留 {retakes.Count} 句失败重录信号", retakes, "drop"));
        }
        if (offtopic.Count > 0)
        {
            issues.Add(Issue("offtopic", "major", $"仍保留 {offtopic.Count} 句找东西/低信息口水", offtopic, "drop"));
        }
        double relevanceScore = 1.0 - ((retakes.Count + offtopic.Count) / (double)Math.Max(1, picked.Count));

        double keptSeconds = Py.Sum(spans.Select(s => s.End - s.Start));
        double averageScore = picked.Count > 0 ? Py.Sum(picked.Select(i => scores[i])) / picked.Count : 0.0;
        double budgetScore = 1.0;
        bool hasTarget = targetSeconds is double t0 && t0 != 0 && t0 > 0;
        if (hasTarget)
        {
            double target = targetSeconds!.Value;
            double overflow = Py.Max(0.0, keptSeconds - target);
            double allowance = target * policy.Overflow;
            budgetScore = Py.Max(0.0, 1.0 - (overflow / Py.Max(1.0, allowance)));
            if (overflow > Py.Max(5.0, allowance))
            {
                issues.Add(Issue("over_budget", "major", $"超过候选时长预算 {Pct(overflow)} 秒", [], "trim_budget"));
            }
        }
        double rawScore = 100.0 * ((0.27 * stageScore) + (0.18 * chapterScore) + (0.20 * storyScore)
                                   + (0.15 * continuityScore) + (0.08 * uniqueScore)
                                   + (0.08 * relevanceScore) + (0.04 * budgetScore));
        int critical = issues.Count(x => Str(x, "severity") == "critical");
        int major = issues.Count(x => Str(x, "severity") == "major");
        double issuePenalty = Py.Min(18.0, (critical * 5.0) + (major * 0.8));
        double score = rawScore - issuePenalty;
        bool withinBudget = !(targetSeconds is double t1 && t1 != 0) || targetSeconds <= 0
                            || keptSeconds <= (targetSeconds!.Value * (1.0 + policy.Overflow)) + 5.0;
        bool passed = score >= policy.PassScore && critical == 0 && major <= 8
                      && storyScore >= policy.StoryMin && chapterScore >= policy.StoryMin
                      && continuityScore >= policy.ContinuityMin && withinBudget;

        object? durationExact = data.TryGetValue("duration_exact", out object? exact) ? exact : data.GetValueOrDefault("duration");
        List<SourceEvent> events = SourceTimeline.BuildEvents(data.GetValueOrDefault("segments"), durationExact);
        var eventBySource = new Dictionary<int, SourceEvent>();
        foreach (SourceEvent e in events)
        {
            if (e.IsSpeech && e.SourceIndex is int si)
            {
                eventBySource[si] = e;
            }
        }
        foreach (Dictionary<string, object?> issue in issues)
        {
            List<SourceEvent> rows = Indices(issue).Where(eventBySource.ContainsKey).Select(i => eventBySource[i]).ToList();
            issue["event_ids"] = rows.Select(r => (object?)r.EventId).ToList();
            issue["coordinate_space"] = "source";
            if (rows.Count > 0)
            {
                issue["interval"] = new List<object?> { Py.Round(rows.Min(r => r.Start), 3), Py.Round(rows.Max(r => r.End), 3) };
            }
        }
        return new Dictionary<string, object?>
        {
            ["score"] = Py.Round(Py.Max(0.0, Py.Min(100.0, score)), 3),
            ["passed"] = passed,
            ["selected_sentences"] = (long)picked.Count,
            ["selected_seconds"] = Py.Round(keptSeconds, 3),
            ["average_sentence_score"] = Py.Round(averageScore, 4),
            ["sentence_scores_source"] = useLocalScores ? "local" : "api_neutral",
            ["stage_score"] = Py.Round(stageScore, 4),
            ["chapter_score"] = Py.Round(chapterScore, 4),
            ["story_score"] = Py.Round(storyScore, 4),
            ["continuity_score"] = Py.Round(continuityScore, 4),
            ["unique_score"] = Py.Round(uniqueScore, 4),
            ["relevance_score"] = Py.Round(relevanceScore, 4),
            ["budget_score"] = Py.Round(budgetScore, 4),
            ["issue_penalty"] = Py.Round(issuePenalty, 3),
            ["stages"] = stageRows,
            ["chapters"] = chapters,
            ["issues"] = issues.Select(x => (object?)x).ToList(),
            ["level"] = level,
            ["timeline_schema"] = SourceTimeline.Schema,
            ["source_timeline_revision"] = SourceTimeline.Revision(events),
            ["timeline_monotonic"] = monotonic,
            ["selected_event_ids"] = picked.Where(eventBySource.ContainsKey).Select(i => (object?)eventBySource[i].EventId).ToList(),
        };
    }

    /// <summary>_add_context: keep the neighbours of a sentence that are not across a long pause.</summary>
    public static void AddContext(List<bool> mask, int index, List<Sentence> segs, int before = 1, int after = 1)
    {
        int lo = Math.Max(0, index - before), hi = Math.Min(mask.Count, index + after + 1);
        for (int i = lo; i < hi; i++)
        {
            if (i < index && segs[i + 1].Start - segs[i].End > ContextMaxGap)
            {
                continue;
            }
            if (i > index && segs[i].Start - segs[i - 1].End > ContextMaxGap)
            {
                continue;
            }
            mask[i] = true;
        }
    }

    /// <summary>_protected_indices: the first kept hook/goal/result/closing, the last kept result, and the kept story chain.</summary>
    public static HashSet<int> ProtectedIndices(List<string> labels, IReadOnlyList<bool> mask, IEnumerable<int>? storyIndices = null)
    {
        var protectedSet = new HashSet<int>();
        foreach (string kind in new[] { "hook", "goal", "result", "closing" })
        {
            List<int> selected = Enumerable.Range(0, labels.Count).Where(i => labels[i] == kind && mask[i]).ToList();
            if (selected.Count > 0)
            {
                protectedSet.Add(selected[0]);
            }
            if (kind == "result" && selected.Count > 1)
            {
                protectedSet.Add(selected.Max());
            }
        }
        foreach (int i in storyIndices ?? [])
        {
            if (i >= 0 && i < mask.Count && mask[i])
            {
                protectedSet.Add(i);
            }
        }
        return protectedSet;
    }

    private static int MaxBy(IEnumerable<int> items, Func<int, double> key)
    {
        int? best = null;
        double bestKey = 0;
        foreach (int i in items)
        {
            double k = key(i);
            if (best is null || k > bestKey)
            {
                best = i;
                bestKey = k;
            }
        }
        return best!.Value;
    }

    private static int MinBy(IEnumerable<int> items, Func<int, double> key)
    {
        int? best = null;
        double bestKey = 0;
        foreach (int i in items)
        {
            double k = key(i);
            if (best is null || k < bestKey)
            {
                best = i;
                bestKey = k;
            }
        }
        return best!.Value;
    }

    /// <summary>The changes a rework round made: sentences added and dropped, and why.</summary>
    public static Dictionary<string, object?> Changes(IEnumerable<int> added, IEnumerable<int> dropped, IEnumerable<string> reasons) => new()
    {
        ["added"] = added.Distinct().Order().Select(i => (object?)(long)i).ToList(),
        ["dropped"] = dropped.Distinct().Order().Select(i => (object?)(long)i).ToList(),
        ["reasons"] = reasons.Distinct().Order(StringComparer.Ordinal).Select(r => (object?)r).ToList(),
    };

    private static Dictionary<string, object?> ApplyFeedback(Dictionary<string, object?> data, List<bool> mask, Dictionary<string, object?> report,
        List<double> scores, double targetSeconds, string level, bool apiEnabled)
    {
        List<Sentence> segs = StoryStages.Sentences(data);
        List<string> labels = ClassifyStages(data);
        Policy policy = LevelPolicy[level];
        SortedSet<int> storyIndices = StoryStages.StoryChain(data, level, apiEnabled);
        var added = new List<int>();
        var dropped = new List<int>();
        var reasons = new List<string>();
        foreach (Dictionary<string, object?> issue in Issues(report))
        {
            List<int> indices = Indices(issue).Where(i => i >= 0 && i < mask.Count).ToList();
            string action = Str(issue, "action");
            if (action == "add_stage" && indices.Count > 0)
            {
                int best = MaxBy(indices, i => scores[i] + (labels[i] is "goal" or "result" or "closing" ? 0.16 : 0.0));
                int before = labels[best] is "goal" or "explain" or "result" ? 1 : 0;
                int after = labels[best] is "goal" or "result" ? 1 : 0;
                var old = mask.ToList();
                AddContext(mask, best, segs, before, after);
                added.AddRange(Enumerable.Range(0, mask.Count).Where(i => mask[i] && !old[i]));
                reasons.Add("补回" + labels[best]);
            }
            else if (action == "add_chapter" && indices.Count > 0)
            {
                int best = MaxBy(indices, i => scores[i] + (labels[i] is "goal" or "result" or "explain" ? 0.18 : 0.0));
                var old = mask.ToList();
                AddContext(mask, best, segs, 1, 1);
                added.AddRange(Enumerable.Range(0, mask.Count).Where(i => mask[i] && !old[i]));
                reasons.Add("补回章节关键节点");
            }
            else if (action == "add_story_chain" && indices.Count > 0)
            {
                foreach (int i in indices)
                {
                    if (!mask[i])
                    {
                        mask[i] = true;
                        added.Add(i);
                    }
                }
                reasons.Add("补回章节目标/过程/结果/过渡");
            }
            else if (action is "add_previous" or "add_next" && indices.Count > 0)
            {
                int candidate = action == "add_previous" ? indices[0] : indices[^1];
                if (!mask[candidate])
                {
                    mask[candidate] = true;
                    added.Add(candidate);
                    reasons.Add("修复刀口断句");
                }
            }
        }

        HashSet<int> protectedSet = ProtectedIndices(labels, mask, storyIndices);
        foreach (Dictionary<string, object?> issue in Issues(report))
        {
            if (Str(issue, "action") != "drop")
            {
                continue;
            }
            foreach (int i in Indices(issue))
            {
                if (i >= 0 && i < mask.Count && !protectedSet.Contains(i) && mask[i])
                {
                    mask[i] = false;
                    dropped.Add(i);
                    reasons.Add("移除" + Str(issue, "type"));
                }
            }
        }

        if (!apiEnabled && targetSeconds != 0 && targetSeconds > 0)
        {
            List<Chapter> chapters = ChapterRanges(data);
            double Kept() => Py.Sum(SpansFromMask(data, mask).Select(s => s.End - s.Start));
            int guard = 0;
            double softLimit = targetSeconds * (1.0 + policy.Overflow);
            while (Kept() > softLimit && guard < mask.Count)
            {
                protectedSet = ProtectedIndices(labels, mask, storyIndices);
                foreach (Chapter chapter in chapters)
                {
                    if (level == "heavy" && StoryStages.StoryOptional(chapter.Advice))
                    {
                        continue;
                    }
                    List<int> selected = IndicesInRange(segs, chapter.Start, chapter.End).Where(i => mask[i]).ToList();
                    if (selected.Count == 1)
                    {
                        protectedSet.Add(selected[0]);
                    }
                }
                List<int> removable = Enumerable.Range(0, mask.Count)
                    .Where(i => mask[i] && !protectedSet.Contains(i) && labels[i] is not ("goal" or "result" or "closing")).ToList();
                if (removable.Count == 0)
                {
                    break;
                }
                int drop = MinBy(removable, i => scores[i] + (labels[i] == "explain" ? 0.12 : 0.0));
                mask[drop] = false;
                dropped.Add(drop);
                reasons.Add("预算内替换低价值句");
                guard++;
            }
        }
        return Changes(added, dropped, reasons);
    }

    /// <summary>_has_actionable_issues: a critical or major issue with an add or drop instruction remains.</summary>
    public static bool HasActionableIssues(Dictionary<string, object?>? report) =>
        Issues(report).Any(issue => Str(issue, "severity") is "critical" or "major" && Actionable.Contains(Str(issue, "action")));

    private static int Count(Dictionary<string, object?> report, Func<Dictionary<string, object?>, bool> predicate) => Issues(report).Count(predicate);

    /// <summary>rebuild: apply the review's feedback round by round, keeping only rounds that improve the review.</summary>
    public static (List<Interval> Spans, Dictionary<string, object?> Result) Rebuild(Dictionary<string, object?> data, IReadOnlyList<Interval> spans,
        bool apiEnabled, IReadOnlyList<double>? sentenceScores = null, double? targetSeconds = null, int maxRounds = 2, string? level = "medium")
    {
        level = Level(level);
        Policy policy = LevelPolicy[level];
        List<double> scores = ScoresOf(data, apiEnabled, sentenceScores);
        double target = targetSeconds ?? Py.Sum(spans.Select(s => s.End - s.Start));
        List<Interval> currentSpans = spans.ToList();
        Dictionary<string, object?> currentReport = Review(data, currentSpans, apiEnabled, scores, target, level);
        var history = new List<object?>
        {
            new Dictionary<string, object?>
            {
                ["round"] = 0L, ["accepted"] = true, ["report"] = currentReport, ["changes"] = Changes([], [], []),
            },
        };
        bool Serious(Dictionary<string, object?> x) => Str(x, "severity") is "critical" or "major" && Actionable.Contains(Str(x, "action"));
        for (int round = 1; round <= Math.Max(0, maxRounds); round++)
        {
            if (currentReport["passed"] is true && !HasActionableIssues(currentReport))
            {
                break;
            }
            List<bool> mask = MaskFromSpans(data, currentSpans);
            Dictionary<string, object?> changes = ApplyFeedback(data, mask, currentReport, scores, target, level, apiEnabled);
            if (PyObj.Items(changes["added"]).Count == 0 && PyObj.Items(changes["dropped"]).Count == 0)
            {
                break;
            }
            List<Interval> candidateSpans = SpansFromMask(data, mask);
            Dictionary<string, object?> candidate = Review(data, candidateSpans, apiEnabled, scores, target, level);
            int oldCritical = Count(currentReport, x => Str(x, "severity") == "critical");
            int newCritical = Count(candidate, x => Str(x, "severity") == "critical");
            int oldSerious = Count(currentReport, Serious);
            int newSerious = Count(candidate, Serious);
            bool durationOk = target == 0 || target <= 0 || Num(candidate, "selected_seconds") <= (target * (1.0 + policy.Overflow)) + 0.5;
            if (!durationOk)
            {
                List<bool> candidateMask = MaskFromSpans(data, candidateSpans);
                List<string> labels = ClassifyStages(data);
                SortedSet<int> protectedSet = StoryStages.StoryChain(data, level, apiEnabled);
                foreach (int i in Enumerable.Range(0, labels.Count).Where(i => labels[i] is "hook" or "goal" or "result" or "closing"))
                {
                    protectedSet.Add(i);
                }
                durationOk = !Enumerable.Range(0, candidateMask.Count).Any(i => candidateMask[i] && !protectedSet.Contains(i));
            }
            double cs(string key) => Num(candidate, key);
            double ps(string key) => Num(currentReport, key);
            bool structuralRescue = newCritical < oldCritical && cs("story_score") > ps("story_score") + 0.10
                                    && cs("continuity_score") >= 0.80 && cs("relevance_score") >= ps("relevance_score") - 0.20;
            bool continuityOk = cs("continuity_score") >= ps("continuity_score") - 0.01
                                || (cs("story_score") > ps("story_score") + 0.10 && cs("continuity_score") >= 0.90)
                                || structuralRescue;
            bool relevanceOk = cs("relevance_score") >= ps("relevance_score") - 0.01 || structuralRescue;
            bool accepted = (cs("score") > ps("score") + 0.05 || newCritical < oldCritical || newSerious < oldSerious)
                            && cs("story_score") >= ps("story_score") && cs("chapter_score") >= ps("chapter_score")
                            && continuityOk && relevanceOk && durationOk;
            history.Add(new Dictionary<string, object?>
            {
                ["round"] = (long)round, ["accepted"] = accepted, ["report"] = candidate, ["changes"] = changes,
            });
            if (!accepted)
            {
                break;
            }
            (currentSpans, currentReport) = (candidateSpans, candidate);
        }
        var first = (Dictionary<string, object?>)((Dictionary<string, object?>)history[0]!)["report"]!;
        return (currentSpans, new Dictionary<string, object?>
        {
            ["initial"] = first,
            ["final"] = currentReport,
            ["history"] = history,
            ["improved"] = Num(currentReport, "score") > Num(first, "score") + 0.05,
            ["target_seconds"] = Py.Round(target, 3),
            ["level"] = level,
        });
    }

    /// <summary>target_for_level: the soft duration the director reviews against (0 for light).</summary>
    public static double TargetForLevel(Dictionary<string, object?> data, string? level = "medium")
    {
        level = Level(level);
        if (level == "light")
        {
            return 0.0;
        }
        double spoken = Py.Sum(StoryStages.Sentences(data).Select(s => s.End - s.Start));
        double suggested = StoryStages.SuggestBudget(data, level);
        return level == "heavy"
            ? Py.Min(Py.Min(suggested, spoken * 0.55), 11.0 * 60.0)
            : Py.Min(Py.Min(suggested, spoken * 0.80), 15.5 * 60.0);
    }

    /// <summary>review_and_rebuild: review the whole cut; light only records, medium and heavy rebuild from the feedback.</summary>
    public static (List<Interval> Spans, Dictionary<string, object?> Result) ReviewAndRebuild(Dictionary<string, object?> data,
        IReadOnlyList<Interval> spans, bool apiEnabled, string? level = "medium", double? targetSeconds = null, int maxRounds = 2,
        Action<string>? log = null)
    {
        level = Level(level);
        double target = targetSeconds ?? TargetForLevel(data, level);
        Dictionary<string, object?> initial = Review(data, spans, apiEnabled, null, target, level);
        log?.Invoke($"导演审片：{(initial["passed"] is true ? "通过" : "需修复")} {Py.FormatFixed(Num(initial, "score"), 1)} 分，"
                    + $"剧情链 {Py.FormatFixed(Num(initial, "story_score") * 100, 0)}%，章节 {Py.FormatFixed(Num(initial, "chapter_score") * 100, 0)}%，"
                    + $"连贯 {Py.FormatFixed(Num(initial, "continuity_score") * 100, 0)}%");
        if (level == "light" || (initial["passed"] is true && !HasActionableIssues(initial)))
        {
            return (spans.ToList(), new Dictionary<string, object?>
            {
                ["initial"] = initial, ["final"] = initial, ["history"] = new List<object?>(),
                ["improved"] = false, ["target_seconds"] = target, ["level"] = level,
            });
        }
        var (rebuilt, result) = Rebuild(data, spans, apiEnabled, null, target, maxRounds, level);
        var final = (Dictionary<string, object?>)result["final"]!;
        int accepted = PyObj.Items(result["history"]).Skip(1).Count(row => row is Dictionary<string, object?> r && r["accepted"] is true);
        log?.Invoke($"导演重建：接受 {accepted} 轮，{Py.FormatFixed(Num(initial, "score"), 1)} → {Py.FormatFixed(Num(final, "score"), 1)} 分，"
                    + $"剧情链 {Py.FormatFixed(Num(final, "story_score") * 100, 0)}%，成片 {Py.FormatFixed(Num(final, "selected_seconds") / 60.0, 1)} 分钟");
        return (rebuilt, result);
    }
}
