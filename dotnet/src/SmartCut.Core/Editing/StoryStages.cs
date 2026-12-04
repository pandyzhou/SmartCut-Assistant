using System.Text;

namespace SmartCut.Core.Editing;

/// <summary>A sentence of the index: its source times and text (data["segments"] rows).</summary>
public sealed record Sentence(double Start, double End, string Text);

/// <summary>
/// The story structure rules the director builds on: stage.label_sentences (hook, goal,
/// result, tease by position and keywords), genre's soft budget and chapter story chain
/// (story_spine_indices), and autocut's sentence scores (model scores, else the fallback).
/// </summary>
public static class StoryStages
{
    public static readonly string[] Greet = ["哈喽", "大家好", "兄弟们", "这里是", "欢迎", "各位"];
    public static readonly string[] GoalWords = ["今天", "这一集", "这集", "本期", "目标", "打算", "准备", "要去做",
        "我们要", "上第", "第三章", "第四章", "接下来要做"];
    public static readonly string[] ResultWords = ["做出来", "做完了", "完成", "成功", "搞定", "拿到了", "装上了",
        "启动了", "可以用", "就行了", "好了", "成了", "通了", "出来了", "能做了", "搞定了", "凑齐"];
    public static readonly string[] TeaseWords = ["下期", "下一期", "明天", "后面", "接下来我们", "下次", "再说",
        "先这样", "拜拜", "再见"];
    private static readonly string[] Exclam = ["哇", "我靠", "卧槽", "牛", "帅", "nb", "草"];

    private static readonly string[] ProcessWords = ["先", "然后", "接着", "再", "开始", "需要", "找到", "拿到",
        "放上", "装上", "安装", "连接", "合成", "制作", "建造", "搭建", "测试", "调整", "升级", "进入", "前往", "解决", "操作", "尝试",
        "打掉", "打开", "关闭", "准备好"];
    private static readonly string[] TransitionWords = ["接下来", "然后我们", "下一步", "下一个", "回去", "继续",
        "转到", "进入下一", "换到"];
    public static readonly string[] RetakeWords = ["重来", "再来一次", "重新来", "刚才不算", "说错了", "不对不对",
        "录错", "白录", "重新说", "从头来"];
    private static readonly string[] FillerWords = ["嗯", "啊", "呃", "那个", "这个", "就是", "然后", "对吧", "你知道",
        "怎么说", "就是说", "反正"];

    /// <summary>data["segments"] as sentences: rows of at least three items, times as float(), text as str().</summary>
    public static List<Sentence> Sentences(Dictionary<string, object?> data)
    {
        var rows = new List<Sentence>();
        foreach (object? item in PyObj.Items(data.GetValueOrDefault("segments")))
        {
            if (item is List<object?> { Count: >= 3 } row)
            {
                // Every reader goes through str(text or ""), so a missing text is empty.
                rows.Add(new Sentence(PyObj.Float(row[0]) ?? 0.0, PyObj.Float(row[1]) ?? 0.0, PyObj.Truthy(row[2]) ? PyObj.Str(row[2]) : ""));
            }
        }
        return rows;
    }

    /// <summary>The raw text value of segment i, for str(s[2] or "").</summary>
    private static object? RawText(Dictionary<string, object?> data, int i) =>
        PyObj.Items(data.GetValueOrDefault("segments"))[i] is List<object?> { Count: >= 3 } row ? row[2] : null;

    private static bool AnyIn(string text, IEnumerable<string> words) => words.Any(w => text.Contains(w, StringComparison.Ordinal));

    /// <summary>stage.label_sentences.</summary>
    public static List<string> LabelSentences(Dictionary<string, object?> data)
    {
        IReadOnlyList<object?> segs = PyObj.Items(data.GetValueOrDefault("segments"));
        int n = segs.Count;
        if (n == 0)
        {
            return [];
        }
        double duration = PyObj.Truthy(data.GetValueOrDefault("duration")) ? PyObj.Float(data["duration"]) ?? 0.0 : 0.0;
        var labels = Enumerable.Repeat("progress", n).ToList();
        for (int i = 0; i < n; i++)
        {
            var row = (List<object?>)segs[i]!;
            string t = PyText.Compact(row[2]);
            if (t.Length == 0)
            {
                labels[i] = "other";
                continue;
            }
            double a = PyObj.Float(row[0]) ?? 0.0;
            int length = PyText.Length(t);
            if (a <= 45 && AnyIn(t, Greet))
            {
                labels[i] = "hook";
            }
            else if (a <= 150 && AnyIn(t, GoalWords))
            {
                labels[i] = "goal";
            }
            else if (duration != 0 && a >= duration - 150 && AnyIn(t, TeaseWords))
            {
                labels[i] = "tease";
            }
            else if (AnyIn(t, ResultWords))
            {
                labels[i] = "result";
            }
            else if (length <= 3 && AnyIn(t.ToLowerInvariant(), Exclam))
            {
                labels[i] = "other";
            }
            else if (length <= 2)
            {
                labels[i] = "other";
            }
        }
        return labels;
    }

