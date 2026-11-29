namespace SmartCut.Core.Analysis;

/// <summary>
/// Per-sentence numbers the index stores for the editors: completeness.py's "has this
/// sentence finished?" score, and index.seg_feature_rows' [picture change, loudness].
/// </summary>
public static class SegmentFeatures
{
    private const string EndPunct = "。！？…!?";
    private const string MidPunct = "，、；：,;:";
    private const string TailOk = "了吧呢啊嘛呀哦哈啦的";

    private static readonly string[] TailBad =
        ["然后", "就是", "那个", "这个", "因为", "所以", "但是", "而且", "的话", "如果", "虽然", "或者说", "比如说", "等于", "也就是"];

    private static readonly string[] HeadBad = ["然后", "就是", "而且", "所以", "但是", "因为", "接着", "之后", "还有", "另外", "对", "嗯", "那"];

    /// <summary>
    /// completeness.score_sentence (0–1): end punctuation, a closing particle, a dangling
    /// connective at the end, a connective opening the next sentence, and very short sentences.
    /// </summary>
    public static double ScoreSentence(string? text, string? next = "")
    {
        string t = Py.Strip(text ?? "");
        if (t.Length == 0)
        {
            return 0.0;
        }
        double s = 0.35;
        string core = TrimEndAny(t, EndPunct + MidPunct + "」』”’");
        string last = PyText.Last(t);
        if (EndPunct.Contains(last, StringComparison.Ordinal) && last.Length > 0)
        {
            s += 0.40;
        }
        else if (MidPunct.Contains(last, StringComparison.Ordinal) && last.Length > 0)
        {
            s += 0.05;
        }
        else
        {
            s += 0.15;
        }
        if (core.Length > 0 && TailOk.Contains(PyText.Last(core), StringComparison.Ordinal))
        {
            s += 0.12;
        }
        foreach (string w in TailBad)
        {
            if (core.EndsWith(w, StringComparison.Ordinal))
            {
                s -= 0.30;
                break;
            }
        }
        string following = Py.Strip(next ?? "");
        foreach (string w in HeadBad)
        {
            if (following.StartsWith(w, StringComparison.Ordinal))
            {
                s -= 0.18;
                break;
            }
        }
        if (PyText.Length(core) <= 4)
        {
            s -= 0.10;
        }
        return Py.Max(0.0, Py.Min(1.0, s));
    }

    /// <summary>completeness.compute: every sentence's score (rounded to 0.01) and whether it falls below 0.45.</summary>
    public static (List<double> Scores, List<bool> Flags) Completeness(IReadOnlyList<string> texts, double threshold = 0.45)
    {
        var scores = new List<double>(texts.Count);
        for (int i = 0; i < texts.Count; i++)
        {
            scores.Add(Py.Round(ScoreSentence(texts[i], i + 1 < texts.Count ? texts[i + 1] : ""), 2));
        }
        return (scores, scores.Select(x => x < threshold).ToList());
    }

    /// <summary>
    /// seg_feature_rows: for each sentence, the mean picture change and the loudest second
    /// (dB) over the samples it covers, as [round(change, 3), round(level, 1)].
    /// </summary>
    public static List<List<double>> FeatureRows(IReadOnlyList<(double Start, double End)> segments, IReadOnlyList<double>? diffs,
        IReadOnlyList<double>? audio, double duration)
    {
        var rows = new List<List<double>>();
        if (segments.Count == 0)
        {
            return rows;
        }
        double dur = duration != 0 ? duration : 1.0; // float(duration or 1.0) or 1.0
        double hopD = diffs is { Count: > 0 } ? dur / Math.Max(1, diffs.Count) : 0.0;
        double hopA = audio is { Count: > 0 } ? dur / Math.Max(1, audio.Count) : 0.0;
        foreach ((double a, double b) in segments)
        {
            double m = 0.0;
            if (diffs is { Count: > 0 } && hopD > 0)
            {
                int i0 = Math.Max(0, (int)(a / hopD));
                int i1 = Math.Min(diffs.Count, Math.Max(i0 + 1, (int)(b / hopD) + 1));
                List<double> values = i0 < i1 ? diffs.Skip(i0).Take(i1 - i0).ToList() : [];
                m = values.Count > 0 ? Py.Sum(values) / values.Count : 0.0;
            }
            double level = -60.0;
            if (audio is { Count: > 0 } && hopA > 0)
            {
                int j0 = Math.Max(0, (int)(a / hopA));
                int j1 = Math.Min(audio.Count, Math.Max(j0 + 1, (int)(b / hopA) + 1));
                List<double> values = j0 < j1 ? audio.Skip(j0).Take(j1 - j0).ToList() : [];
                if (values.Count > 0)
                {
                    level = values[0];
                    foreach (double v in values.Skip(1))
                    {
                        if (v > level)
                        {
                            level = v;
                        }
                    }
                }
            }
            rows.Add([Py.Round(m, 3), Py.Round(level, 1)]);
        }
        return rows;
    }

    private static string TrimEndAny(string text, string chars)
    {
        int end = text.Length;
        while (end > 0)
        {
            int start = end;
            if (char.IsLowSurrogate(text[end - 1]) && end >= 2 && char.IsHighSurrogate(text[end - 2]))
            {
                start = end - 2;
            }
            else
            {
                start = end - 1;
            }
            if (!chars.Contains(text[start..end], StringComparison.Ordinal))
            {
                break;
            }
            end = start;
        }
        return text[..end];
    }
}
