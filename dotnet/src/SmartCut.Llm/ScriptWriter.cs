using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Llm;

/// <summary>What ScriptWriter.Build did: the chapter count (0: nothing written) and whether the index changed.</summary>
public sealed record ScriptResult(int Sections, bool IndexChanged);

/// <summary>
/// script_writer (the "编剧" role): read the whole recording first, then outline it, and only
/// then cut. The read pass shows the model the source timeline in batches of complete events
/// and gets a summary, an importance and the key sentences of each; the plan pass turns those
/// summaries into chapters with a keep/trim advice and one main line. The result is the
/// "script" of the index, which the editor and the reviewers follow.
/// </summary>
public static partial class ScriptWriter
{
    public const int ReadBodyMaxChars = 2600;
    public const int ReadBodyMaxTokens = 2400;
    public const int ReadSplitDepth = 8;

    public const string SysRead = "你是资深游戏实况编导。输入是一条按绝对源时间展开的事件流，不是按文字"
        + "数组排列的文章。必须先按 t 起止、停顿、重叠和声音状态理解先后关系，再把"
        + "文本当作该时间区间的一层证据。要判断这一段在讲什么、有多重要。只按格式输出。";

    /// <summary>PROMPT_READ up to its %s: the event lines follow.</summary>
    public const string PromptRead = "下面是实况源片的一段时间轴事件。U 是带台词的区间，G 是没有检测到台词的\n"
        + "真实区间（不代表静音，可能仍有游戏声/音乐/音效）。t 是绝对源时间，d 是持续时长，\n"
        + "gap/ov 是与前后事件的空隙或重叠。事件在文字意义上相邻，不代表播放时间上连续；必须以 t 为准。\n"
        + "\n"
        + "画面值越大表示画面变化越剧烈（造机器、战斗、爆炸），音量越大表示说得越激动。\n"
        + "\n"
        + "请概括这一段：\n"
        + "1. 这一段主要在干什么（不超过 25 字）\n"
        + "2. 重要度 1-5（5=关键进展或高光，1=找东西/废话）\n"
        + "3. 这一段里最关键的 U 事件 ID（最多 3 个，不要填写秒数）\n"
        + "\n"
        + "输出格式固定三行：\n"
        + "摘要：xxx\n"
        + "重要度：4\n"
        + "关键：U0012,U0013,U0040\n"
        + "\n"
        + "时间轴事件：\n";

    public const string SysPlan = "你是资深游戏实况编导。根据分段摘要，写这期视频的剧本大纲。"
        + "只按格式输出。";

    /// <summary>PROMPT_PLAN in three parts: before {level_rule}, between it and {body}, and after.</summary>
    public const string PromptPlanHead = "下面是同一期实况各时间轴段的摘要。B 是稳定段落 ID，t 是绝对源时间。\n"
        + "段落出现于文字中的先后不能覆盖 t 的真实先后；章节只能引用已有 B 边界。\n"
        + "\n"
        + "当前剪辑力度要求：\n";

    public const string PromptPlanMiddle = "\n"
        + "\n"
        + "请把它整理成这期视频的剧本：合并成 4-8 个章节，每章给一个标题，\n"
        + "并说明这一章保留多少内容（全部保留 / 只留关键 / 可以大幅删减）。\n"
        + "\n"
        + "输出格式，一章一行：\n"
        + "章节编号|开始段Bxxx|结束段Bxxx|标题|取舍建议\n"
        + "\n"
        + "例：1|B001|B003|找到资源并完成第一台机器|全部保留\n"
        + "\n"
        + "最后再加一行总结：整期主线是什么（不超过 40 字），以「主线：」开头。\n"
        + "\n"
        + "时间轴段摘要：\n";

    public const string PromptPlanTail = "\n"
        + "\n"
        + "只输出上述格式。";

    public static readonly IReadOnlyDictionary<string, string> LevelRules = new Dictionary<string, string>
    {
        ["light"] = "轻度：剧本要保留完整上下文和各章过程，只把明显重复、失败重录、"
            + "纯等待标成可删；不要为了缩时长合并掉剧情步骤。",
        ["medium"] = "中度：每章必须写清目标、主要过程、结果和到下一章的过渡；"
            + "可以删重复铺垫和弱支线，但主线过程要完整。",
        ["heavy"] = "重度：目标是最短完整故事链，不是单纯最短时长。每个主体章节都必须"
            + "包含目标、关键过程、结果/评价和过渡；优先删重复、等待和支线，"
            + "不得为了压时长删掉因果链中间步骤。",
    };

    private static string F(double value, int digits) => Py.FormatFixed(value, digits);

