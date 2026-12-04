using System.Text.RegularExpressions;
using SmartCut.Core.Analysis;

namespace SmartCut.Core.Editing;

/// <summary>
/// seam_picker: for every gap the cut removes, find a pair of sentence edges near its two
/// ends whose one-sided level, tone (spectral centroid) and level shape match, refined to
/// the nearby energy valley without cutting into a word; a language model then says whether
/// the text still reads across the cut (longchain), and the best-ranked pair wins.
/// </summary>
public static class SeamPicker
{
    public const int SampleRate = 16000;

    private static readonly HashSet<string> FunctionWords =
        ["的", "了", "是", "在", "和", "跟", "与", "就", "都", "也", "还", "又", "把", "被", "给", "对", "从", "到",
         "这", "那", "一", "个", "之", "而", "或", "但", "因", "所", "以"];

    // ------------------------------------------------------------------ measures

    private static double Level(ReadOnlySpan<float> seg)
    {
        var squares = new float[seg.Length];
        for (int i = 0; i < seg.Length; i++)
        {
            squares[i] = seg[i] * seg[i];
        }
        float mean = NumpyMath.PairwiseSum(squares) / seg.Length;
        double rms = MathF.Sqrt(mean);
        return 20 * Math.Log10(Math.Max(rms, 1e-9));
    }

    /// <summary>
    /// audio[i0:i1] with Python's slice rules: a negative bound counts from the end (so a window
    /// ending before 0 s reads almost the whole track, as numpy does), then both are clamped.
    /// </summary>
    public static (int Start, int Length) PySlice(int length, int i0, int i1)
    {
        static int Norm(int index, int length) => Math.Clamp(index < 0 ? index + length : index, 0, length);
        int start = Norm(i0, length), stop = Norm(i1, length);
        return (start, Math.Max(0, stop - start));
    }

    /// <summary>db_at: the level of a window centred on <paramref name="second"/>, −120 when under 64 samples.</summary>
    public static double DbAt(float[] audio, double second, int sr = SampleRate, double win = 0.10)
    {
        var (i0, size) = PySlice(audio.Length, Math.Max(0, (int)((second - (win / 2)) * sr)), Math.Min(audio.Length, (int)((second + (win / 2)) * sr)));
        if (size < 64)
        {
            return -120.0;
        }
        return Level(audio.AsSpan(i0, size));
    }

    private static double Centroid(ReadOnlySpan<float> seg, int sr)
    {
        double[] spec = Spectrum.WindowedMagnitudes(seg);
        double[] freq = Spectrum.RfftFreq(seg.Length, sr);
        var weighted = new double[spec.Length];
        for (int i = 0; i < spec.Length; i++)
        {
            weighted[i] = spec[i] * freq[i];
        }
        double total = NumpyMath.PairwiseSum(spec) + 1e-12;
        return NumpyMath.PairwiseSum(weighted) / total;
    }

    /// <summary>tone_at: the spectral centroid (Hz) of a centred window, 0 under 128 samples.</summary>
    public static double ToneAt(float[] audio, double second, int sr = SampleRate, double win = 0.10)
    {
        var (i0, size) = PySlice(audio.Length, Math.Max(0, (int)((second - (win / 2)) * sr)), Math.Min(audio.Length, (int)((second + (win / 2)) * sr)));
        return size < 128 ? 0.0 : Centroid(audio.AsSpan(i0, size), sr);
    }

    /// <summary>side_audio: the window just before (or just after) the cut point; empty under 64 samples.</summary>
    private static ReadOnlySpan<float> SideAudio(float[] audio, double second, bool before, int sr, double win)
    {
        int half = Math.Max(1, (int)(win * sr));
        int centre = (int)Math.Round(second * sr, MidpointRounding.ToEven);
        int i0, i1;
        if (before)
        {
            i0 = Math.Max(0, centre - half);
            i1 = Math.Min(audio.Length, centre);
        }
        else
        {
            i0 = Math.Max(0, centre);
            i1 = Math.Min(audio.Length, centre + half);
        }
        var (start, size) = PySlice(audio.Length, i0, i1);
        return size < 64 ? [] : audio.AsSpan(start, size);
    }

