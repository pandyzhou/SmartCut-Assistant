using System.Text;

namespace SmartCut.Core.Render;

/// <summary>
/// One seam between kept pieces i and i+1, as autocut.judge_transitions records it: the frame
/// times either side, the source gap, and the transition it chose with the reason.
/// </summary>
public sealed class Seam
{
    public int Index { get; init; }

    /// <summary>The outgoing frame time: 0.10 s before the end of piece i.</summary>
    public double Ta { get; init; }

    /// <summary>The incoming frame time: 0.10 s after the start of piece i+1.</summary>
    public double Tb { get; init; }

    public double Gap { get; init; }

    /// <summary>"cut", "vfade" or "crossfade".</summary>
    public string Kind { get; set; } = "cut";

    public string Why { get; set; } = "";
    public double Hist { get; init; }
    public double ShotGap { get; init; }
    public bool VisualOk { get; init; }
    public bool AudioOk { get; init; }
    public bool DirectorDirected { get; set; }
    public object? DirectorOperation { get; set; }

    /// <summary>The seam dict (without frame_cache_evidence, which only says where the frames came from).</summary>
    public Dictionary<string, object?> ToPython()
    {
        var row = new Dictionary<string, object?>
        {
            ["i"] = (long)Index,
            ["ta"] = Ta,
            ["tb"] = Tb,
            ["gap"] = Gap,
            ["kind"] = Kind,
            ["why"] = Why,
            ["hist"] = Hist,
            ["shot_gap"] = ShotGap,
            ["visual_ok"] = VisualOk,
            ["audio_ok"] = AudioOk,
        };
        if (DirectorDirected)
        {
            row["director_directed"] = true;
            row["director_operation"] = DirectorOperation;
        }
        return row;
    }
}

/// <summary>
/// The transition role: autocut.judge_transitions (hard cut, short video fade or crossfade per
/// seam, from the picture change, the shot cuts of the source and speech nearby) and the rest of
/// autopilot's transition stage (the director's directives and the word guard that turns a
/// short fade back into a cut when it would swallow a word).
/// </summary>
public static class Transitions
{
    /// <summary>float(conf.get(key, fallback)).</summary>
    public static double Number(IReadOnlyDictionary<string, object?> conf, string key, double fallback) =>
        conf.TryGetValue(key, out object? value) ? PyObj.Float(value) ?? fallback : fallback;

    /// <summary>float(conf.get(key, fallback) or orElse).</summary>
    public static double NumberOr(IReadOnlyDictionary<string, object?> conf, string key, double fallback, double orElse)
    {
        object? value = conf.TryGetValue(key, out object? found) ? found : fallback;
        return PyObj.Truthy(value) ? PyObj.Float(value) ?? orElse : orElse;
    }

    /// <summary>The frame times judge_transitions asks for: each seam's outgoing and incoming time.</summary>
    public static List<(int Index, double Ta, double Tb, double Gap)> SeamTimes(IReadOnlyList<Interval> spans)
    {
        var seams = new List<(int, double, double, double)>();
        for (int i = 0; i + 1 < spans.Count; i++)
        {
            double aEnd = spans[i].End, bStart = spans[i + 1].Start;
            seams.Add((i, Py.Max(0.0, aEnd - 0.10), bStart + 0.10, Py.Max(0.0, bStart - aEnd)));
        }
        return seams;
    }

    /// <summary>seam_shot_gap: how far t is from the nearest shot cut (cuts sorted); 9.9 when there are none.</summary>
    public static double SeamShotGap(IReadOnlyList<double> cuts, double t)
    {
        if (cuts.Count == 0)
        {
            return 9.9;
        }
        int lo = 0, hi = cuts.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (cuts[mid] < t)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        double best = double.NaN;
        if (lo > 0)
        {
            best = Math.Abs(cuts[lo - 1] - t);
        }
        if (lo < cuts.Count)
        {
            double after = Math.Abs(cuts[lo] - t);
            best = double.IsNaN(best) || after < best ? after : best;
        }
        return best;
    }