    private static string D(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> Map(object? value) => value as Dictionary<string, object?> ?? new Dictionary<string, object?>();

    private static long Int(object? value) => PyObj.Float(value) is double number ? (long)Math.Truncate(number) : 0;

    /// <summary>_ts: seconds as MM:SS for the script file; "?" where the value is no number.</summary>
    public static string Ts(object? seconds)
    {
        if (PyObj.Float(seconds) is not double value || !double.IsFinite(value))
        {
            return "?";
        }
        long t = (long)Math.Truncate(value);
        long minutes = (long)Math.Floor(t / 60.0);
        long rest = t - minutes * 60;
        return Pad2(minutes) + ":" + Pad2(rest);
    }

    /// <summary>"%02d": two characters at least, the sign included.</summary>
    private static string Pad2(long value) => D(value).PadLeft(2, '0');

    /// <summary>_source_events: the timeline the writer sees, each event labelled with its sound and picture evidence.</summary>
    public static List<SourceEvent> SourceEvents(Dictionary<string, object?> data)
    {
        object? duration = data.TryGetValue("duration_exact", out object? exact) ? exact : data.GetValueOrDefault("duration");
        List<SourceEvent> events = SourceTimeline.BuildEvents(data.GetValueOrDefault("segments"), duration, minGap: 0.35);
        foreach (SourceEvent e in events)
        {
            if (e.IsSpeech)
            {
                (double motion, double loudness) = SignalValues(data, e.SourceIndex);
                e.Audio = $"motion={F(motion, 4)};loudness_db={F(loudness, 3)}";
            }
            else
            {
                (double peak, double mean, double visual) = GapSignalValues(data, e.Start, e.End);
                e.Audio = $"gap_peak_db={F(peak, 3)};gap_mean_db={F(mean, 3)};visual_peak={F(visual, 4)}";
            }
        }
        return events;
    }

    /// <summary>_signal_values: seg_feat's [picture change, loudness] of a sentence; (0, -120) where it has none.</summary>
    internal static (double Motion, double Loudness) SignalValues(Dictionary<string, object?> data, int? sourceIndex)
    {
        IReadOnlyList<object?> feat = PyObj.Items(data.GetValueOrDefault("seg_feat"));
        if (sourceIndex is not int index || index < 0 || index >= feat.Count
            || feat[index] is not IReadOnlyList<object?> row || row.Count < 2
            || PyObj.Float(row[0]) is not double motion || PyObj.Float(row[1]) is not double loudness)
        {
            return (0.0, -120.0);
        }
        return (motion, loudness);
    }

    /// <summary>_gap_signal_values: loudest and mean second, and the largest picture change, inside a no-speech event.</summary>
    internal static (double Peak, double Mean, double Visual) GapSignalValues(Dictionary<string, object?> data, double start, double end)
    {
        Dictionary<string, object?> analysis = Map(data.GetValueOrDefault("analysis"));
        IReadOnlyList<object?> audio = PyObj.Items(analysis.GetValueOrDefault("audio_1s"));
        long left = Math.Max(0, (long)Math.Truncate(start));
        long right = Math.Min(audio.Count, Math.Max(left + 1, (long)Math.Truncate(end + 0.999)));
        var audioValues = new List<double>();
        for (long i = left; i < right; i++)
        {
            if (PyObj.Float(audio[(int)i]) is double value)
            {
                audioValues.Add(value);
            }
        }
        double peak = audioValues.Count > 0 ? audioValues.Max() : -120.0;
        double mean = audioValues.Count > 0 ? Py.Sum(audioValues) / audioValues.Count : -120.0;

        IReadOnlyList<object?> times = PyObj.Items(analysis.GetValueOrDefault("times"));
        IReadOnlyList<object?> diffs = PyObj.Items(analysis.GetValueOrDefault("diffs"));
        double? visual = null;
        for (int i = 0; i < Math.Min(times.Count, diffs.Count); i++)
        {
            if (PyObj.Float(times[i]) is double seconds && PyObj.Float(diffs[i]) is double value && start <= seconds && seconds <= end)
            {
                visual = visual is double best && !(value > best) ? best : value;
            }
        }
        return (peak, mean, visual ?? 0.0);
    }

    /// <summary>_fmt_event: one event as a line for the model, chronology first and the transcript last.</summary>
    public static string FmtEvent(Dictionary<string, object?> data, SourceEvent e)
    {
        double duration = Py.Max(0.0, e.End - e.Start);
        if (!e.IsSpeech)
        {
            (double peak, double mean, double change) = GapSignalValues(data, e.Start, e.End);
            return $"{e.EventId} | G | t={F(e.Start, 2)}-{F(e.End, 2)} | d={F(duration, 2)} | 声音峰={F(peak, 1)}dB | "
                + $"声音均值={F(mean, 1)}dB | 画面变化峰={F(change, 2)} | 无台词区（不等于静音）";
        }
        (double motion, double loudness) = SignalValues(data, e.SourceIndex);
        string visual = motion >= 6 ? "剧烈" : motion >= 2 ? "变化" : "平缓";
        string voice = loudness >= -18 ? "响" : "普通/弱";
        string text = string.Join(" ", PyText.SplitWhitespace(e.Text));
        return $"{e.EventId} | U | t={F(e.Start, 2)}-{F(e.End, 2)} | d={F(duration, 2)} | gap-={F(e.PrevGap, 2)} | ov-={F(e.PrevOverlap, 2)} | "
            + $"gap+={F(e.NextGap, 2)} | ov+={F(e.NextOverlap, 2)} | 画面={visual}({F(motion, 2)}) | 声音={voice}({F(loudness, 1)}dB) | "
            + $"文本={(text.Length > 0 ? text : "（无可用转写）")}";
    }

    /// <summary>_fmt_signals: every event line, in time order.</summary>
    public static List<string> FmtSignals(Dictionary<string, object?> data) => SourceEvents(data).Select(e => FmtEvent(data, e)).ToList();

    private static (int Ascii, int Other) CountChars(string text)
    {
        int ascii = 0, other = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (rune.Value < 128)
            {
                ascii++;
            }
            else
            {
                other++;
            }
        }
        return (ascii, other);
    }