    public static double SideDb(float[] audio, double second, bool before, int sr = SampleRate, double win = 0.10)
    {
        ReadOnlySpan<float> seg = SideAudio(audio, second, before, sr, win);
        return seg.Length < 64 ? -120.0 : Level(seg);
    }

    public static double SideTone(float[] audio, double second, bool before, int sr = SampleRate, double win = 0.10)
    {
        ReadOnlySpan<float> seg = SideAudio(audio, second, before, sr, win);
        return seg.Length < 128 ? 0.0 : Centroid(seg, sr);
    }

    private static float[] Centred(List<double> values)
    {
        float[] arr = values.Select(v => (float)v).ToArray();
        float mean = NumpyMath.PairwiseSum(arr) / arr.Length;
        for (int i = 0; i < arr.Length; i++)
        {
            arr[i] -= mean;
        }
        return arr;
    }

    /// <summary>side_shape: the mean-removed level curve over 200 ms before (or after) the point.</summary>
    public static float[] SideShape(float[] audio, double second, bool before, int sr = SampleRate, double span = 0.20, double step = 0.02)
    {
        int n = Math.Max(1, (int)Math.Round(span / step, MidpointRounding.ToEven));
        var values = new List<double>();
        for (int k = 0; k < n; k++)
        {
            double offset = before ? (k - n + 1) * step : (k + 1) * step;
            values.Add(DbAt(audio, second + offset, sr, step));
        }
        return Centred(values);
    }

    /// <summary>shape_at: the mean-removed level curve over ±200 ms.</summary>
    public static float[] ShapeAt(float[] audio, double second, int sr = SampleRate, double span = 0.20, double step = 0.02)
    {
        int n = (int)(span / step);
        var values = new List<double>();
        for (int k = -n; k <= n; k++)
        {
            values.Add(DbAt(audio, second + (k * step), sr, step));
        }
        return Centred(values);
    }

    /// <summary>shape_distance: the RMS difference of two level curves (999 when they cannot be compared).</summary>
    public static double ShapeDistance(float[]? s1, float[]? s2)
    {
        if (s1 is null || s2 is null || s1.Length != s2.Length || s1.Length == 0)
        {
            return 999.0;
        }
        var squares = new float[s1.Length];
        for (int i = 0; i < s1.Length; i++)
        {
            float d = s1[i] - s2[i];
            squares[i] = d * d;
        }
        return MathF.Sqrt(NumpyMath.PairwiseSum(squares) / s1.Length);
    }

    /// <summary>grade_of: the three axes combined (coords' one grading).</summary>
    public static string GradeOf(double energyDb, double toneHz, double shapeDb) =>
        Coords.Combine(Coords.EnergyGrade(energyDb), Coords.ToneGrade(toneHz), Coords.ShapeGrade(shapeDb));

    /// <summary>seam_axes: what the listener hears at a seam — the left piece's last 100 ms against the right piece's first.</summary>
    public static Dictionary<string, object?> SeamAxes(float[] audio, double leftT, double rightT, int sr = SampleRate)
    {
        double e = Math.Abs(SideDb(audio, leftT, true, sr) - SideDb(audio, rightT, false, sr));
        double t = Math.Abs(SideTone(audio, leftT, true, sr) - SideTone(audio, rightT, false, sr));
        double s = ShapeDistance(SideShape(audio, leftT, true, sr), SideShape(audio, rightT, false, sr));
        return new Dictionary<string, object?>
        {
            ["energy_db"] = Py.Round(e, 1), ["tone_hz"] = Py.Round(t, 0), ["shape_db"] = Py.Round(s, 1), ["grade"] = GradeOf(e, t, s),
        };
    }

