using SmartCut.Core.Analysis;

namespace SmartCut.Core.Editing;

/// <summary>
/// track_audit: before mixing, each selected track on its own — speech tracks for energy
/// cliffs that come straight back (a cut inside a word), the other tracks for sudden spikes
/// over their median level — so every problem belongs to one track.
/// </summary>
public static class TrackAudit
{
    private const double CliffDb = 35.0, CliffDbEdge = 45.0, SpikeDb = 20.0, SpikeDbEdge = 28.0;

    /// <summary>_env: the 20 ms dB envelope, in float32 as numpy computes it.</summary>
    public static float[] Envelope(float[] audio, int sr, double win = 0.02)
    {
        int step = Math.Max(1, (int)(sr * win));
        int n = audio.Length / step;
        var env = new float[n];
        var squares = new float[step];
        for (int k = 0; k < n; k++)
        {
            for (int i = 0; i < step; i++)
            {
                float v = audio[(k * step) + i];
                squares[i] = v * v;
            }
            float mean = NumpyMath.PairwiseSum(squares) / step;
            float rms = MathF.Max(MathF.Sqrt(mean), 1e-9f);
            env[k] = 20f * MathF.Log10(rms);
        }
        return env;
    }

    private static string Grade(double value, double ok, double edge)
    {
        double v = Math.Abs(value);
        return v <= ok ? "ok" : v <= edge ? "edge" : "over";
    }

    private static string Name(int track) => $"第{track + 1}条";

    /// <summary>audit_speech_track: drops of more than 35 dB in 20 ms that come back within 0.6 s, inside the kept spans.</summary>
    public static List<Dictionary<string, object?>> AuditSpeech(float[] audio, int sr, int track, IReadOnlyList<(double Start, double End)>? keep)
    {
        var findings = new List<Dictionary<string, object?>>();
        if (audio.Length < sr / 2)
        {
            return findings;
        }
        const double Win = 0.02;
        float[] env = Envelope(audio, sr, Win);
        if (env.Length < 3)
        {
            return findings;
        }
        for (int k = 1; k < env.Length - 1; k++)
        {
            double drop = -(double)(env[k + 1] - env[k]);
            if (drop <= CliffDb)
            {
                continue;
            }
            string g = Grade(drop, CliffDb, CliffDbEdge);
            double at = Py.Round(k * Win, 2);
            int first = k + 1, last = Math.Min(env.Length, k + 30);
            if (last <= first)
            {
                continue;
            }
            float peakBack = float.MinValue;
            for (int i = first; i < last; i++)
            {
                peakBack = MathF.Max(peakBack, env[i]);
            }
            if (peakBack < env[k - 1] - 10.0f)
            {
                continue;
            }
            if (keep is { Count: > 0 } && !keep.Any(s => s.Start - 0.05 <= at && at <= s.End + 0.05))
            {
                continue;
            }
            findings.Add(new Dictionary<string, object?>
            {
                ["track"] = (long)track, ["track_name"] = Name(track), ["kind"] = "speech", ["problem"] = "能量断崖",
                ["at"] = at, ["duration"] = Py.Round(Win * 2, 2), ["severity"] = g == "over" ? "critical" : "major", ["grade"] = g,
                ["drop_db"] = Py.Round(drop, 1),
                ["suggest"] = $"这处掉 {Py.FormatFixed(drop, 0)}dB 后马上又有声，是切过的痕迹；检查出点是否落在字中间",
                ["confidence"] = 0.85,
            });
        }
        return findings;
    }