    /// <summary>_estimate_tokens: a cautious estimate for mixed Chinese and ASCII text (one per non-ASCII character, one per four ASCII).</summary>
    public static int EstimateTokens(string? text)
    {
        (int ascii, int other) = CountChars(text ?? "");
        return other + (ascii + 3) / 4;
    }

    /// <summary>
    /// _event_batches: complete events grouped under a sentence, a character and a token budget.
    /// A leading G event stays with the speech that follows, and one oversized event is never
    /// cut. Without <paramref name="data"/> only the sentence budget applies.
    /// </summary>
    public static List<List<SourceEvent>> EventBatches(IReadOnlyList<SourceEvent> events, int maxSpeech = 50,
        Dictionary<string, object?>? data = null, int? maxChars = ReadBodyMaxChars, int? maxTokens = ReadBodyMaxTokens)
    {
        maxSpeech = Math.Max(1, maxSpeech);
        maxChars = maxChars is int chars && chars != 0 ? Math.Max(1, chars) : null;
        maxTokens = maxTokens is int tokens && tokens != 0 ? Math.Max(1, tokens) : null;
        var batches = new List<List<SourceEvent>>();
        var current = new List<SourceEvent>();
        int lines = 0, lineChars = 0, lineAscii = 0, lineOther = 0, speechCount = 0;
        foreach (SourceEvent e in events)
        {
            string line = data is not null ? FmtEvent(data, e) : "";
            (int ascii, int other) = CountChars(line);
            int length = ascii + other;
            int nextChars = lineChars + lines + length;
            // The lines joined by "\n": one more ASCII character between every two.
            int joinedTokens = lineOther + (lineAscii + Math.Max(0, lines - 1) + 3) / 4;
            int nextTokens = joinedTokens + (lines > 0 ? 1 : 0) + other + (ascii + 3) / 4;
            bool exceeds = data is not null && ((maxChars is int c && nextChars > c) || (maxTokens is int t && nextTokens > t));
            if (current.Count > 0 && speechCount > 0 && ((e.IsSpeech && speechCount >= maxSpeech) || exceeds))
            {
                batches.Add(current);
                current = [];
                lines = lineChars = lineAscii = lineOther = speechCount = 0;
            }
            current.Add(e);
            lines++;
            lineChars += length;
            lineAscii += ascii;
            lineOther += other;
            if (e.IsSpeech)
            {
                speechCount++;
            }
        }
        if (current.Count > 0)
        {
            batches.Add(current);
        }
        return batches;
    }

    /// <summary>_split_event_batch: the batch in two at its middle speech event; null when it has fewer than two.</summary>
    public static (List<SourceEvent> Left, List<SourceEvent> Right)? SplitEventBatch(IReadOnlyList<SourceEvent> events)
    {
        var speech = Enumerable.Range(0, events.Count).Where(i => events[i].IsSpeech).ToList();
        if (speech.Count < 2)
        {
            return null;
        }
        int at = speech[speech.Count / 2];
        var left = events.Take(at).ToList();
        var right = events.Skip(at).ToList();
        return left.Count == 0 || right.Count == 0 ? null : (left, right);
    }