    /// <summary>refine_to_valley: the quietest 20 ms point within ±180 ms that stays inside [lo, hi].</summary>
    public static (double T, double Db) RefineToValley(float[] audio, double second, int sr = SampleRate, double span = 0.18, double? lo = null, double? hi = null)
    {
        const double Step = 0.01;
        double low = lo is double l ? Py.Max(second - span, l) : second - span;
        double high = hi is double h ? Py.Min(second + span, h) : second + span;
        if (high - low < 0.02)
        {
            return (Py.Round(second, 3), Py.Round(DbAt(audio, second, sr, 0.02), 1));
        }
        double bestT = second, bestDb = DbAt(audio, second, sr, 0.02);
        for (double t = low; t <= high + 1e-9; t += Step)
        {
            double v = DbAt(audio, t, sr, 0.02);
            if (v < bestDb)
            {
                bestT = t;
                bestDb = v;
            }
        }
        return (Py.Round(bestT, 3), Py.Round(bestDb, 1));
    }

    // ------------------------------------------------------------------ edges

    /// <summary>One cut candidate edge with its measures (sentence_edges plus pick_cuts' features).</summary>
    public sealed class Edge
    {
        public double T { get; init; }
        public string Kind { get; init; } = "";
        public string Text { get; init; } = "";
        public string Level { get; init; } = "sentence";
        public double GapLo { get; init; }
        public double GapHi { get; init; }
        public double ValleyT { get; set; }
        public double Db { get; set; }
        public double Tone { get; set; }
        public double DbBefore { get; set; }
        public double DbAfter { get; set; }
        public double ToneBefore { get; set; }
        public double ToneAfter { get; set; }
        public float[]? ShapeBefore { get; set; }
        public float[]? ShapeAfter { get; set; }

        public Dictionary<string, object?> ToPython() => new()
        {
            ["t"] = T, ["kind"] = Kind, ["text"] = Text, ["level"] = Level, ["gap_lo"] = GapLo, ["gap_hi"] = GapHi,
        };
    }

    /// <summary>sentence_edges: every sentence's end and start, with the 120 ms breath either side allowed.</summary>
    public static List<Edge> SentenceEdges(IEnumerable<object?> segments)
    {
        var edges = new List<Edge>();
        foreach (object? item in segments)
        {
            IReadOnlyList<object?> seg = PyObj.Items(item);
            if (seg.Count < 3 || PyObj.Float(seg[0]) is not double start || PyObj.Float(seg[1]) is not double end || seg[0] is string || seg[1] is string)
            {
                continue;
            }
            string text = PyObj.Truthy(seg[2]) ? PyObj.Str(seg[2]) : "";
            if (end <= start)
            {
                continue;
            }
            edges.Add(new Edge { T = Py.Round(end, 3), Kind = "end", Text = text, GapLo = Py.Round(end, 3), GapHi = Py.Round(end + 0.12, 3) });
            edges.Add(new Edge { T = Py.Round(start, 3), Kind = "start", Text = text, GapLo = Py.Round(start - 0.12, 3), GapHi = Py.Round(start, 3) });
        }
        return edges.OrderBy(e => e.T).ToList();
    }

    private static bool InsideWord(double t, IReadOnlyList<Interval> words, double margin = 0.0) =>
        words.Any(w => w.Start + margin < t && t < w.End - margin);

    private static bool IsSafeEdge(Edge edge)
    {
        if (edge.Level == "sentence" || edge.Text.Length == 0)
        {
            return true;
        }
        string head = edge.Text[..1], tail = edge.Text[^1..];
        return !(edge.Kind == "end" && FunctionWords.Contains(tail)) && !(edge.Kind == "start" && FunctionWords.Contains(head));
    }