    private static double Number(object? value, double fallback) => PyObj.Float(value) ?? fallback;

    /// <summary>The script's chapters (data["script"]["sections"]), empty when there is none.</summary>
    public static List<Dictionary<string, object?>> ScriptSections(Dictionary<string, object?> data) =>
        PyObj.Items((data.GetValueOrDefault("script") as Dictionary<string, object?>)?.GetValueOrDefault("sections"))
            .OfType<Dictionary<string, object?>>().ToList();

    /// <summary>genre.suggest_budget for the gameplay profile: a soft target in seconds from the length and the number of chapters.</summary>
    public static double SuggestBudget(Dictionary<string, object?> data, string level = "medium")
    {
        double duration = PyObj.Truthy(data.GetValueOrDefault("duration")) ? Number(data["duration"], 0.0) : 0.0;
        int sections = PyObj.Truthy((data.GetValueOrDefault("script") as Dictionary<string, object?>)?.GetValueOrDefault("sections"))
            ? PyObj.Items(((Dictionary<string, object?>)data["script"]!)["sections"]).Count
            : 0;
        double ratio = 0.42, floorMin = 10.0, capMin = 28.0;
        double bonus = Math.Max(0, sections - 4) * 20.0;
        if (level == "heavy")
        {
            ratio *= 0.64;
            floorMin *= 0.68;
            capMin *= 0.58;
            bonus *= 0.55;
        }
        else if (level == "light")
        {
            ratio = Py.Max(0.72, ratio * 1.65);
            floorMin *= 1.35;
            capMin *= 1.55;
            bonus *= 1.20;
        }
        if (duration <= 0 || ratio <= 0)
        {
            return 15.0 * 60.0;
        }
        double wanted = (duration * ratio) + bonus;
        return Py.Max(floorMin * 60.0, Py.Min(capMin * 60.0, wanted));
    }