    [GeneratedRegex(@"\bU\d{1,8}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyIdPattern();

    /// <summary>_key_ids: the U event IDs in a reply, upper case.</summary>
    public static List<string> KeyIds(string? raw) =>
        KeyIdPattern().Matches(raw ?? "").Select(m => m.Value.ToUpperInvariant()).ToList();

    private static readonly string[] ApiSizeMarkers =
    [
        "context window", "context_length", "maximum context", "context limit",
        "prompt exceeds", "prompt too long", "too many tokens", "request too large",
        "上下文过长", "超出上下文", "上下文长度超", "请求过大", "http 413",
    ];

    private static readonly string[] LocalSizeMarkers = ["context", "token", "prompt", "too long", "too large", "exceed"];

    /// <summary>
    /// _is_request_too_large: whether a failed request should be retried in two halves. An API
    /// failure must say so (an invalid "token" is a credential problem, not a size problem); the
    /// local server answers HTTP 400 or mentions the context.
    /// </summary>
    internal static bool IsRequestTooLarge(Exception error)
    {
        string message = (error.Message + " ").ToLowerInvariant();
        if (error is ApiRequestException)
        {
            return ApiSizeMarkers.Any(marker => message.Contains(marker, StringComparison.Ordinal));
        }
        if (error is HttpRequestException { StatusCode: HttpStatusCode.BadRequest })
        {
            return true;
        }
        return LocalSizeMarkers.Any(marker => message.Contains(marker, StringComparison.Ordinal));
    }

    private static ApiRequestException? ApiError(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            if (error is ApiRequestException api)
            {
                return api;
            }
        }
        return null;
    }

    /// <summary>_read_batch_with_retry: the model's reply for a batch, or for its halves when the request was too large.</summary>
    private static List<(List<SourceEvent> Events, string Raw)> ReadBatchWithRetry(IChatModel llm, Dictionary<string, object?> data,
        List<SourceEvent> events, int batchIndex, Action<string> log, CancellationToken cancel, int depth = 0)
    {
        cancel.ThrowIfCancellationRequested();
        string body = string.Join("\n", events.Select(e => FmtEvent(data, e)));
        try
        {
            return [(events, llm.Chat(SysRead, PromptRead + body, 300, 0.0, cancel))];
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var split = SplitEventBatch(events);
            if (depth < ReadSplitDepth && split is { } halves && IsRequestTooLarge(error))
            {
                log($"  第 {batchIndex} 段请求过大，自动拆为 {halves.Left.Count(e => e.IsSpeech)} + {halves.Right.Count(e => e.IsSpeech)} 句重试；{error.Message}");
                var results = ReadBatchWithRetry(llm, data, halves.Left, batchIndex, log, cancel, depth + 1);
                results.AddRange(ReadBatchWithRetry(llm, data, halves.Right, batchIndex, log, cancel, depth + 1));
                return results;
            }
            log($"  第 {batchIndex} 段失败：{error.Message}");
            if (ApiError(error) is { } api)
            {
                // A remote failure stops the run; only the local model's failures skip a batch.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(api).Throw();
            }
            return [];
        }
    }

    /// <summary>The part of a reply line after its label: after the first "：", then after the first ":".</summary>
    private static string AfterColon(string line)
    {
        int wide = line.IndexOf('：');
        string rest = wide >= 0 ? line[(wide + 1)..] : line;
        int narrow = rest.IndexOf(':');
        return narrow >= 0 ? rest[(narrow + 1)..] : rest;
    }

    private static bool IsDecimalDigit(Rune rune) => Rune.GetUnicodeCategory(rune) == UnicodeCategory.DecimalDigitNumber;

    /// <summary>re.findall(r"\d+") with int(): the runs of decimal digits (of any script) as numbers.</summary>
    private static List<BigInteger> Numbers(string text)
    {
        var numbers = new List<BigInteger>();
        BigInteger? current = null;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (IsDecimalDigit(rune))
            {
                current = (current ?? BigInteger.Zero) * 10 + (int)Rune.GetNumericValue(rune);
            }
            else if (current is { } done)
            {
                numbers.Add(done);
                current = null;
            }
        }
        if (current is { } last)
        {
            numbers.Add(last);
        }
        return numbers;
    }