    /// <summary>_texts_around: the sentence ending just before the left cut and the one starting just after the right cut.</summary>
    public static (string Before, string After) TextsAround(IReadOnlyList<(double Start, double End, string Text)> sentences, double leftT, double rightT)
    {
        string before = "", after = "";
        foreach (var (_, end, text) in sentences)
        {
            if (end <= leftT + 0.10)
            {
                before = text;
            }
        }
        foreach (var (start, _, text) in sentences)
        {
            if (start >= rightT - 0.10)
            {
                after = text;
                break;
            }
        }
        return (before, after);
    }

    /// <summary>
    /// pick_cuts: one row per gap {gap, best}. <paramref name="chat"/> (system, question) asks the
    /// director's model; null means no model (every candidate ranks as unknown). Weights come
    /// from conf/decision.json's candidate_rank.
    /// </summary>
    public static List<Dictionary<string, object?>> PickCuts(IReadOnlyList<object?> segments, float[] audio, IReadOnlyList<(double Left, double Right)> gaps,
        IReadOnlyList<Interval>? words = null, Func<string, string, string>? chat = null, int sr = SampleRate, (double Semantic, double Axes)? weights = null)
    {
        var edgeTexts = new List<(double, double, string)>();
        foreach (object? item in segments)
        {
            IReadOnlyList<object?> x = PyObj.Items(item);
            if (x.Count >= 3)
            {
                edgeTexts.Add((PyObj.Float(x[0])!.Value, PyObj.Float(x[1])!.Value, PyObj.Truthy(x[2]) ? PyObj.Str(x[2]) : ""));
            }
        }
        bool annotate = words is { Count: > 0 };
        List<Edge> edges = SentenceEdges(segments);
        if (edges.Count < 4)
        {
            return [];
        }
        foreach (Edge e in edges)
        {
            var (vt, vdb) = RefineToValley(audio, e.T, sr, lo: e.GapLo, hi: e.GapHi);
            e.ValleyT = vt;
            e.Db = vdb;
            e.Tone = Py.Round(ToneAt(audio, vt, sr), 0);
            e.DbBefore = Py.Round(SideDb(audio, vt, true, sr), 1);
            e.DbAfter = Py.Round(SideDb(audio, vt, false, sr), 1);
            e.ToneBefore = Py.Round(SideTone(audio, vt, true, sr), 0);
            e.ToneAfter = Py.Round(SideTone(audio, vt, false, sr), 0);
            e.ShapeBefore = SideShape(audio, vt, true, sr);
            e.ShapeAfter = SideShape(audio, vt, false, sr);
        }
        var (wSem, wAx) = weights ?? (0.7, 0.3);
        var output = new List<Dictionary<string, object?>>();
        foreach (var (leftEnd, rightStart) in gaps)
        {
            double span = Py.Min(Coords.SearchSpanMax, Py.Max(Coords.SearchSpan, (rightStart - leftEnd) * Coords.SearchRatio));
            var nearLeft = edges.Where(e => Math.Abs(e.T - leftEnd) <= span && IsSafeEdge(e)).ToList();
            var nearRight = edges.Where(e => Math.Abs(e.T - rightStart) <= span && IsSafeEdge(e)).ToList();
            var cands = new List<Dictionary<string, object?>>();
            foreach (Edge a in nearLeft)
            {
                foreach (Edge b in nearRight)
                {
                    if (b.T - a.T < 0.30)
                    {
                        continue;
                    }
                    double eGap = Math.Abs(a.DbBefore - b.DbAfter);
                    double toneGap = Math.Abs(a.ToneBefore - b.ToneAfter);
                    double sGap = ShapeDistance(a.ShapeBefore, b.ShapeAfter);
                    string tg = GradeOf(eGap, toneGap, sGap);
                    if (tg == "over")
                    {
                        continue;
                    }
                    if (words is { Count: > 0 } && (InsideWord(a.ValleyT, words) || InsideWord(b.ValleyT, words)))
                    {
                        continue;
                    }
                    cands.Add(new Dictionary<string, object?>
                    {
                        ["left_t"] = a.ValleyT, ["right_t"] = b.ValleyT,
                        ["left_text"] = PyStr.Head(a.Text, 18), ["right_text"] = PyStr.Head(b.Text, 18),
                        ["left_db"] = a.DbBefore, ["right_db"] = b.DbAfter,
                        ["energy_gap"] = Py.Round(eGap, 1), ["tone_gap_hz"] = Py.Round(toneGap, 0), ["shape_rms"] = Py.Round(sGap, 1),
                        ["score"] = Py.Round(eGap + (toneGap / 100.0) + (sGap / 2.0), 2),
                        ["removed"] = Py.Round(b.T - a.T, 2),
                        ["tolerance"] = tg,
                    });
                }
            }
            cands = cands.OrderBy(c => (string)c["tolerance"]! == "ok" ? 0 : 1).ThenBy(c => (double)c["score"]!).ToList();
            var okPool = cands.Where(c => (string)c["tolerance"]! == "ok").ToList();
            List<Dictionary<string, object?>> pool = okPool.Count > 0 ? okPool : cands;
            Dictionary<string, object?>? best = null;
            long checkedCount = 0;
            double bestRank = -1.0;
            foreach (Dictionary<string, object?> cand in pool.Take((int)Coords.LongchainTries))
            {
                double rank;
                if (chat is null)
                {
                    cand["longchain"] = "?";
                    rank = 0.55;
                }
                else
                {
                    var (before, after) = TextsAround(edgeTexts, (double)cand["left_t"]!, (double)cand["right_t"]!);
                    before = annotate ? TextMarks.Annotate(before) : before;
                    after = annotate ? TextMarks.Annotate(after) : after;
                    string level = Longchain.LevelForRemoved((double)cand["removed"]!);
                    Dictionary<string, object?> verdict = Longchain.Judge(before, "（中间省略）", after, level, chat);
                    cand["longchain"] = verdict["result"];
                    cand["longchain_why"] = verdict["why"];
                    cand["longchain_level"] = level;
                    checkedCount++;
                    rank = (verdict["result"] as string) switch
                    {
                        "通" => 1.0,
                        "勉强" => 0.6,
                        "断" => 0.0,
                        _ => 0.5,
                    };
                }
                double axis = 1.0 / (1.0 + ((double)cand["score"]! / 5.0));
                double tol = (string)cand["tolerance"]! == "ok" ? 1.0 : 0.75;
                cand["rank"] = Py.Round((wSem * rank) + (wAx * axis * tol), 3);
                if ((double)cand["rank"]! > bestRank)
                {
                    bestRank = (double)cand["rank"]!;
                    best = cand;
                }
            }
            if (best is null && pool.Count > 0)
            {
                best = pool[0];
                best["fallback"] = "最不极端";
            }
            if (best is not null)
            {
                best["longchain_checked"] = checkedCount;
                best["candidates"] = (long)cands.Count;
                best["ok_candidates"] = (long)okPool.Count;
                if ((string)best["tolerance"]! != "ok")
                {
                    best.TryAdd("fallback", "edge");
                }
            }
            output.Add(new Dictionary<string, object?>
            {
                ["gap"] = new List<object?> { Py.Round(leftEnd, 2), Py.Round(rightStart, 2) },
                ["best"] = best,
            });
        }
        return output;
    }