    /// <summary>audit_other_track: runs more than 20 dB above the track's median envelope.</summary>
    public static List<Dictionary<string, object?>> AuditOther(float[] audio, int sr, int track)
    {
        var findings = new List<Dictionary<string, object?>>();
        if (audio.Length < sr / 2)
        {
            return findings;
        }
        const double Win = 0.02;
        float[] env = Envelope(audio, sr, Win);
        if (env.Length < 3)
        {
            return findings;
        }
        float[] sorted = (float[])env.Clone();
        Array.Sort(sorted);
        double median = sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
            : (double)((sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2f);
        int k = 0;
        while (k < env.Length)
        {
            double rise = env[k] - median;
            if (rise <= SpikeDb)
            {
                k++;
                continue;
            }
            int start = k;
            // env[k] - base runs in float32 (numpy's weak Python float).
            while (k < env.Length && env[k] - (float)median > SpikeDb * 0.6)
            {
                k++;
            }
            double dur = (k - start) * Win;
            if (dur < 0.02)
            {
                continue;
            }
            string g = Grade(rise, SpikeDb, SpikeDbEdge);
            findings.Add(new Dictionary<string, object?>
            {
                ["track"] = (long)track, ["track_name"] = Name(track), ["kind"] = "other", ["problem"] = "突兀尖峰",
                ["at"] = Py.Round(start * Win, 2), ["duration"] = Py.Round(dur, 2), ["severity"] = g == "over" ? "major" : "minor",
                ["grade"] = g, ["rise_db"] = Py.Round(rise, 1),
                ["suggest"] = $"比这条轨的中位数高 {Py.FormatFixed(rise, 0)}dB，确认是不是多余音效",
                ["confidence"] = 0.7,
            });
        }
        return findings;
    }

    /// <summary>
    /// audit: every track of <paramref name="trackKinds"/> (keys are track numbers as text) on
    /// its own, read whole through <paramref name="readTrack"/>; at most the 10 deepest cliffs
    /// per speech track and 8 spikes per other track. A failed read becomes a finding.
    /// </summary>
    public static List<Dictionary<string, object?>> Audit(Dictionary<string, object?> trackKinds, IReadOnlyList<(double Start, double End)>? spans,
        Func<int, (float[] Samples, int SampleRate)> readTrack)
    {
        var output = new List<Dictionary<string, object?>>();
        var items = new List<(int Track, object? Info)>();
        foreach (var (key, value) in trackKinds)
        {
            if (int.TryParse(key.Trim(), out int track))
            {
                items.Add((track, value));
            }
        }
        foreach (var (track, info) in items.OrderBy(i => i.Track))
        {
            object? kindValue = (info as Dictionary<string, object?>)?.GetValueOrDefault("kind", "unknown") ?? "unknown";
            string kind = PyObj.Str(kindValue);
            try
            {
                // Every listed track is read, as Python reads it before looking at the kind.
                var (samples, sr) = readTrack(track);
                if (kind == "speech")
                {
                    var rows = AuditSpeech(samples, sr, track, spans);
                    output.AddRange(rows.OrderBy(r => -(double)r["drop_db"]!).Take(10));
                }
                else if (kind is "other" or "dense")
                {
                    // Python sorts on a "rank" no row has: every key is 0, so the order stays.
                    output.AddRange(AuditOther(samples, sr, track).Take(8));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                output.Add(new Dictionary<string, object?>
                {
                    ["track"] = (long)track, ["track_name"] = Name(track), ["kind"] = kindValue, ["problem"] = "审核失败",
                    ["at"] = 0L, ["duration"] = 0L, ["severity"] = "minor", ["suggest"] = PyStr.Head(ex.Message, 80), ["confidence"] = 0L,
                });
            }
        }
        return output;
    }

    /// <summary>summarize: counts per track name and per problem, and the critical count.</summary>
    public static Dictionary<string, object?> Summarize(IReadOnlyList<Dictionary<string, object?>> findings)
    {
        var byTrack = new Dictionary<string, object?>();
        var byKind = new Dictionary<string, object?>();
        long critical = 0;
        foreach (Dictionary<string, object?> f in findings)
        {
            string track = PyObj.Str(f.GetValueOrDefault("track_name"));
            string kind = PyObj.Str(f.GetValueOrDefault("problem"));
            byTrack[track] = (byTrack.GetValueOrDefault(track) as long? ?? 0) + 1;
            byKind[kind] = (byKind.GetValueOrDefault(kind) as long? ?? 0) + 1;
            if (f.GetValueOrDefault("severity") as string == "critical")
            {
                critical++;
            }
        }
        return new Dictionary<string, object?>
        {
            ["count"] = (long)findings.Count, ["by_track"] = byTrack, ["by_kind"] = byKind, ["critical"] = critical,
        };
    }
}

/// <summary>paragraph_qc: after cutting, does every chapter still tell its story — kept share, cross-chapter seams, jumps, vanished chapters.</summary>
public static class ParagraphQc
{
    private const double KeepLow = 0.30, KeepHigh = 0.85;
    private const int MaxSilentChapters = 1;

    private static double Overlap(double a1, double a2, double b1, double b2) => Py.Max(0.0, Py.Min(a2, b2) - Py.Max(a1, b1));

    private static double Num(Dictionary<string, object?> section, string key) =>
        PyObj.Truthy(section.GetValueOrDefault(key)) ? PyObj.Float(section[key]) ?? 0.0 : 0.0;

    private static string Title(Dictionary<string, object?> section, int length) =>
        PyStr.Head(PyObj.Truthy(section.GetValueOrDefault("title")) ? PyObj.Str(section["title"]) : "", length);

    public static Dictionary<string, object?> Summarize(IReadOnlyList<object?> sectionsRaw, IReadOnlyList<Interval> spans)
    {
        var sections = sectionsRaw.Select(s => s as Dictionary<string, object?> ?? []).ToList();
        var rows = new List<Dictionary<string, object?>>();
        for (int index = 0; index < sections.Count; index++)
        {
            Dictionary<string, object?> sec = sections[index];
            double start = Num(sec, "start"), end = Num(sec, "end"), total = end - start;
            if (total < 20.0)
            {
                continue;
            }
            double kept = Py.Sum(spans.Select(s => Overlap(start, end, s.Start, s.End)));
            double ratio = total > 0 ? kept / total : 0.0;
            rows.Add(new Dictionary<string, object?>
            {
                ["index"] = (long)(index + 1), ["title"] = Title(sec, 24), ["start"] = Py.Round(start, 1), ["end"] = Py.Round(end, 1),
                ["total"] = Py.Round(total, 1), ["kept"] = Py.Round(kept, 1), ["ratio"] = Py.Round(ratio, 3),
                ["verdict"] = ratio < KeepLow ? "讲不完" : ratio >= KeepHigh ? "基本没删" : "正常",
            });
        }
        (long, string) ChapterOf(double t)
        {
            for (int index = 0; index < sections.Count; index++)
            {
                if (Num(sections[index], "start") <= t && t < Num(sections[index], "end"))
                {
                    return (index + 1, Title(sections[index], 20));
                }
            }
            return (0, "");
        }
        var seams = new List<object?>();
        for (int i = 0; i + 1 < spans.Count; i++)
        {
            double left = spans[i].End, right = spans[i + 1].Start;
            var (aId, aTitle) = ChapterOf(left);
            var (bId, bTitle) = ChapterOf(right);
            if (aId != 0 && bId != 0 && aId != bId)
            {
                seams.Add(new Dictionary<string, object?>
                {
                    ["seam"] = (long)(i + 1), ["from_chapter"] = aId, ["from_title"] = aTitle, ["to_chapter"] = bId, ["to_title"] = bTitle,
                    ["source_gap"] = Py.Round(right - left, 1),
                });
            }
        }
        var jumps = new List<object?>();
        for (int index = 0; index < sections.Count; index++)
        {
            double start = Num(sections[index], "start"), end = Num(sections[index], "end");
            var inside = spans.Where(s => s.End > start && s.Start < end).OrderBy(s => s.Start).ThenBy(s => s.End).ToList();
            var found = new List<Dictionary<string, object?>>();
            for (int k = 0; k + 1 < inside.Count; k++)
            {
                double gap = inside[k + 1].Start - inside[k].End;
                if (gap >= 25.0)
                {
                    found.Add(new Dictionary<string, object?>
                    {
                        ["after"] = Py.Round(inside[k].End, 1), ["before"] = Py.Round(inside[k + 1].Start, 1), ["gap"] = Py.Round(gap, 1),
                    });
                }
            }
            if (found.Count > 0)
            {
                jumps.Add(new Dictionary<string, object?>
                {
                    ["index"] = (long)(index + 1), ["title"] = Title(sections[index], 24), ["jumps"] = found.Select(f => (object?)f).ToList(),
                    ["biggest"] = found.Max(f => (double)f["gap"]!),
                });
            }
        }
        var gone = rows.Where(r => (double)r["total"]! >= 20.0 && (double)r["ratio"]! < 0.05).ToList();
        var thin = rows.Where(r => (string)r["verdict"]! == "讲不完").ToList();
        return new Dictionary<string, object?>
        {
            ["chapters"] = rows.Select(r => (object?)r).ToList(), ["cross_seams"] = seams, ["jumps"] = jumps,
            ["vanished"] = gone.Select(r => (object?)r).ToList(), ["thin"] = thin.Select(r => (object?)r).ToList(),
            ["ok"] = gone.Count == 0 && thin.Count <= MaxSilentChapters,
        };
    }
}