    /// <summary>
    /// read_pass: the model reads the timeline batch by batch; each reply becomes a chunk
    /// (B001…) with its summary, importance 1–5 and up to three key sentences.
    /// </summary>
    public static List<Dictionary<string, object?>> ReadPass(Dictionary<string, object?> data, IChatModel llm, Action<string> log,
        CancellationToken cancel = default, int batch = 50)
    {
        int sentences = PyObj.Items(data.GetValueOrDefault("segments")).Count;
        List<SourceEvent> events = SourceEvents(data);
        var lookup = new Dictionary<string, SourceEvent>();
        foreach (SourceEvent e in events)
        {
            lookup[e.EventId] = e;
        }
        List<List<SourceEvent>> batches = EventBatches(events, batch, data);
        var chunks = new List<Dictionary<string, object?>>();
        cancel.ThrowIfCancellationRequested();
        log($"  编剧分批：{batches.Count} 段（正文最多 {ReadBodyMaxChars} 字 / 约 {ReadBodyMaxTokens} tokens）");
        int speechDone = 0;
        for (int batchIndex = 1; batchIndex <= batches.Count; batchIndex++)
        {
            cancel.ThrowIfCancellationRequested();
            List<SourceEvent> part = batches[batchIndex - 1];
            if (!part.Any(e => e.IsSpeech))
            {
                continue;
            }
            foreach ((List<SourceEvent> resolved, string raw) in ReadBatchWithRetry(llm, data, part, batchIndex, log, cancel))
            {
                cancel.ThrowIfCancellationRequested();
                List<SourceEvent> speech = resolved.Where(e => e.IsSpeech).ToList();
                var shown = resolved.Select(e => e.EventId).ToHashSet();
                // Python reads a missing 摘要 line as the number 0 and then fails on it; here it is an empty summary.
                string summary = "";
                long importance = 0;
                var keys = new List<object?>();
                var keyEventIds = new List<string>();
                foreach (string rawLine in Py.SplitLines(raw))
                {
                    string line = Py.Strip(rawLine);
                    if (line.StartsWith("摘要", StringComparison.Ordinal))
                    {
                        summary = Py.Strip(AfterColon(line));
                    }
                    else if (line.StartsWith("重要度", StringComparison.Ordinal))
                    {
                        importance = 0;
                        foreach (Rune rune in line.EnumerateRunes())
                        {
                            if (IsDecimalDigit(rune))
                            {
                                importance = (long)Rune.GetNumericValue(rune);
                                break;
                            }
                        }
                    }
                    else if (line.StartsWith("关键", StringComparison.Ordinal))
                    {
                        string body = AfterColon(line);
                        keyEventIds = KeyIds(body).Take(3).ToList();
                        foreach (string id in keyEventIds)
                        {
                            if (lookup.TryGetValue(id, out SourceEvent? e) && e.SourceIndex is int index && shown.Contains(id)
                                && !keys.Contains((long)index))
                            {
                                keys.Add((long)index);
                            }
                        }
                        // The old numbered reply counts only inside this batch: it can never name a sentence that was not shown.
                        if (keyEventIds.Count == 0)
                        {
                            foreach (BigInteger number in Numbers(body).Take(3))
                            {
                                if (number >= 1 && number <= speech.Count && speech[(int)number - 1].SourceIndex is int index)
                                {
                                    keys.Add((long)index);
                                }
                            }
                        }
                    }
                }
                long idx = chunks.Count + 1;
                chunks.Add(new Dictionary<string, object?>
                {
                    ["idx"] = idx,
                    ["start"] = resolved.Min(e => e.Start),
                    ["end"] = resolved.Max(e => e.End),
                    ["chunk_id"] = "B" + idx.ToString("000", CultureInfo.InvariantCulture),
                    ["summary"] = summary.Length > 0 ? summary : "（没读出来）",
                    ["importance"] = importance,
                    ["keys"] = keys,
                    ["key_event_ids"] = keyEventIds.Cast<object?>().ToList(),
                    ["event_ids"] = resolved.Select(e => (object?)e.EventId).ToList(),
                });
                speechDone += speech.Count;
                log($"  读片 {Math.Min(speechDone, sentences)}/{sentences}：{PyText.Slice(summary, 0, 24)}（重要度 {D(importance)}）");
            }
        }
        return chunks;
    }

    private static string ChunkId(Dictionary<string, object?> chunk) =>
        PyObj.Truthy(chunk.GetValueOrDefault("chunk_id"))
            ? PyObj.Str(chunk["chunk_id"])
            : "B" + Int(chunk.GetValueOrDefault("idx")).ToString("000", CultureInfo.InvariantCulture);

    private static double Num(Dictionary<string, object?> map, string key) => PyObj.Float(map.GetValueOrDefault(key)) ?? 0.0;

    /// <summary>str.isdigit: not empty, and every character a digit (superscripts and circled digits count).</summary>
    private static bool IsDigits(string text) =>
        text.Length > 0 && text.EnumerateRunes().All(r => CharUnicodeInfo.GetDigitValue(r.ToString(), 0) >= 0 || IsDecimalDigit(r));