    /// <summary>decision.candidate_rank: (semantic, axes) weights from conf/decision.json, normalised to sum 1.</summary>
    public static (double Semantic, double Axes) CandidateRank(string home)
    {
        double semantic = 0.7, axes = 0.3;
        try
        {
            string path = Path.Combine(home, "conf", "decision.json");
            if (File.Exists(path))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("candidate_rank", out var row) && row.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (row.TryGetProperty("semantic", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.Number)
                    {
                        semantic = s.GetDouble();
                    }
                    if (row.TryGetProperty("axes", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Number)
                    {
                        axes = a.GetDouble();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
        }
        double total = semantic + axes;
        return total <= 0 ? (0.7, 0.3) : (semantic / total, axes / total);
    }
}

/// <summary>longchain: does the text still read once the middle is cut? Sentence, paragraph or article level by the removed length.</summary>
public static class Longchain
{
    public const string System = "你是视频剪辑的语义审核员。任务：判断把中间那段删掉之后，观众还能不能听懂。\n"
        + "\n"
        + "判定基准（按这个来，别自己加严格度）：\n"
        + " · 通：观众听完不会卡住。哪怕少了一点细节，只要话题和指代接得上就算通。\n"
        + " · 勉强：观众会“咦”一下，但能自己补上那点信息。\n"
        + " · 断：观众会听不懂——话题跳了，或者后句的结论在前文完全找不到依据。\n"
        + "\n"
        + "重要：这是口播录播，说话本来就啰嗦、有重复、有省略。\n"
        + "不要因为“少了一句解释”就判断——只有观众真的会听不懂才算断。\n"
        + "\n"
        + "只输出三行，不要解释：\n"
        + "结果：通 / 勉强 / 断\n"
        + "理由：一句话，不超过 20 字\n"
        + "缺口：如果有信息缺失，写出缺的是什么；没有就写“无”";

    private static readonly Regex Declared = new(@"^\s*结果[：:]\s*(通|勉强|断)\s*$", RegexOptions.Multiline);

    public static string LevelForRemoved(double? seconds) => seconds switch
    {
        null => "paragraph",
        < 2.0 => "sentence",
        < 12.0 => "paragraph",
        _ => "article",
    };

    private static string Clip(string? text, int limit = 500)
    {
        string value = (text ?? "").Replace("\n", " ").Trim();
        return PyStr.Head(value, limit);
    }

    public static string BuildQuestion(string before, string removed, string after, string level)
    {
        string head = level switch
        {
            "sentence" => "下面两句话本来是连在一起的，中间被删掉了一小段。判断它们接起来读着通不通。",
            "paragraph" => "下面是一段话，中间被删掉了几句。判断剩下的这一段还讲不讲同一件事、读起来顺不顺。",
            _ => "下面是一篇长内容，中间被删掉了一整段。判断删掉之后，整体的因果和结论还成不成立（伏笔有没有交代、结论有没有依据）。",
        };
        return $"{head}\n\n【删掉之前，前文】\n{Clip(before)}\n\n【被删掉的内容】\n{Clip(removed, 400)}\n\n【删掉之后，后文】\n{Clip(after)}\n\n请按判定基准判断。";
    }

    /// <summary>judge: ask once; a failed call (other than an API error, which propagates) gives 未知.</summary>
    public static Dictionary<string, object?> Judge(string before, string removed, string after, string level, Func<string, string, string> chat)
    {
        string question = BuildQuestion(before, removed, after, level);
        string answer;
        try
        {
            answer = chat(System, question) ?? "";
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex.GetType().Name != "ApiRequestException")
        {
            return new Dictionary<string, object?>
            {
                ["result"] = "未知", ["score"] = 0.5, ["why"] = "模型调用失败：" + PyStr.Head(ex.Message, 60), ["raw"] = "",
            };
        }
        string text = answer.Trim();
        Match declared = Declared.Match(text);
        string result = declared.Success ? declared.Groups[1].Value
            : text.Contains('断') ? "断"
            : text.Contains("勉强") ? "勉强"
            : text.Contains('通') ? "通"
            : "未知";
        double score = result switch
        {
            "通" => 1.0,
            "勉强" => 0.6,
            "断" => 0.0,
            _ => 0.5,
        };
        string Field(string name)
        {
            foreach (string line in PyStr.SplitLines(text))
            {
                if (line.StartsWith(name, StringComparison.Ordinal))
                {
                    string rest = line.Split('：', 2)[^1];
                    return rest.Split(':', 2)[^1].Trim();
                }
            }
            return "";
        }
        return new Dictionary<string, object?>
        {
            ["result"] = result, ["score"] = score, ["why"] = PyStr.Head(Field("理由"), 40), ["gap"] = PyStr.Head(Field("缺口"), 40),
            ["raw"] = PyStr.Head(text, 200),
        };
    }
}

/// <summary>The text brain's marks (brains.text_brain.TextBrain.mark) as seam_picker._annotate appends them for the model.</summary>
public static class TextMarks
{
    private static readonly HashSet<string> FunctionWords =
        ["的", "了", "是", "在", "和", "跟", "与", "就", "都", "也", "还", "又", "把", "被", "给", "对", "从", "到",
         "这", "那", "一", "个", "之", "而", "或", "但", "因", "所", "以"];

    private const string Sticky = "的地得着了过们第初";
    private static readonly string[] LogicWords = ["因为", "所以", "但是", "然而", "首先", "其次", "综上", "不过", "因此", "如果", "虽然"];
    private static readonly string[] Pronouns = ["它", "这", "那", "其", "该", "这个", "那个", "这些", "那些"];

    /// <summary>_annotate: the text with [句末虚词;黏着:…;逻辑:…;指代:…] when any mark applies.</summary>
    public static string Annotate(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }
        string norm = Regex.Replace(text, @"\s+", "");
        var tags = new List<string>();
        string first = norm.Length > 0 ? PyStr.Head(norm, 1) : "";
        string last = norm.Length > 0 ? PyStr.LastChar(norm) : "";
        if (last.Length > 0 && FunctionWords.Contains(last))
        {
            tags.Add("句末虚词");
        }
        string sticky = string.Concat(new[] { first, last }.Where(ch => ch.Length > 0 && Sticky.Contains(ch, StringComparison.Ordinal)));
        if (sticky.Length > 0)
        {
            tags.Add("黏着:" + sticky);
        }
        var logic = LogicWords.Where(w => norm.Contains(w, StringComparison.Ordinal)).ToList();
        if (logic.Count > 0)
        {
            tags.Add("逻辑:" + string.Join(",", logic));
        }
        var pronouns = Pronouns.Where(w => norm.Contains(w, StringComparison.Ordinal)).ToList();
        if (pronouns.Count > 0)
        {
            tags.Add("指代:" + string.Join(",", pronouns));
        }
        return tags.Count > 0 ? text + "[" + string.Join(";", tags) + "]" : text;
    }
}

/// <summary>Python string slicing by code point (str[:n], str[-1:]) and str.splitlines.</summary>
public static class PyStr
{
    public static string Head(string text, int count)
    {
        if (count <= 0)
        {
            return "";
        }
        int units = 0, points = 0;
        while (units < text.Length && points < count)
        {
            units += char.IsHighSurrogate(text[units]) && units + 1 < text.Length && char.IsLowSurrogate(text[units + 1]) ? 2 : 1;
            points++;
        }
        return text[..units];
    }

    public static string LastChar(string text)
    {
        if (text.Length == 0)
        {
            return "";
        }
        return text.Length >= 2 && char.IsLowSurrogate(text[^1]) && char.IsHighSurrogate(text[^2]) ? text[^2..] : text[^1..];
    }

    private static readonly Regex LineBreak = new(@"\r\n|[\n\r\v\f\u001c\u001d\u001e\u0085\u2028\u2029]");

    /// <summary>str.splitlines(): no trailing empty line, nothing for an empty string.</summary>
    public static List<string> SplitLines(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }
        List<string> parts = LineBreak.Split(text).ToList();
        if (parts.Count > 1 && parts[^1].Length == 0)
        {
            parts.RemoveAt(parts.Count - 1);
        }
        return parts;
    }
}
