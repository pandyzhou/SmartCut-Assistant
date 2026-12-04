using System.Text.Json;
using SmartCut.Core.Analysis;

namespace SmartCut.Core.Editing;

/// <summary>
/// coords_report: a checkable receipt for every rendered seam — the strict three axes, the
/// relative jump against the film's own P90 jump, the tail decay, the colour and the matrix
/// row — with a summary and the delivery gate (P0 count, relative over-ratio, unreadable
/// share from conf/decision.json). The model-facing timeline and inbox documents, and the
/// safe-edge, axis-snapshot and picture enrichments of the worst seams, are not ported:
/// nothing reads them.
/// </summary>
public static class CoordsReport
{
    public const string Schema = "smartcut.coords-report";
    private const int FrameMs = 20;

    /// <summary>conf/coords_matrix.json's rows (empty when the file is missing or broken).</summary>
    public static IReadOnlyList<object?> MatrixRows(string home)
    {
        try
        {
            string path = Path.Combine(home, "conf", "coords_matrix.json");
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
            return PyObj.Items((PyObj.FromJson(doc.RootElement) as Dictionary<string, object?>)?.GetValueOrDefault("rows"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>brain.color_of: ok green, edge yellow, over red, anything else gray.</summary>
    public static (string Color, string Label) ColorOf(string? grade) => grade switch
    {
        "ok" => ("green", "顺"),
        "edge" => ("yellow", "边缘"),
        "over" => ("red", "卡"),
        _ => ("gray", "看不清"),
    };

    /// <summary>dsp.envelope: the film's 20 ms dB envelope (float32).</summary>
    public static float[] Envelope(float[] audio, int sr) => TrackAudit.Envelope(audio, (int)(sr * FrameMs / 1000.0), 1.0);

    /// <summary>AudioBrain.probe_tail: how long the sound before <paramref name="at"/> takes to decay (A07).</summary>
    public static Dictionary<string, object?> ProbeTail(float[] envFull, double at, IReadOnlyList<object?> matrix, double span = 0.60)
    {
        int endFrame = (int)Math.Round(at * 1000.0 / FrameMs, MidpointRounding.ToEven);
        int startFrame = Math.Max(0, endFrame - (int)(span * 1000.0 / FrameMs));
        int stop = Math.Min(envFull.Length, Math.Max(endFrame, 0));
        float[] env = startFrame < stop ? envFull[startFrame..stop] : [];
        var row = new Dictionary<string, object?> { ["probe"] = "tail", ["brain"] = "audio", ["at"] = Py.Round(at, 3), ["clause"] = new List<object?> { "A07" } };
        if (env.Length < 4)
        {
            row["decay_ms"] = null;
            row["grade"] = null;
            row["reason"] = "near_edge";
            return row;
        }
        int peakIndex = 0;
        for (int i = 1; i < env.Length; i++)
        {
            if (env[i] > env[peakIndex])
            {
                peakIndex = i;
            }
        }
        double peakDb = env[peakIndex];
        double endDb = (env[^2] + env[^1]) / 2f;
        double drop = peakDb - endDb;
        if (drop < 6.0)
        {
            if (peakDb > Coords.SilenceDb)
            {
                Dictionary<string, object?> verdict = Coords.Judge(new Dictionary<string, object?> { ["tail_decay_ms"] = 0.0 }, matrix);
                row["decay_ms"] = 0L;
                row["drop_db"] = Py.Round(drop, 1);
                row["grade"] = "over";
                row["shape"] = "hard";
                row["row"] = verdict.GetValueOrDefault("row");
                row["severity"] = verdict.GetValueOrDefault("severity");
            }
            else
            {
                row["decay_ms"] = null;
                row["drop_db"] = Py.Round(drop, 1);
                row["grade"] = "ok";
                row["shape"] = "silent";
            }
            return row;
        }
        double target = peakDb - (Coords.TailDropRatio * drop);
        long? decay = null;
        for (int index = peakIndex; index < env.Length; index++)
        {
            if (env[index] <= target)
            {
                decay = (long)(index - peakIndex) * FrameMs;
                break;
            }
        }
        decay ??= (long)(env.Length - 1 - peakIndex) * FrameMs;
        string shape = decay < Coords.TailHardMs ? "hard" : decay >= Coords.TailNaturalMs ? "natural" : "tight";
        Dictionary<string, object?> judged = Coords.Judge(new Dictionary<string, object?> { ["tail_decay_ms"] = (double)decay.Value }, matrix);
        row["decay_ms"] = decay.Value;
        row["drop_db"] = Py.Round(drop, 1);
        row["grade"] = judged.GetValueOrDefault("severity") as string == "P0" ? "over" : "ok";
        row["shape"] = shape;
        row["row"] = judged.GetValueOrDefault("row");
        row["severity"] = judged.GetValueOrDefault("severity");
        return row;
    }

    /// <summary>AudioBrain.probe_seam: one rendered cut — both channels, the three axes and the tail.</summary>
    public static Dictionary<string, object?> ProbeSeam(float[] audio, float[] envFull, int sr, double at, IReadOnlyList<object?> matrix)
    {
        Dictionary<string, object?> axes = SeamPicker.SeamAxes(audio, at, at, sr);
        double leftDb = SeamPicker.SideDb(audio, at, true, sr), rightDb = SeamPicker.SideDb(audio, at, false, sr);
        bool leftSilent = leftDb <= Coords.SilenceDb, rightSilent = rightDb <= Coords.SilenceDb;
        var state = new Dictionary<string, object?>
        {
            ["energy_gap_db"] = axes["energy_db"], ["tone_gap_hz"] = axes["tone_hz"], ["shape_rms_db"] = axes["shape_db"],
        };
        Dictionary<string, object?> tail = ProbeTail(envFull, at, matrix);
        bool chopped = tail.GetValueOrDefault("shape") as string == "hard"
                       && (rightDb <= Coords.SilenceDb || rightDb <= leftDb - Coords.TailChopDb);
        if (chopped && tail.GetValueOrDefault("decay_ms") is long decay)
        {
            state["tail_decay_ms"] = (double)decay;
        }
        return new Dictionary<string, object?>
        {
            ["probe"] = "pair", ["brain"] = "audio", ["kind"] = "seam_channels",
            ["left"] = Py.Round(at, 3), ["right"] = Py.Round(at, 3), ["removed_s"] = 0.0,
            ["values"] = state,
            ["channels"] = new Dictionary<string, object?>
            {
                ["left"] = new Dictionary<string, object?> { ["db"] = Py.Round(leftDb, 1), ["tone_hz"] = Py.Round(SeamPicker.SideTone(audio, at, true, sr), 0), ["silent"] = leftSilent },
                ["right"] = new Dictionary<string, object?> { ["db"] = Py.Round(rightDb, 1), ["tone_hz"] = Py.Round(SeamPicker.SideTone(audio, at, false, sr), 0), ["silent"] = rightSilent },
            },
            ["clause"] = new List<object?> { "E03" },
            ["tail_ms"] = tail.GetValueOrDefault("decay_ms"), ["tail_shape"] = tail.GetValueOrDefault("shape"),
            ["tail_grade"] = tail.GetValueOrDefault("grade"), ["tail_chopped"] = chopped,
            ["schema_version"] = 1L, ["win_ms"] = 20L, ["track"] = 0L,
        };
    }

    /// <summary>decision.judge: the probe's grade and the most severe matrix row it triggers.</summary>
    public static Dictionary<string, object?> Judge(Dictionary<string, object?> probe, IReadOnlyList<object?> matrix)
    {
        var values = new Dictionary<string, object?>((Dictionary<string, object?>)probe["values"]!);
        var channels = (Dictionary<string, object?>)probe["channels"]!;
        bool leftSilent = ((Dictionary<string, object?>)channels["left"]!)["silent"] is true;
        bool rightSilent = ((Dictionary<string, object?>)channels["right"]!)["silent"] is true;
        var (grade, note) = Coords.GradeSeam(values["energy_gap_db"], values["tone_gap_hz"], values["shape_rms_db"], leftSilent, rightSilent);
        var state = new Dictionary<string, object?>(values)
        {
            ["left_silent"] = leftSilent, ["right_silent"] = rightSilent, ["axes_grade"] = grade,
        };
        if (probe.GetValueOrDefault("tail_chopped") is true && probe.GetValueOrDefault("tail_ms") is long tailMs)
        {
            state["tail_decay_ms"] = (double)tailMs;
        }
        Dictionary<string, object?> verdict = Coords.Judge(state, matrix);
        if (verdict.GetValueOrDefault("severity") as string == "P0")
        {
            grade = "over";
        }
        return new Dictionary<string, object?>
        {
            ["grade"] = grade, ["note"] = note, ["row"] = verdict.GetValueOrDefault("row"), ["severity"] = verdict.GetValueOrDefault("severity"),
            ["action"] = verdict.GetValueOrDefault("action"), ["compares"] = verdict.GetValueOrDefault("compares") ?? new List<object?>(),
            ["pause_edge"] = leftSilent || rightSilent,
        };
    }

    /// <summary>seam_picker.normal_jump_stats: the film's own 50 ms level jumps (mean, P90, max).</summary>
    public static Dictionary<string, object?> NormalJumpStats(float[] audio, int sr)
    {
        float[] env = TrackAudit.Envelope(audio, sr, 0.05);
        if (env.Length < 2)
        {
            return new Dictionary<string, object?> { ["mean"] = 0.0, ["p90"] = 0.0, ["max"] = 0.0 };
        }
        var d = new float[env.Length - 1];
        for (int i = 0; i < d.Length; i++)
        {
            d[i] = MathF.Abs(env[i + 1] - env[i]);
        }
        float mean = NumpyMath.PairwiseSum(d) / d.Length;
        float[] sorted = d.Order().ToArray();
        double index = Coords.JumpPercentile / 100.0 * (sorted.Length - 1);
        int lo = (int)Math.Floor(index);
        int hi = Math.Min(lo + 1, sorted.Length - 1);
        double t = index - lo;
        float a = sorted[lo], b = sorted[hi];
        double diff = (float)(b - a);
        double p90 = t >= 0.5 ? b - (diff * (1 - t)) : a + (diff * t);
        return new Dictionary<string, object?>
        {
            ["mean"] = Py.Round(mean, 1), ["p90"] = Py.Round(p90, 1), ["max"] = Py.Round(d.Max(), 1),
        };
    }

    private static double PercentileIndex(List<double> values, double q)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }
        List<double> ordered = values.Order().ToList();
        int index = Math.Max(0, Math.Min(ordered.Count - 1, (int)Math.Round(q / 100.0 * (ordered.Count - 1), MidpointRounding.ToEven)));
        return ordered[index];
    }

    /// <summary>_percentile: the nearest-rank value (Python round of q·(n−1)).</summary>
    public static double Percentile(IEnumerable<double> values, double q) => PercentileIndex(values.ToList(), q);

    private static double D(object? value) => PyObj.Float(value) ?? 0.0;

    /// <summary>seam_row: one seam's receipt.</summary>
    public static Dictionary<string, object?> SeamRow(float[] audio, float[] envFull, int sr, double at, double? p90Db, IReadOnlyList<object?> matrix)
    {
        Dictionary<string, object?> probe = ProbeSeam(audio, envFull, sr, at, matrix);
        var values = (Dictionary<string, object?>)probe["values"]!;
        double jump = Py.Max(Math.Abs(D(values["energy_gap_db"])), Math.Abs(D(values["shape_rms_db"])));
        Dictionary<string, object?> verdict = Judge(probe, matrix);
        string? relative = null;
        if (p90Db is double p && p != 0)
        {
            relative = verdict["pause_edge"] is true ? "ok" : jump <= p ? "ok" : "over";
        }
        var (color, label) = ColorOf(verdict["grade"] as string);
        var channels = (Dictionary<string, object?>)probe["channels"]!;
        return new Dictionary<string, object?>
        {
            ["at"] = Py.Round(at, 2), ["brain"] = probe["brain"], ["color"] = color, ["label"] = label,
            ["energy_gap_db"] = values["energy_gap_db"],
            ["left_db"] = probe.GetValueOrDefault("left_db"), ["right_db"] = probe.GetValueOrDefault("right_db"),
            ["tone_gap_hz"] = values["tone_gap_hz"], ["shape_rms_db"] = values["shape_rms_db"],
            ["jump_db"] = Py.Round(jump, 1), ["relative_grade"] = relative, ["relative_over"] = relative == "over",
            ["pause_edge"] = verdict["pause_edge"], ["pause_note"] = verdict["note"], ["grade"] = verdict["grade"],
            ["row"] = PyObj.Truthy(verdict["row"]) ? verdict["row"] : "M?", ["severity"] = verdict["severity"],
            ["compares"] = verdict["compares"] ?? new List<object?>(),
            ["tail_ms"] = probe["tail_ms"], ["tail_shape"] = probe["tail_shape"], ["tail_grade"] = probe["tail_grade"],
            ["tail_chopped"] = probe["tail_chopped"] is true, ["is_red"] = color == "red", ["is_gray"] = color == "gray",
        };
    }

    private static double Ratio(long part, long total) => total > 0 ? Py.Round(part / (double)total, 3) : 0.0;

    /// <summary>build: every seam of the rendered film (0.4 s away from its ends), the summary and standards.</summary>
    public static Dictionary<string, object?> Build(string film, float[] audio, int sr, IEnumerable<double> seams, IReadOnlyList<object?> matrix,
        Dictionary<string, object?>? extra = null, CancellationToken cancel = default)
    {
        double duration = audio.Length / (double)sr;
        Dictionary<string, object?> jumpStats = NormalJumpStats(audio, sr);
        double p90 = PyObj.Truthy(jumpStats["p90"]) ? D(jumpStats["p90"]) : Coords.JumpP90Db;
        float[] env = Envelope(audio, sr);
        var rows = new List<Dictionary<string, object?>>();
        foreach (double at in seams.Where(x => 0.4 < x && x < duration - 0.4))
        {
            cancel.ThrowIfCancellationRequested();
            rows.Add(SeamRow(audio, env, sr, at, p90, matrix));
        }
        long total = rows.Count;
        long red = rows.Count(r => r["is_red"] is true);
        long gray = rows.Count(r => r["is_gray"] is true);
        long yellow = rows.Count(r => r["color"] as string == "yellow");
        long green = total - red - gray - yellow;
        long relOver = rows.Count(r => r["relative_over"] is true);
        var report = new Dictionary<string, object?>
        {
            ["schema"] = Schema, ["schema_version"] = 3L, ["spec_version"] = Coords.SpecVersion, ["brain_schema"] = 1L,
            ["film"] = Path.GetFullPath(film), ["film_seconds"] = Py.Round(duration, 1),
            ["standards"] = new Dictionary<string, object?>
            {
                ["pre_mix"] = new Dictionary<string, object?>
                {
                    ["energy_db"] = Coords.EnergyOkDb, ["tone_hz"] = Coords.ToneOkHz, ["shape_db"] = Coords.ShapeOkDb,
                    ["edge_factor"] = Coords.EdgeFactor, ["note"] = "E03 混音前严格口径（在源片人声轨上判）",
                },
                ["post_render"] = new Dictionary<string, object?>
                {
                    ["jump_p90_db"] = Py.Round(p90, 1), ["normal_mean_db"] = jumpStats["mean"], ["normal_max_db"] = jumpStats["max"],
                    ["note"] = "E03 出片前宽松口径：跳变要落在这片自己的 P90 里",
                },
            },
            ["summary"] = new Dictionary<string, object?>
            {
                ["total"] = total, ["green"] = green, ["yellow"] = yellow, ["red"] = red, ["gray"] = gray,
                ["ok"] = green, ["edge"] = yellow, ["over"] = red,
                ["ok_ratio"] = Ratio(green, total), ["over_ratio"] = Ratio(red, total), ["gray_ratio"] = Ratio(gray, total),
                ["p0"] = (long)rows.Count(r => r["severity"] as string == "P0"),
                ["hard_tail"] = (long)rows.Count(r => r["tail_chopped"] is true),
                ["strict"] = new Dictionary<string, object?>
                {
                    ["energy_ok"] = (long)rows.Count(r => D(r["energy_gap_db"]) <= Coords.EnergyOkDb),
                    ["tone_ok"] = (long)rows.Count(r => D(r["tone_gap_hz"]) <= Coords.ToneOkHz),
                    ["shape_ok"] = (long)rows.Count(r => D(r["shape_rms_db"]) <= Coords.ShapeOkDb),
                },
                ["relative"] = new Dictionary<string, object?>
                {
                    ["p90_db"] = Py.Round(p90, 1), ["over"] = relOver, ["over_ratio"] = Ratio(relOver, total), ["ok"] = total - relOver,
                },
                ["picture_over"] = 0L,
                ["p50"] = new Dictionary<string, object?>
                {
                    ["energy_db"] = Percentile(rows.Select(r => D(r["energy_gap_db"])), 50),
                    ["tone_hz"] = Percentile(rows.Select(r => D(r["tone_gap_hz"])), 50),
                    ["shape_db"] = Percentile(rows.Select(r => D(r["shape_rms_db"])), 50),
                    ["jump_db"] = Percentile(rows.Select(r => D(r["jump_db"])), 50),
                },
            },
            ["worst"] = rows.OrderBy(r => -D(r["jump_db"])).Take(10).Select(r => (object?)r).ToList(),
            ["seams"] = rows.Select(r => (object?)r).ToList(),
        };
        foreach (var (key, value) in extra ?? [])
        {
            report[key] = value;
        }
        return report;
    }

    /// <summary>_limits: the gate's tolerances, from conf/decision.json's gate (defaults 0.55 / 2 / 0.40).</summary>
    public static Dictionary<string, object?> Limits(string? home)
    {
        double relativeOver = 0.55, gray = 0.40;
        long p0 = 2;
        try
        {
            string? path = home is null ? null : Path.Combine(home, "conf", "decision.json");
            if (path is not null && File.Exists(path))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
                if (doc.RootElement.TryGetProperty("gate", out JsonElement gate) && gate.ValueKind == JsonValueKind.Object)
                {
                    if (gate.TryGetProperty("max_relative_over", out JsonElement r) && r.ValueKind == JsonValueKind.Number)
                    {
                        relativeOver = r.GetDouble();
                    }
                    if (gate.TryGetProperty("max_p0", out JsonElement p) && p.ValueKind == JsonValueKind.Number)
                    {
                        p0 = (long)Math.Truncate(p.GetDouble());
                    }
                    if (gate.TryGetProperty("max_gray_ratio", out JsonElement g) && g.ValueKind == JsonValueKind.Number)
                    {
                        gray = g.GetDouble();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new Dictionary<string, object?> { ["relative_over"] = relativeOver, ["p0"] = p0, ["gray"] = gray, ["strict_over"] = 0.60 };
    }

    /// <summary>verdict: the delivery gate — P0 count, relative over-ratio and unreadable share; the strict axes are only recorded.</summary>
    public static Dictionary<string, object?> Verdict(Dictionary<string, object?> report, Dictionary<string, object?> limits,
        IReadOnlyDictionary<string, object?>? overrides = null)
    {
        limits = new Dictionary<string, object?>(limits);
        var alias = new Dictionary<string, string> { ["max_over_ratio"] = "strict_over", ["max_p0"] = "p0", ["max_gray"] = "gray", ["max_relative_over"] = "relative_over" };
        foreach (var (key, value) in overrides ?? new Dictionary<string, object?>())
        {
            string target = alias.GetValueOrDefault(key, key);
            if (limits.ContainsKey(target) && value is not null)
            {
                limits[target] = limits[target] is long ? (object)(long)Math.Truncate(D(value)) : D(value);
            }
        }
        var summary = report.GetValueOrDefault("summary") as Dictionary<string, object?> ?? [];
        var relative = summary.GetValueOrDefault("relative") as Dictionary<string, object?> ?? [];
        double relRatio = D(relative.GetValueOrDefault("over_ratio"));
        double grayRatio = D(summary.GetValueOrDefault("gray_ratio"));
        long p0 = (long)D(summary.GetValueOrDefault("p0"));
        var reasons = new List<object?>();
        long maxP0 = (long)limits["p0"]!;
        double maxRel = D(limits["relative_over"]), maxGray = D(limits["gray"]);
        if (p0 > maxP0)
        {
            reasons.Add($"P0 {p0} 处 > {maxP0}");
        }
        if (relRatio > maxRel)
        {
            reasons.Add($"相对超标 {Py.FormatFixed(relRatio * 100, 0)}% > {Py.FormatFixed(maxRel * 100, 0)}%");
        }
        if (grayRatio > maxGray)
        {
            reasons.Add($"看不清 {Py.FormatFixed(grayRatio * 100, 0)}% > {Py.FormatFixed(maxGray * 100, 0)}%");
        }
        return new Dictionary<string, object?>
        {
            ["passed"] = reasons.Count == 0, ["reasons"] = reasons, ["reason"] = string.Join("；", reasons.Select(r => (string)r!)),
            ["relative_over_ratio"] = relRatio, ["strict_over_ratio"] = D(summary.GetValueOrDefault("over_ratio")),
            ["gray_ratio"] = grayRatio, ["p0"] = p0, ["limits"] = limits,
        };
    }
}