    /// <summary>
    /// plan_pass: the chunk summaries become chapters. A reply line is
    /// "number|first chunk|last chunk|title|advice"; the line starting with 主线 is the main line.
    /// </summary>
    public static (List<Dictionary<string, object?>> Sections, string Mainline) PlanPass(IReadOnlyList<Dictionary<string, object?>> chunks,
        IChatModel llm, Action<string> log, CancellationToken cancel = default, string level = "medium", double? keepRatio = null)
    {
        string body = string.Join("\n", chunks.Select(c =>
            $"{ChunkId(c)} / t={F(Num(c, "start"), 2)}~{F(Num(c, "end"), 2)}秒 / d={F(Py.Max(0.0, Num(c, "end") - Num(c, "start")), 2)}秒 / "
            + $"{PyObj.Str(c.GetValueOrDefault("summary"))} / 重要度 {D(Int(c.GetValueOrDefault("importance")))}"));
        cancel.ThrowIfCancellationRequested();
        level = LevelRules.ContainsKey(level) ? level : "medium";
        string rule = LevelRules[level];
        if (keepRatio is double ratio)
        {
            rule += $"\n目标保留约 {F(ratio * 100.0, 0)}% 的有效内容；长时间无人说话的区间不计入保留比例，也不能为了凑时长保留。";
        }
        string raw = llm.Chat(SysPlan, PromptPlanHead + rule + PromptPlanMiddle + body + PromptPlanTail, 900, 0.0, cancel);
        cancel.ThrowIfCancellationRequested();

        var sections = new List<Dictionary<string, object?>>();
        string mainline = "";
        var lookup = new Dictionary<string, Dictionary<string, object?>>();
        foreach (Dictionary<string, object?> chunk in chunks)
        {
            lookup[ChunkId(chunk).ToUpperInvariant()] = chunk;
        }
        foreach (string rawLine in Py.SplitLines(raw))
        {
            string line = Py.Strip(rawLine);
            if (line.StartsWith("主线", StringComparison.Ordinal))
            {
                mainline = Py.Strip(AfterColon(line));
                continue;
            }
            string[] parts = line.Split('|', '｜').Select(Py.Strip).ToArray();
            if (parts.Length < 5 || !IsDigits(parts[0]))
            {
                continue;
            }
            double a, b;
            List<object?> sourceChunks;
            if (lookup.TryGetValue(parts[1].ToUpperInvariant(), out var first) && first.Count > 0
                && lookup.TryGetValue(parts[2].ToUpperInvariant(), out var last) && last.Count > 0)
            {
                if (Int(first.GetValueOrDefault("idx")) > Int(last.GetValueOrDefault("idx")))
                {
                    (first, last) = (last, first);
                }
                a = Num(first, "start");
                b = Num(last, "end");
                long from = Int(first.GetValueOrDefault("idx")), to = Int(last.GetValueOrDefault("idx"));
                sourceChunks = chunks.Where(c => from <= Int(c.GetValueOrDefault("idx")) && Int(c.GetValueOrDefault("idx")) <= to)
                    .Select(c => (object?)ChunkId(c)).ToList();
            }
            else
            {
                // An older local prompt answered in seconds: accepted only inside the timeline that was shown.
                if (!Py.TryParseFloat(parts[1], out a) || !Py.TryParseFloat(parts[2], out b))
                {
                    continue;
                }
                double lower = chunks.Min(c => Num(c, "start"));
                double upper = chunks.Max(c => Num(c, "end"));
                a = Py.Max(lower, Py.Min(a, upper));
                b = Py.Max(lower, Py.Min(b, upper));
                if (b < a)
                {
                    (a, b) = (b, a);
                }
                sourceChunks = [];
            }
            sections.Add(new Dictionary<string, object?>
            {
                ["title"] = parts[3],
                ["start"] = a,
                ["end"] = b,
                ["advice"] = parts[4],
                ["source_chunks"] = sourceChunks,
            });
        }
        log($"  剧本：{sections.Count} 个章节，主线：{PyText.Slice(mainline, 0, 30)}");
        return (sections, mainline);
    }

