using SmartCut.Core.Analysis;
using SmartCut.Core.Render;

namespace SmartCut.Core.Editing;

/// <summary>frame_features: the picture measures of one review frame.</summary>
public sealed record FrameFeatures(
    double Brightness, double DarkRatio, double BrightRatio, double EdgeDensity, double Entropy, double Contrast,
    float[] Hist, float[] Small);

/// <summary>
/// visual_critic: the director's look at a few key pictures — the seams between kept pieces,
/// chapter turns, story beats and high-value sentences, three frames each — with the
/// deterministic checks for black or blank frames, frozen pictures, hard jumps, invisible time
/// skips and repeated pictures. The picture maths follows OpenCV (BGR→grey, area resize, Canny)
/// and numpy. The optional local vision model is not part of the port.
/// </summary>
public static class VisualCritic
{
    private static readonly Dictionary<string, int> RolePriority = new()
    {
        ["hook"] = 96, ["goal"] = 94, ["result"] = 98, ["tease"] = 92, ["closing"] = 92,
    };

    /// <summary>The node kinds whose frames are exact source seeks (the rest use the 2 fps review proxy).</summary>
    public static readonly IReadOnlySet<string> ExactKinds = new HashSet<string> { "edit_boundary", "output_start", "output_end" };

    // ------------------------------------------------------------------ picture maths

    /// <summary>cv2.cvtColor(BGR2GRAY) on 8-bit pixels: the 15-bit fixed-point weights.</summary>
    public static byte[] Gray(BgrFrame frame)
    {
        byte[] p = frame.Pixels;
        var gray = new byte[frame.PixelCount];
        for (int i = 0; i < gray.Length; i++)
        {
            int b = p[3 * i], g = p[(3 * i) + 1], r = p[(3 * i) + 2];
            gray[i] = (byte)(((b * 3735) + (g * 19235) + (r * 9798) + (1 << 14)) >> 15);
        }
        return gray;
    }

    private static byte SaturateByte(float value)
    {
        double rounded = Math.Round((double)value, MidpointRounding.ToEven);
        return (byte)Math.Clamp(rounded, 0, 255);
    }

    /// <summary>cv2.resize(INTER_AREA) of a one-channel 8-bit image to a smaller size.</summary>
    public static byte[] ResizeArea(byte[] src, int sw, int sh, int dw, int dh)
    {
        double scaleX = 1.0 / ((double)dw / sw), scaleY = 1.0 / ((double)dh / sh);
        int iscaleX = (int)Math.Round(scaleX, MidpointRounding.ToEven), iscaleY = (int)Math.Round(scaleY, MidpointRounding.ToEven);
        var dst = new byte[dw * dh];
        if (Math.Abs(scaleX - iscaleX) < double.Epsilon && Math.Abs(scaleY - iscaleY) < double.Epsilon && scaleX >= 1 && scaleY >= 1)
        {
            int area = iscaleX * iscaleY;
            float scale = 1f / area;
            for (int dy = 0; dy < dh; dy++)
            {
                for (int dx = 0; dx < dw; dx++)
                {
                    int sum = 0;
                    for (int y = dy * iscaleY; y < (dy + 1) * iscaleY; y++)
                    {
                        for (int x = dx * iscaleX; x < (dx + 1) * iscaleX; x++)
                        {
                            sum += src[(y * sw) + x];
                        }
                    }
                    // Halving both ways goes through OpenCV's vector path: integer rounding (sum + 2) >> 2.
                    dst[(dy * dw) + dx] = area == 4 && iscaleX == 2 ? (byte)((sum + 2) >> 2) : SaturateByte(sum * scale);
                }
            }
            return dst;
        }
        var xtab = AreaTab(sw, dw, scaleX);
        var ytab = AreaTab(sh, dh, scaleY);
        var buf = new float[dw];
        var sum2 = new float[dw];
        int prev = ytab.Count > 0 ? ytab[0].Di : 0;
        foreach (var (dyRow, sy, beta) in ytab)
        {
            Array.Clear(buf);
            int row = sy * sw;
            foreach (var (di, si, alpha) in xtab)
            {
                buf[di] += src[row + si] * alpha;
            }
            if (dyRow != prev)
            {
                for (int dx = 0; dx < dw; dx++)
                {
                    dst[(prev * dw) + dx] = SaturateByte(sum2[dx]);
                    sum2[dx] = beta * buf[dx];
                }
                prev = dyRow;
            }
            else
            {
                for (int dx = 0; dx < dw; dx++)
                {
                    sum2[dx] += beta * buf[dx];
                }
            }
        }
        for (int dx = 0; dx < dw; dx++)
        {
            dst[(prev * dw) + dx] = SaturateByte(sum2[dx]);
        }
        return dst;
    }

