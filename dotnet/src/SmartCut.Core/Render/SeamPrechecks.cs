using SmartCut.Core.Analysis;

namespace SmartCut.Core.Render;

/// <summary>What the render seam prechecks found: sound glue and chapter cards per seam, tone EQ per piece.</summary>
public sealed record SeamPrecheckResult(
    IReadOnlyDictionary<int, double> Glue,
    IReadOnlyDictionary<int, double> Cards,
    IReadOnlyDictionary<int, (double Head, double Tail)> Tone)
{
    public static readonly SeamPrecheckResult Empty = new(
        new Dictionary<int, double>(), new Dictionary<int, double>(), new Dictionary<int, (double, double)>());
}

/// <summary>
/// autocut._render_seam_prechecks: before rendering, listen to both sides of every seam on the
/// first selected track. A big jump in the 80–800 Hz background asks for a chapter card or a
/// short sound crossfade (glue); a big difference in high-frequency share asks for a shelf EQ
/// on the piece ends so the two sides meet in the middle.
/// </summary>
public static class SeamPrechecks
{
    private const int Rate = 16000;

    /// <summary>
    /// <paramref name="work"/> are the kept spans, <paramref name="seamKinds"/> the judged kind
    /// per seam index, <paramref name="read"/> returns PCM (start, duration) from the track,
    /// <paramref name="words"/> the (start, end) of every evidence word.
    /// </summary>
    public static SeamPrecheckResult Run(
        IReadOnlyList<Interval> work,
        IReadOnlyDictionary<int, string> seamKinds,
        IReadOnlyDictionary<string, object?> transition,
        IReadOnlyDictionary<string, object?> render,
        Func<double, double, float[]> read,
        IReadOnlyList<Interval> words,
        Action<string> log)
    {
        double glueSeconds = Transitions.NumberOr(transition, "audio_glue", 0.15, 0.0);
        double cardSeconds = Transitions.NumberOr(transition, "chapter_card", 0.0, 0.0);
        double cardGap = Transitions.Number(transition, "chapter_card_gap", 20.0);
        bool checkBand = glueSeconds > 0.02 || cardSeconds > 0.05;
        bool checkTone = PyObj.Truthy(render.TryGetValue("seam_tone_align", out object? align) ? align : true);
        var glue = new Dictionary<int, double>();
        var cards = new Dictionary<int, double>();
        var tone = new Dictionary<int, (double Head, double Tail)>();
        if (work.Count <= 1 || !(checkBand || checkTone))
        {
            return new SeamPrecheckResult(glue, cards, tone);
        }

        if (checkBand)
        {
            try
            {
                List<Interval> sorted = words.OrderBy(w => w.Start).ThenBy(w => w.End).ToList();
                double TailGap(double end)
                {
                    double last = 0.0;
                    foreach (Interval word in sorted)
                    {
                        if (word.End <= end + 1e-6 && word.End > last)
                        {
                            last = word.End;
                        }
                    }
                    return last > 0 ? Py.Max(0.0, end - last) : end;
                }

                for (int position = 0; position + 1 < work.Count; position++)
                {
                    double end = work[position].End, nextStart = work[position + 1].Start;
                    double gap = Math.Abs(Band(read(end - 0.30, 0.30)) - Band(read(nextStart, 0.30)));
                    if (cardSeconds > 0.05 && gap >= cardGap)
                    {
                        cards[position] = cardSeconds;
                    }
                    else if (glueSeconds > 0.02 && gap > 6.0
                             && seamKinds.TryGetValue(position, out string? kind) && kind == "cut")
                    {
                        double duration = Py.Min(glueSeconds, TailGap(end));
                        if (duration >= 0.06)
                        {
                            glue[position] = duration;
                        }
                    }
                }
                if (cards.Count > 0)
                {
                    log($"章节卡：{cards.Count} 处接缝背景声差 ≥{Py.FormatFixed(cardGap, 0)} dB，改成分段处理（{Py.FormatFixed(cardSeconds, 1)} 秒黑场）");
                }
                if (glue.Count > 0)
                {
                    log($"声音胶合：{glue.Count} 处接缝背景声差异大，交叉混合 150 毫秒");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log("声音胶合/章节卡预判跳过：" + Cut(ex.Message, 80));
            }
        }

        if (checkTone)
        {
            try
            {
                double window = Transitions.NumberOr(render, "seam_tone_window", 0.25, 0.25);
                double HighFrequency(double start, double end)
                {
                    float[] samples = read(start, Py.Max(0.05, end - start));
                    if (samples.Length < 512)
                    {
                        return 0.0;
                    }
                    const int step = 800;
                    double peak = 0.0;
                    for (int first = 0; first < Math.Max(1, samples.Length - step); first += step)
                    {
                        int size = Math.Min(step, samples.Length - first);
                        if (size < 128)
                        {
                            break;
                        }
                        double[] spec = Spectrum.WindowedMagnitudes(samples.AsSpan(first, size));
                        double[] freq = Spectrum.RfftFreq(size, Rate);
                        double total = 0.0, high = 0.0;
                        for (int k = 0; k < spec.Length; k++)
                        {
                            total += spec[k];
                            if (freq[k] > 1000.0)
                            {
                                high += spec[k];
                            }
                        }
                        peak = Py.Max(peak, high / (total + 1e-12));
                    }
                    return peak;
                }

                var pairs = new List<(int Position, double FirstHi, double NextHi, double FirstDb, double NextDb)>();
                for (int position = 0; position + 1 < work.Count; position++)
                {
                    Interval first = work[position], next = work[position + 1];
                    if (first.End - first.Start < 0.5 || next.End - next.Start < 0.5)
                    {
                        continue;
                    }
                    double firstHi = HighFrequency(first.End - window, first.End);
                    double nextHi = HighFrequency(next.Start, next.Start + window);
                    if (firstHi < 0.06 && nextHi < 0.06)
                    {
                        continue;
                    }
                    double middle = (firstHi + nextHi) / 2.0;
                    if (Math.Abs(firstHi - nextHi) < 0.20)
                    {
                        continue;
                    }
                    double firstDb = Py.Max(-18.0, Py.Min(6.0, (middle - firstHi) * 60.0));
                    double nextDb = Py.Max(-18.0, Py.Min(6.0, (middle - nextHi) * 60.0));
                    (double Head, double Tail) slot = tone.TryGetValue(position, out var current) ? current : (0.0, 0.0);
                    slot.Tail = Py.Round(slot.Tail != 0 ? Py.Min(slot.Tail, firstDb) : firstDb, 1);
                    tone[position] = slot;
                    (double Head, double Tail) nextSlot = tone.TryGetValue(position + 1, out var following) ? following : (0.0, 0.0);
                    nextSlot.Head = Py.Round(nextSlot.Head != 0 ? Py.Min(nextSlot.Head, nextDb) : nextDb, 1);
                    tone[position + 1] = nextSlot;
                    pairs.Add((position + 1, firstHi, nextHi, firstDb, nextDb));
                }
                if (pairs.Count > 0)
                {
                    log($"接缝音色对齐：{pairs.Count} 处硬切两端差别大，已按中间值调整 EQ");
                    foreach (var (position, firstHi, nextHi, firstDb, nextDb) in pairs.Take(4))
                    {
                        log($"   接缝{position}：高频 {Py.FormatFixed(firstHi, 2)} → {Py.FormatFixed(nextHi, 2)}，两端调 {Signed(firstDb)} / {Signed(nextDb)} dB");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log("接缝音色对齐跳过：" + Cut(ex.Message, 80));
            }
        }
        return new SeamPrecheckResult(glue, cards, tone);
    }

    /// <summary>The 80–800 Hz level of a window in dB (mean windowed magnitude); -120 for under 256 samples.</summary>
    public static double Band(float[] samples)
    {
        if (samples.Length < 256)
        {
            return -120.0;
        }
        double[] spec = Spectrum.WindowedMagnitudes(samples);
        double[] freq = Spectrum.RfftFreq(samples.Length, Rate);
        double sum = 0.0;
        int count = 0;
        for (int k = 0; k < spec.Length; k++)
        {
            if (freq[k] >= 80.0 && freq[k] <= 800.0)
            {
                sum += spec[k];
                count++;
            }
        }
        if (count == 0)
        {
            return -120.0;
        }
        return 20 * Math.Log10(Py.Max(sum / count, 1e-9));
    }

    /// <summary>"%+.1f".</summary>
    private static string Signed(double value)
    {
        string text = Py.FormatFixed(value, 1);
        return text.StartsWith('-') ? text : "+" + text;
    }

    private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;
}