    /// <summary>
    /// fallback_sections: when the model did not merge the chunks into chapters (it sometimes
    /// returns every chunk as its own chapter and no main line), merge them in time order into
    /// <paramref name="want"/> chapters and take the advice from their mean importance.
    /// </summary>
    public static (List<Dictionary<string, object?>> Sections, string Mainline) FallbackSections(
        IReadOnlyList<Dictionary<string, object?>> chunks, int? want = null, string level = "medium")
    {
        if (chunks.Count == 0)
        {
            return ([], "");
        }
        level = LevelRules.ContainsKey(level) ? level : "medium";
        int wanted = want ?? (level switch { "light" => 8, "heavy" => 5, _ => 6 });
        int n = Math.Max(1, Math.Min(wanted, chunks.Count));
        int per = (chunks.Count + n - 1) / n;
        static double Importance(Dictionary<string, object?> c) => PyObj.Float(c.GetValueOrDefault("importance")) ?? 0.0;
        static Dictionary<string, object?> Best(IEnumerable<Dictionary<string, object?>> group)
        {
            Dictionary<string, object?>? best = null;
            foreach (Dictionary<string, object?> c in group)
            {
                if (best is null || Importance(c) > Importance(best))
                {
                    best = c;
                }
            }
            return best!;
        }
        var sections = new List<Dictionary<string, object?>>();
        for (int k = 0; k < chunks.Count; k += per)
        {
            var group = chunks.Skip(k).Take(per).ToList();
            Dictionary<string, object?> best = Best(group);
            double mean = group.Sum(c => Importance(c)) / group.Count;
            string advice = level == "light" ? (mean >= 2.5 ? "全部保留" : "只留关键")
                : level == "heavy" && mean < 2.6 ? "可以大幅删减"
                : mean >= 4.5 ? "全部保留"
                : mean >= 3.5 ? "只留关键"
                : "可以大幅删减";
            object? title = best.GetValueOrDefault("summary");
            sections.Add(new Dictionary<string, object?>
            {
                ["title"] = PyObj.Truthy(title) ? title : "（未命名章节）",
                ["start"] = group[0].GetValueOrDefault("start"),
                ["end"] = group[^1].GetValueOrDefault("end"),
                ["advice"] = advice,
                ["source_chunks"] = group.Select(c => (object?)ChunkId(c)).ToList(),
            });
        }
        object? top = Best(chunks).GetValueOrDefault("summary");
        return (sections, PyObj.Truthy(top) ? PyObj.Str(top) : "");
    }