    /// <summary>genre._story_optional: the script marks the chapter as safe to drop.</summary>
    public static bool StoryOptional(object? advice)
    {
        string text = (PyObj.Truthy(advice) ? PyObj.Str(advice) : "").ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal);
        return new[] { "可以大幅删减", "可大幅删减", "可以删", "可删", "省略", "略过", "optional", "dropchapter" }
            .Any(w => text.Contains(w, StringComparison.Ordinal));
    }

    /// <summary>genre._story_sections: the script's chapters, else about five-minute stretches.</summary>
    private static List<Dictionary<string, object?>> StorySections(Dictionary<string, object?> data)
    {
        if (PyObj.Truthy((data.GetValueOrDefault("script") as Dictionary<string, object?>)?.GetValueOrDefault("sections")))
        {
            return ScriptSections(data);
        }
        double duration = PyObj.Truthy(data.GetValueOrDefault("duration")) ? Number(data["duration"], 0.0) : 0.0;
        if (duration <= 0)
        {
            return [];
        }
        int n = (int)Math.Max(1, Py.RoundToInteger(duration / 300.0));
        return Enumerable.Range(0, n).Select(k => new Dictionary<string, object?>
        {
            ["start"] = duration * k / n,
            ["end"] = duration * (k + 1) / n,
            ["title"] = $"第{k + 1}段",
        }).ToList();
    }

    /// <summary>autocut.fallback_scores: length, speaking rate, fillers, level and motion, half mixed with the rank.</summary>
    public static List<double> FallbackScores(Dictionary<string, object?> data, bool apiEnabled)
    {
        IReadOnlyList<object?> segs = PyObj.Items(data.GetValueOrDefault("segments"));
        if (apiEnabled)
        {
            return Enumerable.Repeat(0.5, segs.Count).ToList();
        }
        IReadOnlyList<object?> feat = PyObj.Truthy(data.GetValueOrDefault("seg_feat")) ? PyObj.Items(data["seg_feat"]) : [];
        if (segs.Count == 0)
        {
            return [];
        }
        var values = new List<double>();
        for (int i = 0; i < segs.Count; i++)
        {
            var row = (List<object?>)segs[i]!;
            double d = Py.Max(0.3, Number(row[1], 0) - Number(row[0], 0));
            string text = PyObj.Truthy(row[2]) ? PyObj.Str(row[2]) : "";
            int chars = text.Count(c => c is >= '一' and <= '龥' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9');
            double cps = chars / d;
            int filler = FillerWords.Sum(w => CountOccurrences(text, w));
            double level = -26.0, motion = 0.05;
            if (i < feat.Count && feat[i] is List<object?> { Count: >= 2 } f && PyObj.Float(f[0]) is double m && PyObj.Float(f[1]) is double l)
            {
                motion = m;
                level = l;
            }
            double v = 0.0;
            v += 0.30 * (d is >= 2.0 and <= 9.0 ? 1.0 : 0.35);
            v += 0.25 * Py.Max(0.0, 1.0 - (Math.Abs(cps - 4.2) / 3.5));
            v += 0.20 * Py.Max(0.0, 1.0 - (filler / 2.0));
            v += 0.15 * Py.Max(0.0, Py.Min(1.0, (level + 40.0) / 22.0));
            v += 0.10 * Py.Max(0.0, Py.Min(1.0, motion * 2.0));
            if (chars < 3)
            {
                v *= 0.5;
            }
            values.Add(Py.Max(0.0, Py.Min(1.0, v)));
        }
        int n = values.Count;
        if (n > 1)
        {
            var rank = new double[n];
            int position = 0;
            foreach (int i in Enumerable.Range(0, n).OrderBy(i => values[i]))
            {
                rank[i] = position++ / (double)(n - 1);
            }
            values = Enumerable.Range(0, n).Select(i => (0.5 * values[i]) + (0.5 * rank[i])).ToList();
        }
        return values.Select(x => Py.Round(x, 4)).ToList();
    }

    /// <summary>str.count: non-overlapping occurrences.</summary>
    public static int CountOccurrences(string text, string word)
    {
        if (word.Length == 0)
        {
            return PyText.Length(text) + 1;
        }
        int count = 0, at = 0;
        while ((at = text.IndexOf(word, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += word.Length;
        }
        return count;
    }

    /// <summary>autocut.scores_of: model scores when any is positive, else the fallback; neutral 0.5 with an API.</summary>
    public static List<double> ScoresOf(Dictionary<string, object?> data, bool apiEnabled)
    {
        IReadOnlyList<object?> segs = PyObj.Items(data.GetValueOrDefault("segments"));
        if (apiEnabled)
        {
            return Enumerable.Repeat(0.5, segs.Count).ToList();
        }
        IReadOnlyList<object?> scores = PyObj.Truthy(data.GetValueOrDefault("scores")) ? PyObj.Items(data["scores"]) : [];
        if (scores.Count == segs.Count && scores.Any(x => (PyObj.Truthy(x) ? PyObj.Float(x) ?? 0 : 0) > 0))
        {
            return scores.Select(x => PyObj.Float(x) ?? 0.0).ToList();
        }
        return FallbackScores(data, apiEnabled);
    }

    /// <summary>
    /// genre.story_spine_indices (chapter_story_chain_indices): the sentences every chapter's
    /// story needs — opening and local goal, one or two key steps, the result, the hand-over —
    /// plus the whole video's hook, goal, result and tease with their neighbour.
    /// </summary>
    public static SortedSet<int> StoryChain(Dictionary<string, object?> data, string level, bool apiEnabled)
    {
        IReadOnlyList<object?> segs = PyObj.Items(data.GetValueOrDefault("segments"));
        var protectedSet = new SortedSet<int>();
        if (segs.Count == 0)
        {
            return protectedSet;
        }
        List<string> labels = LabelSentences(data);
        List<double> scores = ScoresOf(data, apiEnabled);
        string TextOf(int i) => string.Concat(PyText.SplitWhitespace(PyObj.Truthy(RawText(data, i)) ? PyObj.Str(RawText(data, i)) : ""));
        bool Meaningful(int i) => PyText.Length(TextOf(i)) > 2 && (i >= labels.Count || labels[i] != "other");
        bool Contains(int i, IEnumerable<string> words)
        {
            string text = TextOf(i);
            return text.Length > 0 && AnyIn(text, words);
        }
        bool Retake(int i) => Contains(i, RetakeWords);
        double StartOf(int i) => Number(((List<object?>)segs[i]!)[0], 0.0);

        for (int i = 0; i < labels.Count; i++)
        {
            string label = labels[i];
            if (label is "hook" or "goal" or "result" or "tease")
            {
                protectedSet.Add(i);
                if (label is "hook" or "goal" && i + 1 < segs.Count && Meaningful(i + 1))
                {
                    protectedSet.Add(i + 1);
                }
                else if (label == "tease" && i > 0 && Meaningful(i - 1))
                {
                    protectedSet.Add(i - 1);
                }
            }
        }

        string[] teaseAndTransition = [.. TeaseWords, .. TransitionWords];
        foreach (Dictionary<string, object?> section in StorySections(data))
        {
            if (level == "heavy" && StoryOptional(section.GetValueOrDefault("advice")))
            {
                continue;
            }
            double a = Number(section.GetValueOrDefault("start", 0.0), 0.0);
            double b = Number(section.GetValueOrDefault("end", 0.0), 0.0);
            if (b - a < 2.0)
            {
                continue;
            }
            List<int> idx = Enumerable.Range(0, segs.Count).Where(i => a <= StartOf(i) && StartOf(i) < b && Meaningful(i)).ToList();
            if (idx.Count == 0)
            {
                continue;
            }
            var pos = idx.ToDictionary(i => i, i => Py.Max(0.0, Py.Min(1.0, (StartOf(i) - a) / (b - a))));
            var anchors = new List<int>();
            bool longChapter = b - a >= 90.0 && idx.Count >= 9;
            anchors.Add(idx[0]);
            if (longChapter && idx.Count > 1)
            {
                anchors.Add(idx[1]);
            }
            List<int> localGoals = idx.Where(i => pos[i] <= 0.45 && Contains(i, GoalWords)).ToList();
            if (localGoals.Count > 0)
            {
                anchors.Add(localGoals[0]);
            }
            List<int> process = idx.Where(i => pos[i] >= 0.20 && pos[i] <= 0.78 && !Retake(i)
                                               && !Contains(i, teaseAndTransition)
                                               && (i >= labels.Count || (labels[i] != "result" && labels[i] != "tease"))).ToList();
            if (process.Count > 0)
            {
                List<List<int>> buckets = longChapter && process.Count >= 4
                    ? [process.Where(i => pos[i] < 0.5).ToList(), process.Where(i => pos[i] >= 0.5).ToList()]
                    : [process];
                for (int k = 0; k < buckets.Count; k++)
                {
                    List<int> bucket = buckets[k];
                    if (bucket.Count == 0)
                    {
                        continue;
                    }
                    double target = buckets.Count > 1 ? (k == 0 ? 0.35 : 0.65) : 0.50;
                    int best = bucket[0];
                    (int, double, double) Key(int i) => (Contains(i, ProcessWords) ? 1 : 0, -Math.Abs(pos[i] - target), i < scores.Count ? scores[i] : 0.5);
                    foreach (int i in bucket.Skip(1))
                    {
                        if (Key(i).CompareTo(Key(best)) > 0)
                        {
                            best = i;
                        }
                    }
                    anchors.Add(best);
                }
            }
            List<int> results = idx.Where(i => (i < labels.Count && labels[i] == "result") || Contains(i, ResultWords)).ToList();
            if (results.Count > 0)
            {
                anchors.Add(results[^1]);
            }
            else
            {
                List<int> tail = idx.Where(i => pos[i] >= 0.60 && !Retake(i)).ToList();
                if (tail.Count > 0)
                {
                    int best = tail[0];
                    foreach (int i in tail.Skip(1))
                    {
                        if (Math.Abs(pos[i] - 0.82) < Math.Abs(pos[best] - 0.82))
                        {
                            best = i;
                        }
                    }
                    anchors.Add(best);
                }
            }
            List<int> transitions = idx.Where(i => Contains(i, teaseAndTransition) && !Retake(i)).ToList();
            List<int> cleanTail = idx.Where(i => !Retake(i)).ToList();
            if (transitions.Count > 0)
            {
                anchors.Add(transitions[^1]);
            }
            else if (cleanTail.Count > 0)
            {
                anchors.Add(cleanTail[^1]);
            }
            else
            {
                // Python fails here (clean_tail[-1] of an empty list) and stops the director; C# skips the anchor.
            }
            var order = new Dictionary<int, int>();
            for (int p = 0; p < idx.Count; p++)
            {
                order[idx[p]] = p;
            }
            foreach (int anchor in anchors.Distinct())
            {
                protectedSet.Add(anchor);
                int p = order[anchor];
                if (longChapter && anchor == idx[0] && p + 1 < idx.Count)
                {
                    protectedSet.Add(idx[p + 1]);
                }
                else if (longChapter && p > 0)
                {
                    protectedSet.Add(idx[p - 1]);
                }
            }
        }
        return protectedSet;
    }
}