    /// <summary>OpenCV's computeResizeAreaTab: (destination, source, weight) triples.</summary>
    private static List<(int Di, int Si, float Alpha)> AreaTab(int ssize, int dsize, double scale)
    {
        var tab = new List<(int, int, float)>();
        for (int dx = 0; dx < dsize; dx++)
        {
            double fsx1 = dx * scale;
            double fsx2 = fsx1 + scale;
            double cellWidth = Math.Min(scale, ssize - fsx1);
            int sx1 = (int)Math.Ceiling(fsx1), sx2 = (int)Math.Floor(fsx2);
            sx2 = Math.Min(sx2, ssize - 1);
            sx1 = Math.Min(sx1, sx2);
            if (sx1 - fsx1 > 1e-3)
            {
                tab.Add((dx, sx1 - 1, (float)((sx1 - fsx1) / cellWidth)));
            }
            for (int sx = sx1; sx < sx2; sx++)
            {
                tab.Add((dx, sx, (float)(1.0 / cellWidth)));
            }
            if (fsx2 - sx2 > 1e-3)
            {
                tab.Add((dx, sx2, (float)(Math.Min(Math.Min(fsx2 - sx2, 1.0), cellWidth) / cellWidth)));
            }
        }
        return tab;
    }

    /// <summary>cv2.Canny(gray, low, high) with the 3×3 Sobel and the L1 gradient: true where an edge is.</summary>
    public static bool[] Canny(byte[] gray, int w, int h, double lowThreshold, double highThreshold)
    {
        int low = (int)Math.Floor(lowThreshold), high = (int)Math.Floor(highThreshold);
        int At(int x, int y) => gray[(Math.Clamp(y, 0, h - 1) * w) + Math.Clamp(x, 0, w - 1)];
        var dxs = new int[w * h];
        var dys = new int[w * h];
        // Magnitudes with a zero border all round, as the NMS reads one pixel outside the image.
        int mw = w + 2;
        var mag = new int[mw * (h + 2)];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int dx = (At(x + 1, y - 1) - At(x - 1, y - 1)) + (2 * (At(x + 1, y) - At(x - 1, y))) + (At(x + 1, y + 1) - At(x - 1, y + 1));
                int dy = (At(x - 1, y + 1) + (2 * At(x, y + 1)) + At(x + 1, y + 1)) - (At(x - 1, y - 1) + (2 * At(x, y - 1)) + At(x + 1, y - 1));
                dxs[(y * w) + x] = dx;
                dys[(y * w) + x] = dy;
                mag[((y + 1) * mw) + x + 1] = Math.Abs(dx) + Math.Abs(dy);
            }
        }
        const int CannyShift = 15;
        const int Tg22 = 13573;
        var candidate = new bool[w * h];
        var edge = new bool[w * h];
        var stack = new Stack<int>();
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int j = ((y + 1) * mw) + x + 1;
                int m = mag[j];
                if (m <= low)
                {
                    continue;
                }
                int xs = dxs[(y * w) + x], ys = dys[(y * w) + x];
                int ax = Math.Abs(xs), ay = Math.Abs(ys) << CannyShift;
                int tg22x = ax * Tg22;
                bool keep;
                if (ay < tg22x)
                {
                    keep = m > mag[j - 1] && m >= mag[j + 1];
                }
                else
                {
                    int tg67x = tg22x + (ax << (CannyShift + 1));
                    if (ay > tg67x)
                    {
                        keep = m > mag[j - mw] && m >= mag[j + mw];
                    }
                    else
                    {
                        int s = (xs ^ ys) < 0 ? -1 : 1;
                        keep = m > mag[j - mw - s] && m > mag[j + mw + s];
                    }
                }
                if (!keep)
                {
                    continue;
                }
                int i = (y * w) + x;
                candidate[i] = true;
                if (m > high)
                {
                    edge[i] = true;
                    stack.Push(i);
                }
            }
        }
        while (stack.Count > 0)
        {
            int i = stack.Pop();
            int x = i % w, y = i / w;
            for (int ny = Math.Max(0, y - 1); ny <= Math.Min(h - 1, y + 1); ny++)
            {
                for (int nx = Math.Max(0, x - 1); nx <= Math.Min(w - 1, x + 1); nx++)
                {
                    int k = (ny * w) + nx;
                    if (candidate[k] && !edge[k])
                    {
                        edge[k] = true;
                        stack.Push(k);
                    }
                }
            }
        }
        return edge;
    }

    /// <summary>frame_features: brightness, dark/bright shares, edge density, entropy, contrast, colour histogram, 32×18 thumbnail.</summary>
    public static FrameFeatures Features(BgrFrame frame)
    {
        byte[] gray = Gray(frame);
        int n = gray.Length;
        byte[] small = ResizeArea(gray, frame.Width, frame.Height, 32, 18);
        var smallF = new float[small.Length];
        for (int i = 0; i < small.Length; i++)
        {
            smallF[i] = small[i] / 255f;
        }
        var counts = new float[512];
        byte[] p = frame.Pixels;
        for (int i = 0; i < n; i++)
        {
            counts[((p[3 * i] >> 5) * 64) + ((p[(3 * i) + 1] >> 5) * 8) + (p[(3 * i) + 2] >> 5)]++;
        }
        float total = NumpyMath.PairwiseSum(counts) + 1e-9f;
        var hist = new float[512];
        for (int i = 0; i < 512; i++)
        {
            hist[i] = counts[i] / total;
        }
        var bins = new long[256];
        long sum = 0;
        int dark = 0, bright = 0;
        var values = new double[n];
        foreach (byte g in gray)
        {
            bins[g]++;
            sum += g;
            dark += g < 22 ? 1 : 0;
            bright += g > 235 ? 1 : 0;
        }
        for (int i = 0; i < n; i++)
        {
            values[i] = gray[i];
        }
        double binTotal = NumpyMath.PairwiseSum(bins.Select(b => (double)b).ToArray()) + 1e-12;
        var terms = new List<double>();
        foreach (long b in bins)
        {
            double share = b / binTotal;
            if (share > 0)
            {
                terms.Add(share * Math.Log2(share));
            }
        }
        double entropy = -NumpyMath.PairwiseSum(terms.ToArray());
        bool[] edges = Canny(gray, frame.Width, frame.Height, 80, 160);
        int edgeCount = edges.Count(e => e);
        return new FrameFeatures(
            (double)sum / n, (double)dark / n, (double)bright / n, (double)edgeCount / n, entropy,
            NumpyMath.Std(values), hist, smallF);
    }

    /// <summary>frame_distance: 0 for the same picture, 1 for completely different ones.</summary>
    public static double Distance(FrameFeatures left, FrameFeatures right)
    {
        var diff = new float[left.Hist.Length];
        for (int i = 0; i < diff.Length; i++)
        {
            diff[i] = Math.Abs(left.Hist[i] - right.Hist[i]);
        }
        double hist = 0.5 * NumpyMath.PairwiseSum(diff);
        var pix = new float[left.Small.Length];
        for (int i = 0; i < pix.Length; i++)
        {
            pix[i] = Math.Abs(left.Small[i] - right.Small[i]);
        }
        double pixel = NumpyMath.PairwiseSum(pix) / (float)pix.Length;
        return Math.Max(0.0, Math.Min(1.0, (0.62 * hist) + (0.38 * Math.Min(1.0, pixel * 2.2))));
    }

    private static Dictionary<string, object?> PublicFeatures(FrameFeatures f) => new()
    {
        ["brightness"] = Py.Round(f.Brightness, 5), ["dark_ratio"] = Py.Round(f.DarkRatio, 5), ["bright_ratio"] = Py.Round(f.BrightRatio, 5),
        ["edge_density"] = Py.Round(f.EdgeDensity, 5), ["entropy"] = Py.Round(f.Entropy, 5), ["contrast"] = Py.Round(f.Contrast, 5),
    };

    // ------------------------------------------------------------------ nodes

    private static double DurationOf(Dictionary<string, object?> data)
    {
        IReadOnlyList<object?> segs = PyObj.Items(data.GetValueOrDefault("segments"));
        object? value = data.GetValueOrDefault("duration");
        if (PyObj.Truthy(value))
        {
            return PyObj.Float(value)!.Value;
        }
        return segs.Count > 0 ? PyObj.Float(PyObj.Items(segs[^1])[1])!.Value : 0.0;
    }

    /// <summary>select_nodes: the few points most worth looking at, in time order, with ids.</summary>
    public static List<Dictionary<string, object?>> SelectNodes(Dictionary<string, object?> data, IReadOnlyList<Interval>? spans,
        IReadOnlyList<double>? sentenceScores, bool apiEnabled, int maxNodes = 18, double delta = 1.0)
    {
        IReadOnlyList<object?> segs = PyObj.Items(data.GetValueOrDefault("segments"));
        double duration = DurationOf(data);
        if (duration <= 0)
        {
            return [];
        }
        var candidates = new List<Dictionary<string, object?>>();

        List<double> SampleTimes(double time)
        {
            double center = Math.Max(0.0, Math.Min(duration, time));
            return [Math.Max(0.0, center - delta), center, Math.Min(duration, center + delta)];
        }

        void Add(int priority, string kind, double time, string reason, long? segmentIndex = null, List<double>? sampleTimes = null,
            double? gapSeconds = null)
        {
            time = Math.Max(0.0, Math.Min(duration, time));
            candidates.Add(new Dictionary<string, object?>
            {
                ["priority"] = (long)priority, ["kind"] = kind, ["time"] = Py.Round(time, 3), ["reason"] = reason,
                ["segment_index"] = segmentIndex,
                ["sample_times"] = (sampleTimes ?? SampleTimes(time)).Select(v => (object?)Py.Round(v, 3)).ToList(),
                ["gap_seconds"] = gapSeconds is double g ? Py.Round(g, 3) : null,
            });
        }

        List<Interval> clean = (spans ?? []).Where(s => s.End > s.Start).OrderBy(s => s.Start).ThenBy(s => s.End).ToList();
        for (int i = 0; i + 1 < clean.Count; i++)
        {
            Interval left = clean[i], right = clean[i + 1];
            double leftTime = Math.Max(left.Start, left.End - 0.18);
            double rightTime = Math.Min(right.End, right.Start + 0.18);
            Add(110, "edit_boundary", right.Start, "成片相邻片段的视觉接缝",
                sampleTimes: [Math.Max(0.0, leftTime - delta), leftTime, rightTime],
                gapSeconds: Math.Max(0.0, right.Start - left.End));
        }

        var script = data.GetValueOrDefault("script") as Dictionary<string, object?>;
        foreach (Dictionary<string, object?> section in PyObj.Items(script?.GetValueOrDefault("sections")).OfType<Dictionary<string, object?>>())
        {
            double start = section.TryGetValue("start", out object? s) ? PyObj.Float(s)!.Value : 0.0;
            object? title = section.GetValueOrDefault("title");
            Add(100, "chapter_transition", start, "章节转折：" + (PyObj.Truthy(title) ? PyObj.Str(title) : "未命名章节"));
        }

        List<string> roles;
        try
        {
            roles = StoryStages.LabelSentences(data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            roles = [];
        }
        double Center(int index)
        {
            IReadOnlyList<object?> seg = PyObj.Items(segs[index]);
            return (PyObj.Float(seg[0])!.Value + PyObj.Float(seg[1])!.Value) / 2.0;
        }
        for (int index = 0; index < segs.Count; index++)
        {
            string role = index < roles.Count ? roles[index] : "";
            if (RolePriority.TryGetValue(role, out int priority))
            {
                Add(priority, "story_" + role, Center(index), "叙事骨架：" + role, segmentIndex: index);
            }
        }

        IReadOnlyList<double>? scores = apiEnabled ? null
            : sentenceScores ?? (data.GetValueOrDefault("scores") is { } raw
                ? PyObj.Items(raw).Select(v => PyObj.Float(v)!.Value).ToList()
                : null);
        if (scores is not null && scores.Count == segs.Count)
        {
            // sorted(..., reverse=True) keeps equal scores in index order.
            List<int> ranked = Enumerable.Range(0, segs.Count).OrderByDescending(i => scores[i]).ToList();
            int picked = 0;
            foreach (int index in ranked)
            {
                double center = Center(index);
                if (candidates.Any(item => Math.Abs(center - (double)item["time"]!) < 8.0 && (string)item["kind"]! == "score_peak"))
                {
                    continue;
                }
                Add(80, "score_peak", center, "逐句价值高分 " + Py.FormatFixed(scores[index], 3), segmentIndex: index);
                picked++;
                if (picked >= 5)
                {
                    break;
                }
            }
        }

        if (candidates.Count < 3)
        {
            foreach (var (ratio, name) in new[] { (0.08, "开头"), (0.5, "中段"), (0.92, "结尾") })
            {
                Add(40, "timeline_probe", duration * ratio, "退化时间线探针：" + name);
            }
        }

        static string Kind(Dictionary<string, object?> row) => (string)row["kind"]!;
        static double Time(Dictionary<string, object?> row) => (double)row["time"]!;
        static long Priority(Dictionary<string, object?> row) => (long)row["priority"]!;
        candidates = candidates.OrderBy(r => -Priority(r)).ThenBy(Time).ThenBy(Kind, StringComparer.Ordinal).ToList();
        int limit = Math.Max(1, maxNodes);

        static List<Dictionary<string, object?>> EvenSample(List<Dictionary<string, object?>> rows, int count)
        {
            rows = rows.OrderBy(Time).ThenBy(r => -Priority(r)).ThenBy(Kind, StringComparer.Ordinal).ToList();
            if (count <= 0)
            {
                return [];
            }
            if (rows.Count <= count)
            {
                return rows;
            }
            if (count == 1)
            {
                return [rows[rows.Count / 2]];
            }
            var picked = new List<Dictionary<string, object?>>();
            for (int index = 0; index < count; index++)
            {
                int pos = (int)Math.Round(index * (rows.Count - 1) / (double)(count - 1), MidpointRounding.ToEven);
                Dictionary<string, object?> row = rows[pos];
                string key = PyJson.DumpsCanonical(row);
                if (!picked.Any(other => PyJson.DumpsCanonical(other) == key))
                {
                    picked.Add(row);
                }
            }
            return picked;
        }

        var boundaries = candidates.Where(r => Kind(r) == "edit_boundary").ToList();
        var story = candidates.Where(r => Kind(r).StartsWith("story_", StringComparison.Ordinal)).ToList();
        var chapters = candidates.Where(r => Kind(r) == "chapter_transition").ToList();
        var peaks = candidates.Where(r => Kind(r) == "score_peak").ToList();
        var selected = new List<Dictionary<string, object?>>();
        selected.AddRange(EvenSample(boundaries, Math.Min(boundaries.Count, Math.Max(1, limit / 2))));
        int remaining = limit - selected.Count;
        selected.AddRange(EvenSample(story, Math.Min(story.Count, Math.Max(0, PyFloorDiv(remaining, 2)))));
        remaining = limit - selected.Count;
        selected.AddRange(EvenSample(chapters, Math.Min(chapters.Count, Math.Min(2, remaining))));
        remaining = limit - selected.Count;
        selected.AddRange(EvenSample(peaks, Math.Min(peaks.Count, remaining)));
        var chosen = selected.Select(r => (Kind(r), Time(r))).ToHashSet();
        foreach (Dictionary<string, object?> item in candidates)
        {
            if (selected.Count >= limit)
            {
                break;
            }
            var key = (Kind(item), Time(item));
            if (chosen.Contains(key))
            {
                continue;
            }
            if (Kind(item) != "edit_boundary" && selected.Any(other => Kind(other) != "edit_boundary" && Math.Abs(Time(item) - Time(other)) < 2.5))
            {
                continue;
            }
            selected.Add(item);
            chosen.Add(key);
        }
        selected = selected.OrderBy(Time).ToList();
        for (int index = 0; index < selected.Count; index++)
        {
            selected[index]["id"] = $"visual_{index + 1:000}";
        }
        return selected;
    }

    private static int PyFloorDiv(int a, int b) => (int)Math.Floor(a / (double)b);

    private static Dictionary<string, object?> Issue(string type, string severity, string action, string message) => new()
    {
        ["type"] = type, ["severity"] = severity, ["action"] = action, ["message"] = message,
    };

    /// <summary>analyze_node: the node with its frames' measures, distances, scene guess, score and issues.</summary>
    public static Dictionary<string, object?> AnalyzeNode(Dictionary<string, object?> node, IReadOnlyList<string?> framePaths,
        IReadOnlyList<FrameFeatures?> loaded)
    {
        var issues = new List<object?>();
        double score = 100.0;
        if (loaded.Any(item => item is null))
        {
            issues.Add(Issue("frame_missing", "critical", "inspect", "关键帧提取或解码失败"));
            score -= 50.0;
        }
        List<FrameFeatures> valid = loaded.Where(item => item is not null).Select(item => item!).ToList();
        double?[] distances = [null, null, null];
        string kind = PyObj.Str(node.GetValueOrDefault("kind"));
        if (loaded.All(item => item is not null))
        {
            distances = [Distance(loaded[0]!, loaded[1]!), Distance(loaded[1]!, loaded[2]!), Distance(loaded[0]!, loaded[2]!)];
            FrameFeatures center = loaded[1]!;
            bool blackLike = center.Brightness < 14.0 && center.DarkRatio > 0.94 && center.Entropy < 3.0 && center.EdgeDensity < 0.025;
            bool flatLike = center.Entropy < 1.5 && center.Contrast < 12.0 && center.EdgeDensity < 0.015;
            if (blackLike || flatLike)
            {
                issues.Add(Issue("black_or_blank", "major", "inspect_or_drop", "中心帧疑似黑屏、空白或加载过渡"));
                score -= 28.0;
            }
            bool isStatic = Math.Max(distances[0]!.Value, distances[1]!.Value) < 0.035;
            if (isStatic && center.EdgeDensity >= 0.035)
            {
                issues.Add(Issue("static_ui_like", "minor", "inspect", "前中后三帧几乎不变，可能是菜单、背包或停滞画面"));
                score -= 7.0;
            }
            if (kind == "story_result" && isStatic)
            {
                issues.Add(Issue("claimed_progress_without_visual_change", "major", "inspect_or_replace", "高价值/结果节点没有可见画面变化"));
                score -= 12.0;
            }
            if (kind == "edit_boundary" && distances[1] > 0.62)
            {
                issues.Add(Issue("hard_visual_jump", "major", "inspect_transition", "相邻成片段画面差异很大，需确认是否为合理跳切"));
                score -= 13.0;
            }
            object? gap = node.GetValueOrDefault("gap_seconds");
            double gapSeconds = PyObj.Truthy(gap) ? PyObj.Float(gap)!.Value : 0.0;
            if (kind == "edit_boundary" && gapSeconds >= 8.0 && distances[1] < 0.045)
            {
                issues.Add(Issue("invisible_time_skip", "minor", "inspect_pacing", "跨过较长原片时间但画面几乎不变，可能仍在同一菜单/等待状态"));
                score -= 5.0;
            }
        }
        string sceneProxy = "unavailable";
        if (valid.Count > 0)
        {
            FrameFeatures center = loaded[1] ?? valid[valid.Count / 2];
            if (center.Brightness < 16 || center.DarkRatio > 0.94)
            {
                sceneProxy = "black_or_loading_like";
            }
            else if (valid.Count == 3 && Math.Max(distances[0]!.Value, distances[1]!.Value) < 0.035 && center.EdgeDensity >= 0.035)
            {
                sceneProxy = "static_ui_like";
            }
            else
            {
                sceneProxy = "active_or_changing";
            }
        }
        var row = new Dictionary<string, object?>(node)
        {
            ["frame_paths"] = framePaths.Select(p => (object?)p).ToList(),
            ["frame_features"] = loaded.Select(f => f is null ? null : (object?)PublicFeatures(f)).ToList(),
            ["distances"] = new Dictionary<string, object?>
            {
                ["before_to_center"] = distances[0] is double d0 ? Py.Round(d0, 5) : null,
                ["center_to_after"] = distances[1] is double d1 ? Py.Round(d1, 5) : null,
                ["before_to_after"] = distances[2] is double d2 ? Py.Round(d2, 5) : null,
            },
            ["scene_proxy"] = sceneProxy,
            ["score"] = Py.Round(Math.Max(0.0, score), 3),
            ["issues"] = issues,
        };
        return row;
    }

    /// <summary>_add_cross_node_duplicates: a centre frame nearly identical to one 15 s or more earlier.</summary>
    public static void AddCrossNodeDuplicates(List<Dictionary<string, object?>> rows, IReadOnlyList<FrameFeatures?> centers)
    {
        for (int index = 0; index < rows.Count; index++)
        {
            FrameFeatures? current = centers[index];
            if (current is null)
            {
                continue;
            }
            for (int earlier = 0; earlier < index; earlier++)
            {
                if (centers[earlier] is not FrameFeatures before
                    || Math.Abs((double)rows[index]["time"]! - (double)rows[earlier]["time"]!) < 15.0)
                {
                    continue;
                }
                if (Distance(before, current) < 0.022)
                {
                    ((List<object?>)rows[index]["issues"]!).Add(Issue("repeated_visual", "minor", "inspect_duplicate",
                        $"与 {Py.FormatFixed((double)rows[earlier]["time"]!, 1)} 秒节点画面近乎重复"));
                    rows[index]["score"] = Py.Round(Math.Max(0.0, (double)rows[index]["score"]! - 6.0), 3);
                    break;
                }
            }
        }
    }

    /// <summary>The report review_video returns, from the analysed nodes.</summary>
    public static Dictionary<string, object?> Report(string source, double duration, List<Dictionary<string, object?>> rows,
        bool useVlm, string vlmTier, double elapsedSeconds)
    {
        var all = rows.SelectMany(r => PyObj.Items(r["issues"]).OfType<Dictionary<string, object?>>()).ToList();
        long critical = all.Count(i => i.GetValueOrDefault("severity") as string == "critical");
        long major = all.Count(i => i.GetValueOrDefault("severity") as string == "major");
        double score = rows.Count > 0 ? NumpyMath.PairwiseSum(rows.Select(r => (double)r["score"]!).ToArray()) / rows.Count : 0.0;
        return new Dictionary<string, object?>
        {
            ["schema"] = "visual_critic_v1", ["experimental"] = true, ["source"] = source, ["duration"] = Py.Round(duration, 3),
            ["node_count"] = (long)rows.Count, ["score"] = Py.Round(score, 3),
            ["passed"] = rows.Count > 0 && critical == 0 && major <= Math.Max(2, (long)Math.Ceiling(rows.Count * 0.25)) && score >= 78.0,
            ["critical_issues"] = critical, ["major_issues"] = major,
            ["vlm_requested"] = useVlm, ["vlm_available"] = false, ["vlm_tier"] = vlmTier, ["vlm_runs"] = 0L,
            ["elapsed_seconds"] = Py.Round(elapsedSeconds, 3),
            ["nodes"] = rows.Select(r => (object?)r).ToList(),
            ["limitations"] = new List<object?>
            {
                "规则层只能识别画面代理特征，不能判断游戏任务本身是否完成。",
                "菜单/背包可能是有效讲解画面，因此 static_ui_like 默认只要求复核。",
                "视觉模型只复核少量高风险节点，输出不得直接覆盖确定性规则或人工标签。",
            },
        };
    }
}