    /// <summary>The script as a Markdown file a person can check: the main line, then every chapter with a few of its sentences.</summary>
    public static string Markdown(string mainline, IReadOnlyList<Dictionary<string, object?>> sections, IReadOnlyList<object?> segments)
    {
        var lines = new List<string> { "# 剧本", "", $"**主线**：{(mainline.Length > 0 ? mainline : "（没写出来）")}", "" };
        lines.Add($"共 {sections.Count} 章，{segments.Count} 句台词");
        lines.Add("");
        for (int k = 1; k <= sections.Count; k++)
        {
            Dictionary<string, object?> section = sections[k - 1];
            lines.Add($"## 第 {k} 章  {PyObj.Str(section.GetValueOrDefault("title"))}");
            lines.Add("");
            lines.Add($"- 时间：{Ts(section.GetValueOrDefault("start"))} ~ {Ts(section.GetValueOrDefault("end"))}");
            lines.Add($"- 取舍：{PyObj.Str(section.GetValueOrDefault("advice"))}");
            lines.Add("");
            double start = Num(section, "start"), end = Num(section, "end");
            int shown = 0;
            foreach (object? row in segments)
            {
                if (shown >= 5)
                {
                    break;
                }
                if (row is IReadOnlyList<object?> items && items.Count >= 3 && PyObj.Float(items[0]) is double at && start <= at && at <= end)
                {
                    lines.Add("  - " + PyText.Slice(PyObj.Str(items[2]), 0, 60));
                    shown++;
                }
            }
            lines.Add("");
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// build: writes the script for one strength and mode into <paramref name="data"/> ("script",
    /// and "script_variants" as a cache per mode, level and percentage). A cached variant of the
    /// same timeline and backend is reused without a model; the read pass is reused when only
    /// the strength changed. <paramref name="model"/> is asked for only when a pass has to run,
    /// <paramref name="markdown"/> gets the readable script once a new one is written. With an
    /// API backend an unusable answer is an error; the local model falls back to merging by
    /// importance.
    /// </summary>
    public static ScriptResult Build(Dictionary<string, object?> data, Func<IChatModel> model, string backend, Action<string> log,
        string level = "medium", string? mode = "gameplay", bool reuseChunks = true, double? keepRatio = null,
        Action<string>? markdown = null, CancellationToken cancel = default)
    {
        double keep = CutStrength.NormalizeRatio(keepRatio, CutStrength.LegacyKeepRatio.TryGetValue(level, out double legacy) ? legacy : null);
        level = CutStrength.LevelForRatio(keep);
        level = LevelRules.ContainsKey(level) ? level : "medium";
        mode = string.IsNullOrEmpty(mode) ? "gameplay" : mode;
        IReadOnlyList<object?> segments = PyObj.Items(data.GetValueOrDefault("segments"));
        if (segments.Count == 0)
        {
            log("没有台词数据，先重新分析素材");
            return new ScriptResult(0, false);
        }
        string variantKey = $"{mode}:{level}:{D(Py.RoundToInteger(keep * 100.0))}";
        Dictionary<string, object?> variants = Map(data.GetValueOrDefault("script_variants"));
        Dictionary<string, object?> cached = Map(variants.GetValueOrDefault(variantKey));
        List<SourceEvent> events = SourceEvents(data);
        string revision = SourceTimeline.Revision(events);
        static string Backend(Dictionary<string, object?> script) =>
            script.TryGetValue("backend_signature", out object? value) ? value as string ?? "" : "local";
        bool Current(Dictionary<string, object?> script) =>
            Backend(script) == backend
            && script.GetValueOrDefault("timeline_schema") as string == SourceTimeline.Schema
            && script.GetValueOrDefault("timeline_revision") as string == revision;
        if (cached.Count > 0 && PyObj.Items(cached.GetValueOrDefault("sections")).Count > 0
            && (PyObj.Truthy(cached.GetValueOrDefault("sentences")) ? Int(cached["sentences"]) : 0) == segments.Count
            && Current(cached))
        {
            data["script"] = cached;
            data["script_variants"] = variants;
            int count = PyObj.Items(cached["sections"]).Count;
            log($"剧本：复用{level}力度缓存（{count} 章）");
            return new ScriptResult(count, true);
        }

        Dictionary<string, object?> old = Map(data.GetValueOrDefault("script"));
        List<Dictionary<string, object?>> chunks = reuseChunks && Current(old)
            ? PyObj.Items(old.GetValueOrDefault("chunks")).OfType<Dictionary<string, object?>>().ToList()
            : [];
        IChatModel? llm = null;
        if (chunks.Count > 0)
        {
            log($"第一遍：复用已有通读摘要（{chunks.Count} 段），按{level}力度重排剧本…");
        }
        else
        {
            log($"第一遍：分段读片（{segments.Count} 句）…");
            llm = model();
            chunks = ReadPass(data, llm, log, cancel);
        }
        bool api = backend.StartsWith("api:", StringComparison.Ordinal);
        if (chunks.Count == 0)
        {
            if (api)
            {
                throw new ApiRequestException("AI API 编剧未完成通读，已停止剪辑");
            }
            log("读片失败");
            return new ScriptResult(0, false);
        }
        log($"第二遍：按{level}力度整理成剧本…");
        (List<Dictionary<string, object?>> sections, string mainline) = PlanPass(chunks, llm ?? model(), log, cancel, level, keep);
        cancel.ThrowIfCancellationRequested();
        // Too many chapters or no main line: the model did not merge, so merge by importance.
        if (sections.Count == 0 || sections.Count > 10 || mainline.Length == 0)
        {
            if (api)
            {
                throw new ApiRequestException("AI API 编剧未返回有效章节和主线，已停止剪辑");
            }
            log($"  模型没归并（{sections.Count} 章），改用重要度合并");
            (sections, mainline) = FallbackSections(chunks, level: level);
            log($"  合并后：{sections.Count} 章，主线：{PyText.Slice(mainline, 0, 28)}");
        }
        var script = new Dictionary<string, object?>
        {
            ["mainline"] = mainline,
            ["sections"] = sections.Cast<object?>().ToList(),
            ["chunks"] = chunks.Cast<object?>().ToList(),
            ["sentences"] = (long)segments.Count,
            ["cut_level"] = level,
            ["keep_ratio"] = keep,
            ["mode"] = mode,
            ["strategy"] = LevelRules[level],
            ["backend_signature"] = backend,
            ["timeline_schema"] = SourceTimeline.Schema,
            ["timeline_revision"] = revision,
            ["timeline_event_count"] = (long)events.Count,
            ["decision_space"] = "source_timeline_event_ids",
        };
        variants[variantKey] = script;
        data["script"] = script;
        data["script_variants"] = variants;
        markdown?.Invoke(Markdown(mainline, sections, segments));

        log($"剧本已写入：{sections.Count} 章");
        foreach (Dictionary<string, object?> section in sections.Take(8))
        {
            log($"   {F(Num(section, "start"), 0),6}~{F(Num(section, "end"), 0),6}  {PyObj.Str(section.GetValueOrDefault("title"))}  （{PyObj.Str(section.GetValueOrDefault("advice"))}）");
        }
        return new ScriptResult(sections.Count, true);
    }
}