    /// <summary>_voice_near: whether a speech run reaches within margin seconds of t.</summary>
    public static bool VoiceNear(IReadOnlyList<Interval> runs, double t, double margin = 1.0) =>
        runs.Any(run => run.End >= t - margin && run.Start <= t + margin);

    /// <summary>
    /// judge_transitions. <paramref name="frames"/> maps each asked time to its picture (null
    /// when it could not be read), <paramref name="shotCuts"/> are the source's shot cuts in
    /// order, <paramref name="runs"/> the index's speech runs and <paramref name="transition"/>
    /// conf["transition"].
    /// </summary>
    public static List<Seam> Judge(
        IReadOnlyList<Interval> spans,
        Func<IReadOnlyList<double>, IReadOnlyDictionary<double, BgrFrame?>> frames,
        IReadOnlyList<double> shotCuts,
        IReadOnlyList<Interval> runs,
        IReadOnlyDictionary<string, object?> transition)
    {
        var times = SeamTimes(spans);
        var result = new List<Seam>();
        if (times.Count == 0)
        {
            return result;
        }
        IReadOnlyDictionary<double, BgrFrame?> pictures = frames(times.Select(s => s.Ta).Concat(times.Select(s => s.Tb)).Distinct().Order().ToList());
        double audioGapMax = PyObj.Float(transition["audio_gap_max"]) ?? throw new InvalidDataException("transition.audio_gap_max 不是数字");
        double corrThreshold = Number(transition, "corr_threshold", 0.55);
        double voiceMargin = Number(transition, "voice_margin", 1.0);
        double vfadeMinHist = Number(transition, "vfade_min_hist", 0.55);
        // t.get("visual_only", "cut") == "cut": only the string itself counts.
        bool visualOnlyCut = (transition.TryGetValue("visual_only", out object? visualOnly) ? visualOnly : "cut") is "cut";
        foreach (var (index, ta, tb, gap) in times)
        {
            double d = FrameHistograms.Distance(pictures.GetValueOrDefault(ta), pictures.GetValueOrDefault(tb));
            bool audioOk = gap <= audioGapMax;
            bool visualOk = gap < 0.6 || d < corrThreshold;
            bool nearVoice = VoiceNear(runs, ta, voiceMargin) || VoiceNear(runs, tb, voiceMargin);
            double shotGap = SeamShotGap(shotCuts, (ta + tb) / 2.0);
            string kind, why;
            if (shotGap <= 0.30)
            {
                (kind, why) = ("cut", $"落在原片镜头切换点（±{Py.FormatFixed(shotGap, 2)}s），自然硬切");
            }
            else if (nearVoice && d >= vfadeMinHist)
            {
                (kind, why) = ("vfade", $"画面跳变（差异 {Py.FormatFixed(d, 2)}）+ 有台词 → 短叠化，人声不叠");
            }
            else if (nearVoice)
            {
                (kind, why) = ("cut", "接缝附近有台词且画面接近，硬切");
            }
            else if (visualOk && audioOk)
            {
                (kind, why) = ("cut", "画面连贯 + 声音连贯");
            }
            else if (visualOk)
            {
                (kind, why) = visualOnlyCut
                    ? ("cut", $"画面连贯（声音断开 {Py.FormatFixed(gap, 1)}s，叠化救不了，仍硬切）")
                    : ("crossfade", "画面连贯但声音断开");
            }
            else
            {
                (kind, why) = ("crossfade", $"画面跳变（差异 {Py.FormatFixed(d, 2)}）+ 无人声");
            }
            result.Add(new Seam
            {
                Index = index,
                Ta = ta,
                Tb = tb,
                Gap = gap,
                Kind = kind,
                Why = why,
                Hist = Py.Round(d, 3),
                ShotGap = Py.Round(shotGap, 2),
                VisualOk = visualOk,
                AudioOk = audioOk,
            });
        }
        return result;
    }

    /// <summary>
    /// The rest of the transition stage, in place: each director directive marks the first seam
    /// within half a second of its interval, then every short fade whose fade would overlap a
    /// word by more than 25 ms becomes a hard cut. Returns how many seams of each kind there are
    /// (in first-seen order) and logs as the stage does.
    /// </summary>
    public static List<KeyValuePair<string, long>> Direct(
        List<Seam> seams,
        IReadOnlyList<Interval> spans,
        IEnumerable<object?> directives,
        IReadOnlyList<Interval> words,
        IReadOnlyDictionary<string, object?> transition,
        Action<string> log)
    {
        int directed = 0;
        foreach (object? item in directives)
        {
            if (item is not Dictionary<string, object?> directive)
            {
                continue;
            }
            var values = new List<double>();
            foreach (object? value in PyObj.Items(directive.GetValueOrDefault("interval")))
            {
                if (value is long or int or double or bool)
                {
                    values.Add(PyObj.Float(value)!.Value);
                }
            }
            if (values.Count == 0)
            {
                continue;
            }
            double left = values.Min(), right = values.Max();
            foreach (Seam seam in seams)
            {
                if (seam.Tb < left - 0.5 || seam.Ta > right + 0.5)
                {
                    continue;
                }
                seam.DirectorDirected = true;
                seam.DirectorOperation = directive.GetValueOrDefault("operation");
                seam.Why = "导演标记画面跳变；" + (seam.Why.Length > 0 ? seam.Why : "已选择安全转场");
                directed++;
                break;
            }
        }

        double vfadeWant = NumberOr(transition, "vfade", 0.22, 0.22);
        int degraded = 0;
        for (int position = 0; position < seams.Count; position++)
        {
            Seam seam = seams[position];
            if (seam.Kind != "vfade" || position + 1 >= spans.Count)
            {
                continue;
            }
            Interval previous = spans[position], next = spans[position + 1];
            double fade = Py.Min(Py.Min(vfadeWant, (previous.End - previous.Start) * 0.5), (next.End - next.Start) * 0.5);
            if (fade <= 0.05)
            {
                continue;
            }
            double eatenStart = next.Start, eatenEnd = next.Start + fade;
            if (words.Any(word => Py.Min(eatenEnd, word.End) - Py.Max(eatenStart, word.Start) > 0.025))
            {
                seam.Kind = "cut";
                seam.Why = "字边界保护：短叠化会吃掉这个字，改硬切";
                degraded++;
            }
        }
        if (degraded > 0)
        {
            log($"   字边界保护：{degraded} 处短叠化会吃掉字，已改硬切");
        }
        List<KeyValuePair<string, long>> kinds = Counts(seams);
        log("⑥ 转场：" + KindsRepr(kinds));
        if (directed > 0)
        {
            log($"   导演执导：{directed} 个画面跳变点已交给转场岗位处理");
        }
        return kinds;
    }

    /// <summary>How many seams of each kind, in the order the kinds first appear (the stage's kinds dict).</summary>
    public static List<KeyValuePair<string, long>> Counts(IEnumerable<Seam> seams)
    {
        var kinds = new List<KeyValuePair<string, long>>();
        foreach (Seam seam in seams)
        {
            int at = kinds.FindIndex(pair => pair.Key == seam.Kind);
            if (at < 0)
            {
                kinds.Add(new KeyValuePair<string, long>(seam.Kind, 1));
            }
            else
            {
                kinds[at] = new KeyValuePair<string, long>(seam.Kind, kinds[at].Value + 1);
            }
        }
        return kinds;
    }

    /// <summary>The counts as Python prints the dict: {'cut': 3, 'vfade': 1}.</summary>
    public static string KindsRepr(IEnumerable<KeyValuePair<string, long>> kinds)
    {
        var text = new StringBuilder("{");
        bool first = true;
        foreach (var (kind, count) in kinds)
        {
            text.Append(first ? "" : ", ").Append('\'').Append(kind).Append("': ").Append(count);
            first = false;
        }
        return text.Append('}').ToString();
    }
}
