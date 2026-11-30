using System.Text.Json;
using System.Text.RegularExpressions;
using SmartCut.Core;

namespace SmartCut.Llm;

/// <summary>One transcript sentence as autocut.load_units gives it to the model editor.</summary>
public sealed record EditorUnit(double A, double B, string Text);

/// <summary>One event of the absolute timeline: a U (speech) or G (no detected speech) interval.</summary>
public sealed class TimelineEvent
{
    public required string EventId { get; init; }
    public required string Kind { get; init; }
    public int Chapter { get; init; }
    public double A { get; init; }
    public double B { get; init; }
    public double Duration { get; init; }
    public int? SourcePos { get; init; }
    public string Text { get; init; } = "";
    public string Audio { get; init; } = "";
    public double PrevGap { get; init; }
    public double PrevOverlap { get; init; }
    public double SafeAfter { get; init; }
    public double NextOverlap { get; init; }
}

/// <summary>A chapter (or a fragment of one) with its events: (index, start, end, inside).</summary>
public sealed record ChapterRow(int Index, double Start, double End, IReadOnlyList<(int? Pos, TimelineEvent Event)> Inside);

/// <summary>One model request: the writable core events plus a little read-only context on each side.</summary>
public sealed class EditorBatch
{
    public required string Body { get; init; }
    public double Start { get; init; }
    public double End { get; init; }
    public required List<int> Chapters { get; init; }
    public required List<string> EventIds { get; init; }
    public required List<string> CoreEventIds { get; init; }
    public required List<TimelineEvent> Events { get; init; }
    public required List<(int Chapter, int? Pos, TimelineEvent Event)> EventItems { get; init; }
    public List<string> ReadonlyBeforeIds { get; set; } = [];
    public List<string> ReadonlyAfterIds { get; set; } = [];
    public List<string> ReadonlyEventIds { get; set; } = [];
    public List<TimelineEvent> ReadonlyEvents { get; set; } = [];
    public string ContextBefore { get; set; } = "";
    public string ContextAfter { get; set; } = "";
}

/// <summary>What the model decided for the whole video: the deletions, its reasons and the per-batch audit.</summary>
public sealed record EditorPlan(List<Interval> Delete, string Reason, List<string> Reasons, List<Dictionary<string, object?>> Batches);

/// <summary>
/// model_editor (the "剪辑师" stage with a model): the material becomes one absolute-time event
/// stream (U = speech, G = real intervals without speech) grouped into chapters from long
/// pauses and picture changes; complete events go to the model in batches with read-only
/// neighbours; the model may only name writable event IDs, which the code maps to seconds and
/// caps by the keep-ratio budget. Frames, scene notes, neutral transcripts and per-track
/// listening tags are optional evidence lines.
/// </summary>
public static partial class ModelEditor
{
    public const int MaxChapters = 12;
    public const int MaxBodyChars = 2600;
    public const double MinTimelineGap = 0.35;

    public static readonly IReadOnlyDictionary<string, string> LevelEditorRules = new Dictionary<string, string>
    {
        ["light"] = "轻度：保留完整上下文与各章过程，只删明确空场、完全重复、失败重录；"
            + "不能为了缩短时长省略剧情步骤。",
        ["medium"] = "中度：可删重复铺垫、跑题和弱支线，但每章的目标、主要过程、结果、"
            + "评价与过渡必须连贯。",
        ["heavy"] = "重度：目标是最短的完整故事链，不是只留孤立高光；必须保留目标、关键过程、"
            + "结果/评价与因果过渡，不能为了压时长删掉中间逻辑。",
    };

    /// <summary>LEVEL_KEEP_RANGE: the share of sentences each strength keeps.</summary>
    public static readonly IReadOnlyDictionary<string, (double Low, double High)> LevelKeepRange = new Dictionary<string, (double, double)>
    {
        ["light"] = (0.85, 1.00),
        ["medium"] = (0.70, 0.85),
        ["heavy"] = (0.35, 0.55),
    };

    public const string SysPlan = """
        你在剪视频。下面给你的不是“按文本顺序排列的台词”，而是一条按绝对时间展开的
        时间轴事件流。U 是有台词事件，G 是真实存在的无台词区间；文本只是 U 事件挂载的一个属性。

        每行是一个事件：U=有台词，G=未检测到台词的真实区间（不代表无声）；C=章节；t=绝对起止；
        d=持续时间；gap=前空隙；ov-=与前面事件重叠；safe=按转写边界估算的候选切口余量，尚非声学认证；
        ov+=与后续事件重叠；听=对应逐轨听觉标签；文=该时间区间的转写。数值单位均为秒。

        **判断顺序（先时间、声音，后文字）：**
        1. 先沿事件的绝对起止时间判断先后、持续、停顿、重叠和因果；文本在输入里的排列顺序
           不能代替真实时间关系；
        2. 再看逐轨听觉状态。重叠表示声音同时发生，不是前后两句话；G 是无台词区间，可能仍有
           游戏声、音乐或音效。默认删除不推进当前剧本、也不帮助理解相邻台词的 G；只有存在明确
           关键画面证据、能直接补充当前剧本信息时才保留，而且不要把远距离台词之间的多个 G 合成
           一个几十秒或几分钟的连续保留段；
        3. 最后结合文本语义和章节画面。删有台词区间会让观众少听一句话，除非它明显重复、跑题
           或按当前力度不应保留；
        4. 优先考虑在 G 区间或 U 事件标出的 safe 候选余量内落切口；它只是 ASR 时间推算，最终
           切点还会经过声学边界精修。候选余量为 0 或存在重叠时，不要直接切断发音；
        5. 同一件事讲了两遍，留更完整、更符合前后因果的一遍；视频开头第一个有效事件前的大段
           空场可以删除。

        **你要做的：**
        只用当前批“可写事件 ID”决定删除；前后只读上下文只能帮助理解因果，绝不能写进删除结果。
        单个事件放进 delete_events；连续多个事件可用 delete_ranges 的起止 ID。不要自行填写秒数，
        程序会把通过授权校验的 ID 映射成绝对时间区间。

        输出 JSON：
        {"delete_events": ["G0001", "U0008"],
         "delete_ranges": [["U0012", "G0009"]],
         "reason": "一句话说清你删了什么、为什么"}
        """;

    private static string F2(double x) => Py.FormatFixed(x, 2);

    private static string F1(double x) => Py.FormatFixed(x, 1);

    /// <summary>Python "%d" of a float: int() truncation.</summary>
    private static string D(double x) => ((long)Math.Truncate(x)).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>autocut.load_units' times and text: rows with end &gt; start, stably sorted by start.</summary>
    public static List<EditorUnit> Units(IEnumerable<(double Start, double End, string Text)> segments) =>
        segments.Where(s => s.End > s.Start).Select(s => new EditorUnit(s.Start, s.End, s.Text)).OrderBy(u => u.A).ToList();

    /// <summary>_units_in: how many sentences overlap the spans (by more than 50 ms on both sides).</summary>
    public static int UnitsIn(IReadOnlyCollection<Interval> spans, IReadOnlyList<EditorUnit> units)
    {
        if (spans.Count == 0 || units.Count == 0)
        {
            return 0;
        }
        int count = 0;
        foreach (EditorUnit unit in units)
        {
            double start = unit.A;
            double end = unit.B != 0 ? unit.B : start;
            if (spans.Any(s => s.Start < end - 0.05 && s.End > start + 0.05))
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>_chapters: boundaries at pauses of 1.5 s or more and at picture cuts, at least 6 s apart, at most 12 chapters.</summary>
    public static List<Interval> Chapters(IReadOnlyList<EditorUnit> units, IEnumerable<double>? shots, double duration, double minLen = 6.0)
    {
        var points = new List<double> { 0.0 };
        for (int i = 0; i + 1 < units.Count; i++)
        {
            double gap = units[i + 1].A - units[i].B;
            if (gap >= 1.5)
            {
                points.Add((units[i].B + units[i + 1].A) / 2.0);
            }
        }
        foreach (double at in shots ?? [])
        {
            if (0.0 < at && at < duration)
            {
                points.Add(at);
            }
        }
        var sorted = points.Select(p => Py.Round(p, 2)).Distinct().Order().ToList();
        var merged = new List<double> { sorted[0] };
        foreach (double p in sorted.Skip(1))
        {
            if (p - merged[^1] >= minLen)
            {
                merged.Add(p);
            }
        }
        var chapters = new List<Interval>();
        for (int index = 0; index < merged.Count; index++)
        {
            double start = merged[index];
            double end = index + 1 < merged.Count ? merged[index + 1] : duration;
            if (end - start >= 2.0)
            {
                chapters.Add(new Interval(start, end));
            }
        }
        if (chapters.Count > MaxChapters)
        {
            int count = chapters.Count;
            var kept = new List<Interval>();
            for (int i = 0; i < MaxChapters; i++)
            {
                int first = i * count / MaxChapters;
                int stop = (i + 1) * count / MaxChapters;
                stop = Math.Max(first + 1, Math.Min(count, stop));
                kept.Add(new Interval(chapters[first].Start, chapters[stop - 1].End));
            }
            chapters = kept;
        }
        return chapters;
    }

    /// <summary>_chapter_number: the chapter of an absolute time (before the first: 1; after the last: the last).</summary>
    public static int ChapterNumber(double seconds, IReadOnlyList<Interval> chapters)
    {
        if (chapters.Count == 0)
        {
            return 1;
        }
        for (int index = 0; index < chapters.Count; index++)
        {
            if (chapters[index].Start <= seconds && seconds < chapters[index].End)
            {
                return index + 1;
            }
        }
        return seconds < chapters[0].Start ? 1 : chapters.Count;
    }

    /// <summary>
    /// _timeline_events: every sentence as a U event (IDs fixed before any batching), every
    /// uncovered stretch of at least <paramref name="minGap"/> inside a chapter as a G event,
    /// with gaps, overlaps and the safe margin after each event.
    /// </summary>
    public static List<TimelineEvent> TimelineEvents(IReadOnlyList<EditorUnit> units, IReadOnlyList<Interval> chapters,
        IReadOnlyList<string?>? tags = null, double minGap = MinTimelineGap)
    {
        tags ??= [];
        var chapterList = chapters.ToList();
        var ordered = units.Select((u, pos) => (Start: Math.Min(u.A, u.B), End: Math.Max(u.A, u.B), Pos: pos, Raw: u))
            .OrderBy(x => x.Start).ThenBy(x => x.End).ThenBy(x => x.Pos).ToList();
        double timelineStart, timelineEnd;
        if (chapterList.Count > 0)
        {
            timelineStart = chapterList[0].Start;
            timelineEnd = chapterList[^1].End;
        }
        else if (ordered.Count > 0)
        {
            timelineStart = Math.Min(0.0, ordered[0].Start);
            timelineEnd = ordered[^1].End;
            chapterList = [new Interval(timelineStart, timelineEnd)];
        }
        else
        {
            return [];
        }

        var clusters = new List<(double Start, double End, List<int> Members)>();
        for (int position = 0; position < ordered.Count; position++)
        {
            var (start, end, _, _) = ordered[position];
            if (clusters.Count > 0 && start <= clusters[^1].End + 1e-6)
            {
                var last = clusters[^1];
                last.Members.Add(position);
                clusters[^1] = (last.Start, Math.Max(last.End, end), last.Members);
            }
            else
            {
                clusters.Add((start, end, [position]));
            }
        }
        var safeAfter = new Dictionary<int, double>();
        for (int c = 0; c < clusters.Count; c++)
        {
            double nextStart = c + 1 < clusters.Count ? clusters[c + 1].Start : timelineEnd;
            foreach (int member in clusters[c].Members)
            {
                double memberEnd = ordered[member].End;
                safeAfter[member] = memberEnd >= clusters[c].End - 1e-6 ? Math.Max(0.0, nextStart - memberEnd) : 0.0;
            }
        }

        var speech = new List<TimelineEvent>();
        double previousFrontier = timelineStart;
        for (int position = 0; position < ordered.Count; position++)
        {
            var (start, end, sourcePos, raw) = ordered[position];
            double nextStart = position + 1 < ordered.Count ? ordered[position + 1].Start : timelineEnd;
            double before = start - previousFrontier;
            double after = nextStart - end;
            speech.Add(new TimelineEvent
            {
                EventId = "U" + (position + 1).ToString("D4", System.Globalization.CultureInfo.InvariantCulture),
                Kind = "speech",
                Chapter = ChapterNumber(start, chapterList),
                A = start,
                B = end,
                Duration = Math.Max(0.0, end - start),
                SourcePos = sourcePos,
                Text = raw.Text ?? "",
                Audio = sourcePos < tags.Count ? tags[sourcePos] ?? "" : "",
                PrevGap = Math.Max(0.0, before),
                PrevOverlap = Math.Max(0.0, -before),
                SafeAfter = safeAfter.TryGetValue(position, out double safe) ? safe : Math.Max(0.0, after),
                NextOverlap = Math.Max(0.0, -after),
            });
            previousFrontier = Math.Max(previousFrontier, end);
        }

        var gaps = new List<(double Start, double End, int Chapter)>();
        double threshold = Math.Max(0.0, minGap);
        for (int chapter = 1; chapter <= chapterList.Count; chapter++)
        {
            double chapterStart = chapterList[chapter - 1].Start, chapterEnd = chapterList[chapter - 1].End;
            var coverage = new List<(double Left, double Right)>();
            foreach (var (start, end, _, _) in ordered)
            {
                double left = Math.Max(chapterStart, start), right = Math.Min(chapterEnd, end);
                if (right > left)
                {
                    coverage.Add((left, right));
                }
            }
            coverage.Sort();
            var merged = new List<(double Left, double Right)>();
            foreach (var (left, right) in coverage)
            {
                if (merged.Count > 0 && left <= merged[^1].Right + 1e-6)
                {
                    merged[^1] = (merged[^1].Left, Math.Max(merged[^1].Right, right));
                }
                else
                {
                    merged.Add((left, right));
                }
            }
            double cursor = chapterStart;
            foreach (var (left, right) in merged)
            {
                if (left - cursor >= threshold)
                {
                    gaps.Add((cursor, left, chapter));
                }
                cursor = Math.Max(cursor, right);
            }
            if (chapterEnd - cursor >= threshold)
            {
                gaps.Add((cursor, chapterEnd, chapter));
            }
        }
        var gapEvents = gaps.OrderBy(g => g.Start).ThenBy(g => g.End).ThenBy(g => g.Chapter).Select((g, i) => new TimelineEvent
        {
            EventId = "G" + (i + 1).ToString("D4", System.Globalization.CultureInfo.InvariantCulture),
            Kind = "gap",
            Chapter = g.Chapter,
            A = g.Start,
            B = g.End,
            Duration = Math.Max(0.0, g.End - g.Start),
            SourcePos = null,
            Text = "",
            Audio = "未检测到台词（非静音结论）",
            SafeAfter = Math.Max(0.0, g.End - g.Start),
        }).ToList();
        return speech.Concat(gapEvents)
            .OrderBy(e => e.A).ThenBy(e => e.Kind == "gap" ? 0 : 1).ThenBy(e => e.B).ThenBy(e => e.EventId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>_chapter_lines: the numbered events grouped by chapter.</summary>
    public static List<ChapterRow> ChapterLines(IReadOnlyList<EditorUnit> units, IReadOnlyList<Interval> chapters, IReadOnlyList<string?>? tags = null)
    {
        var grouped = new Dictionary<int, List<(int?, TimelineEvent)>>();
        for (int i = 1; i <= chapters.Count; i++)
        {
            grouped[i] = [];
        }
        foreach (TimelineEvent e in TimelineEvents(units, chapters, tags))
        {
            if (!grouped.TryGetValue(e.Chapter, out var list))
            {
                list = [];
                grouped[e.Chapter] = list;
            }
            list.Add((e.SourcePos, e));
        }
        return chapters.Select((c, i) => new ChapterRow(i + 1, c.Start, c.End, grouped.GetValueOrDefault(i + 1) ?? [])).ToList();
    }

    /// <summary>_event_line: one event, rendered the same in writable and read-only contexts.</summary>
    public static string EventLine(int chapter, TimelineEvent e, IReadOnlyList<object?>? annotated = null, IReadOnlyList<string?>? tags = null)
    {
        annotated ??= [];
        tags ??= [];
        if (e.Kind == "gap")
        {
            return $"  {e.EventId} C{e.Chapter} t{F2(e.A)}-{F2(e.B)} d{F2(e.Duration)} G｜无台词候选区{F2(e.Duration)}";
        }
        string text = "";
        if (e.SourcePos is int pos && pos < annotated.Count && annotated[pos] is Dictionary<string, object?> row)
        {
            object? value = row.GetValueOrDefault("text");
            text = PyObj.Truthy(value) ? PyObj.Str(value) : "";
        }
        if (text.Length == 0)
        {
            text = e.Text ?? "";
        }
        text = Collapse(text) is { Length: > 0 } t ? t : "（无可用转写）";
        string tag = e.Audio ?? "";
        if (tag.Length == 0 && e.SourcePos is int p && p < tags.Count)
        {
            tag = tags[p] ?? "";
        }
        tag = Collapse(tag) is { Length: > 0 } g ? g : "未取得逐轨标签";
        return $"  {e.EventId} C{e.Chapter} t{F2(e.A)}-{F2(e.B)} d{F2(e.Duration)} gap={F2(e.PrevGap)} ov-={F2(e.PrevOverlap)} safe={F2(e.SafeAfter)} "
            + $"ov+={F2(e.NextOverlap)} 听[{tag}] 文[{text}]";
    }

    /// <summary>_body: chapter headers (with frame text and scene notes when present) and their event lines.</summary>
    public static string Body(IEnumerable<ChapterRow> rows, IReadOnlyDictionary<int, string>? frames = null, IReadOnlyDictionary<int, string>? sceneNotes = null,
        IReadOnlyList<object?>? annotated = null, IReadOnlyList<string?>? tags = null)
    {
        var parts = new List<string>();
        foreach (ChapterRow row in rows)
        {
            string head = $"【第 {row.Index} 章】片段绝对 {F2(row.Start)}→{F2(row.End)}s｜片段长 {F2(row.End - row.Start)}s";
            if (frames?.GetValueOrDefault(row.Index) is { Length: > 0 } note)
            {
                head += "\n  画面文字：" + note;
            }
            if (sceneNotes?.GetValueOrDefault(row.Index) is { Length: > 0 } extra)
            {
                head += "\n  画面：" + extra;
            }
            parts.Add(head);
            if (row.Inside.Count == 0)
            {
                parts.Add("  （本章没有可用时间轴事件）");
                continue;
            }
            parts.Add("  时间轴事件（绝对时间优先；文本只是区间属性）：");
            foreach (var (_, e) in row.Inside)
            {
                parts.Add(EventLine(row.Index, e, annotated, tags));
            }
        }
        return string.Join("\n", parts);
    }

    private sealed record Atom(ChapterRow Row, double Start, double End);

    /// <summary>_split_row_for_budget: an oversized chapter split between whole events (never inside overlapping speech).</summary>
    private static List<Atom> SplitRowForBudget(ChapterRow row, IReadOnlyDictionary<int, string>? frames, IReadOnlyDictionary<int, string>? sceneNotes,
        IReadOnlyList<object?>? annotated, IReadOnlyList<string?>? tags, int maxChars)
    {
        string rendered = Body([row], frames, sceneNotes, annotated, tags);
        if (PyText.Length(rendered) <= maxChars || row.Inside.Count == 0)
        {
            return [new Atom(row, row.Start, row.End)];
        }
        var groups = new List<List<(int?, TimelineEvent)>>();
        var current = new List<(int?, TimelineEvent)>();
        double? frontier = null;
        foreach (var item in row.Inside)
        {
            var candidate = new List<(int?, TimelineEvent)>(current) { item };
            string candidateText = Body([row with { Inside = candidate }], frames, sceneNotes, annotated, tags);
            TimelineEvent e = item.Event;
            bool overlapsCurrent = frontier is { } f && e.A < f - 1e-6;
            if (current.Count > 0 && PyText.Length(candidateText) > maxChars && !overlapsCurrent)
            {
                groups.Add(current);
                current = [item];
                frontier = e.B;
            }
            else
            {
                current = candidate;
                frontier = frontier is { } g ? Math.Max(g, e.B) : e.B;
            }
        }
        if (current.Count > 0)
        {
            groups.Add(current);
        }
        var atoms = new List<Atom>();
        for (int position = 0; position < groups.Count; position++)
        {
            var group = groups[position];
            double left = position == 0 ? row.Start : (groups[position - 1][^1].Item2.B + group[0].Item2.A) / 2.0;
            double right = position + 1 == groups.Count ? row.End : (group[^1].Item2.B + groups[position + 1][0].Item2.A) / 2.0;
            left = Math.Max(row.Start, Math.Min(row.End, left));
            right = Math.Max(left, Math.Min(row.End, right));
            atoms.Add(new Atom(new ChapterRow(row.Index, left, right, group), left, right));
        }
        return atoms;
    }

    private static EditorBatch BatchFromAtoms(List<Atom> atoms, IReadOnlyDictionary<int, string>? frames, IReadOnlyDictionary<int, string>? sceneNotes,
        IReadOnlyList<object?>? annotated, IReadOnlyList<string?>? tags)
    {
        string body = Body(atoms.Select(a => a.Row), frames, sceneNotes, annotated, tags);
        var chapterIds = new List<int>();
        var items = new List<(int, int?, TimelineEvent)>();
        foreach (Atom atom in atoms)
        {
            if (!chapterIds.Contains(atom.Row.Index))
            {
                chapterIds.Add(atom.Row.Index);
            }
            foreach (var (pos, e) in atom.Row.Inside)
            {
                items.Add((atom.Row.Index, pos, e));
            }
        }
        var events = items.Select(i => i.Item3).ToList();
        var ids = events.Select(e => e.EventId).Where(id => id.Length > 0).ToList();
        return new EditorBatch
        {
            Body = body,
            Start = atoms[0].Start,
            End = atoms[^1].End,
            Chapters = chapterIds,
            EventIds = ids,
            CoreEventIds = [.. ids],
            Events = events,
            EventItems = items,
        };
    }

    private static string ReadonlyEventLine(int chapter, TimelineEvent e, IReadOnlyList<object?>? annotated, IReadOnlyList<string?>? tags)
    {
        string line = EventLine(chapter, e, annotated, tags);
        return PyText.Length(line) <= 360 ? line : PyText.Slice(line, 0, 357) + "…";
    }

    /// <summary>_attach_neighbor_context: proves every core event is in exactly one batch, then adds two read-only events on each side.</summary>
    private static List<EditorBatch> AttachNeighborContext(List<EditorBatch> batches, List<string> expectedIds, IReadOnlyList<object?>? annotated,
        IReadOnlyList<string?>? tags, int contextEvents = 2)
    {
        var actual = batches.SelectMany(b => b.CoreEventIds).ToList();
        if (expectedIds.Count > 0 && !actual.SequenceEqual(expectedIds))
        {
            throw new InvalidOperationException("时间轴分批发生事件重复或遗漏，拒绝交给模型");
        }
        if (actual.Count != actual.Distinct().Count())
        {
            throw new InvalidOperationException("时间轴分批出现重复 event_id，拒绝交给模型");
        }
        int limit = Math.Max(0, contextEvents);
        for (int index = 0; index < batches.Count; index++)
        {
            var before = limit > 0 && index > 0 ? batches[index - 1].EventItems.TakeLast(limit).ToList() : [];
            var after = limit > 0 && index + 1 < batches.Count ? batches[index + 1].EventItems.Take(limit).ToList() : [];
            EditorBatch batch = batches[index];
            batch.ReadonlyBeforeIds = before.Select(i => i.Event.EventId).ToList();
            batch.ReadonlyAfterIds = after.Select(i => i.Event.EventId).ToList();
            batch.ReadonlyEventIds = [.. batch.ReadonlyBeforeIds, .. batch.ReadonlyAfterIds];
            batch.ReadonlyEvents = before.Concat(after).Select(i => i.Event).ToList();
            batch.ContextBefore = string.Join("\n", before.Select(i => ReadonlyEventLine(i.Chapter, i.Event, annotated, tags)));
            batch.ContextAfter = string.Join("\n", after.Select(i => ReadonlyEventLine(i.Chapter, i.Event, annotated, tags)));
        }
        return batches;
    }

    /// <summary>_batch_rows: complete events packed into batches of at most <paramref name="maxChars"/> characters.</summary>
    public static List<EditorBatch> BatchRows(IReadOnlyList<ChapterRow> rows, IReadOnlyDictionary<int, string>? frames = null,
        IReadOnlyDictionary<int, string>? sceneNotes = null, IReadOnlyList<object?>? annotated = null, IReadOnlyList<string?>? tags = null,
        int maxChars = MaxBodyChars, int contextEvents = 2)
    {
        maxChars = Math.Max(1, maxChars);
        var atoms = rows.SelectMany(r => SplitRowForBudget(r, frames, sceneNotes, annotated, tags, maxChars)).ToList();
        var batches = new List<EditorBatch>();
        var current = new List<Atom>();
        foreach (Atom atom in atoms)
        {
            var candidate = new List<Atom>(current) { atom };
            string text = Body(candidate.Select(a => a.Row), frames, sceneNotes, annotated, tags);
            if (current.Count > 0 && PyText.Length(text) > maxChars)
            {
                batches.Add(BatchFromAtoms(current, frames, sceneNotes, annotated, tags));
                current = [atom];
            }
            else
            {
                current = candidate;
            }
        }
        if (current.Count > 0)
        {
            batches.Add(BatchFromAtoms(current, frames, sceneNotes, annotated, tags));
        }
        var expected = rows.SelectMany(r => r.Inside).Select(i => i.Event.EventId).Where(id => id.Length > 0).ToList();
        return AttachNeighborContext(batches, expected, annotated, tags, contextEvents);
    }

    /// <summary>_parse_json: the outermost {...} of an answer, // comments and trailing commas removed; null when it does not parse.</summary>
    public static Dictionary<string, object?>? ParseJson(string? text)
    {
        Match match = OuterObject().Match(text ?? "");
        if (!match.Success)
        {
            return null;
        }
        string body = LineComment().Replace(match.Value, "");
        body = TrailingComma().Replace(body, "$1");
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            return PyObj.FromJson(doc.RootElement) as Dictionary<string, object?>;
        }
        catch (Exception ex) when (ex is JsonException or OverflowException or FormatException)
        {
            return null;
        }
    }

    /// <summary>_ask_plan: one batch's decisions; an invalid answer is asked again once, free seconds once more as event IDs.</summary>
    public static Dictionary<string, object?>? AskPlan(IChatModel llm, string body, Action<string> log, CancellationToken cancel = default)
    {
        bool legacyRetry = false;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            string prompt = body;
            if (legacyRetry)
            {
                prompt += "\n\n上次使用了自由秒数，不能直接执行。请重新输出当前批可写的 delete_events/delete_ranges 事件 ID。";
            }
            string answer = llm.Chat(SysPlan, prompt, 1200, 0.3, cancel);
            if (ParseJson(answer) is not { Count: > 0 } plan)
            {
                log($"   第 {attempt} 次输出不是合法剪辑单，再问一次");
                continue;
            }
            bool eventShape = plan.GetValueOrDefault("delete_events") is List<object?> || plan.GetValueOrDefault("delete_ranges") is List<object?>;
            bool legacyShape = plan.GetValueOrDefault("delete") is List<object?>;
            if (eventShape || legacyShape)
            {
                if (legacyShape && !eventShape && attempt == 1)
                {
                    legacyRetry = true;
                    log("   模型仍在使用自由秒数，要求改用 event_id 再答一次");
                    continue;
                }
                long count = PyLen(plan.GetValueOrDefault("delete_events")) + PyLen(plan.GetValueOrDefault("delete_ranges"));
                log($"   模型给出 {count} 个事件删除决定{(legacyShape && !eventShape ? "（旧秒数兼容）" : "")}");
                return plan;
            }
            log($"   第 {attempt} 次输出不是合法剪辑单，再问一次");
        }
        return null;
    }

    /// <summary>len(value or []).</summary>
    private static long PyLen(object? value) => !PyObj.Truthy(value) ? 0 : value switch
    {
        List<object?> list => list.Count,
        Dictionary<string, object?> map => map.Count,
        string s => PyText.Length(s),
        _ => throw new InvalidOperationException("模型的删除字段类型无效（object has no len()）"),
    };

    /// <summary>_canonical_event_id: "u7" → "U0007"; "" for anything else.</summary>
    public static string CanonicalEventId(object? value)
    {
        string text = PyObj.Truthy(value) ? PyObj.Str(value) : "";
        Match m = EventIdText().Match(text);
        if (!m.Success || !Py.TryParseInt(m.Groups[2].Value, out long number))
        {
            return "";
        }
        return m.Groups[1].Value.ToUpperInvariant() + number.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>_decision_ids: the event IDs named in a value or list (IDs found inside strings), each once.</summary>
    public static List<string> DecisionIds(object? raw)
    {
        IEnumerable<object?> values = raw as List<object?> ?? [raw];
        var result = new List<string>();
        foreach (object? value in values)
        {
            IEnumerable<object?> found = value is string s ? EventIdFind().Matches(s).Select(m => (object?)m.Value) : [value];
            foreach (object? item in found)
            {
                string id = CanonicalEventId(item);
                if (id.Length > 0 && !result.Contains(id))
                {
                    result.Add(id);
                }
            }
        }
        return result;
    }

    /// <summary>_decision_range_ids: [first, last] pairs (or start_event/end_event objects); a single ID is a one-event range.</summary>
    public static List<(string First, string Last)> DecisionRangeIds(object? raw)
    {
        var result = new List<(string, string)>();
        foreach (object? item in raw as List<object?> ?? [])
        {
            List<string> ids;
            if (item is Dictionary<string, object?> map)
            {
                object? left = FirstTruthy(map, "start_event", "from", "start");
                object? right = FirstTruthy(map, "end_event", "to", "end");
                ids = DecisionIds(new List<object?> { left, right });
            }
            else
            {
                ids = DecisionIds(item);
            }
            if (ids.Count >= 2)
            {
                result.Add((ids[0], ids[1]));
            }
            else if (ids.Count == 1)
            {
                result.Add((ids[0], ids[0]));
            }
        }
        return result;
    }

    private static object? FirstTruthy(Dictionary<string, object?> map, params string[] keys)
    {
        object? value = null;
        foreach (string key in keys)
        {
            value = map.GetValueOrDefault(key);
            if (PyObj.Truthy(value))
            {
                return value;
            }
        }
        return value;
    }

    /// <summary>
    /// _project_legacy_seconds: old free-second answers become the complete writable events they
    /// touch; read-only neighbours are recorded, never cut; anything unmappable fails the batch.
    /// </summary>
    public static Dictionary<string, object?> ProjectLegacySeconds(object? raw, EditorBatch batch, double duration)
    {
        double lower = Math.Max(0.0, Math.Min(batch.Start, duration));
        double upper = Math.Max(lower, Math.Min(batch.End, duration));
        var accepted = new List<object?>();
        var rejectedContext = new List<object?>();
        var projectedRows = new List<object?>();
        var unmapped = new List<object?>();
        var spans = new List<Interval>();
        foreach (object? item in raw as List<object?> ?? [])
        {
            if (!TryPair(item, out double originalLeft, out double originalRight))
            {
                unmapped.Add(item is List<object?> list ? new List<object?>(list) : new List<object?> { PyObj.Str(item) });
                continue;
            }
            if (originalRight < originalLeft)
            {
                (originalLeft, originalRight) = (originalRight, originalLeft);
            }
            foreach (TimelineEvent e in batch.ReadonlyEvents)
            {
                if (originalLeft < e.B && originalRight > e.A && e.EventId.Length > 0 && !rejectedContext.Contains(e.EventId))
                {
                    rejectedContext.Add(e.EventId);
                }
            }
            double left = Math.Max(lower, Math.Min(originalLeft, upper));
            double right = Math.Max(lower, Math.Min(originalRight, upper));
            if (right - left < 0.2)
            {
                unmapped.Add(new List<object?> { originalLeft, originalRight });
                continue;
            }
            var selected = batch.Events.Where(e => left < e.B && right > e.A).ToList();
            if (selected.Count == 0)
            {
                unmapped.Add(new List<object?> { originalLeft, originalRight });
                continue;
            }
            double projectedLeft = selected.Min(e => e.A), projectedRight = selected.Max(e => e.B);
            var ids = selected.Select(e => e.EventId).ToList();
            foreach (string id in ids)
            {
                if (!accepted.Contains(id))
                {
                    accepted.Add(id);
                }
            }
            spans.Add(new Interval(projectedLeft, projectedRight));
            projectedRows.Add(new Dictionary<string, object?>
            {
                ["seconds"] = new List<object?> { Py.Round(originalLeft, 3), Py.Round(originalRight, 3) },
                ["event_ids"] = ids.Cast<object?>().ToList(),
                ["projected"] = new List<object?> { Py.Round(projectedLeft, 3), Py.Round(projectedRight, 3) },
            });
        }
        return new Dictionary<string, object?>
        {
            ["delete"] = CleanDelete(spans, duration),
            ["accepted_event_ids"] = accepted,
            ["rejected_context_ids"] = rejectedContext,
            ["projected_from_seconds"] = projectedRows,
            ["unmapped_seconds"] = unmapped,
            ["projection_failed"] = unmapped.Count > 0,
        };
    }

    /// <summary>float(item[0]), float(item[1]) the way Python reads a list or a string; false where it raises TypeError/ValueError/IndexError.</summary>
    private static bool TryPair(object? item, out double left, out double right)
    {
        left = right = 0;
        IReadOnlyList<object?> values;
        switch (item)
        {
            case List<object?> list:
                values = list;
                break;
            case string s:
                values = PyText.CodePoints(s).Select(c => (object?)char.ConvertFromUtf32(c)).ToList();
                break;
            case Dictionary<string, object?>:
                throw new InvalidOperationException("模型的删除区间格式无效（KeyError: 0）");
            default:
                return false;
        }
        if (values.Count < 2 || values[0] is List<object?> or Dictionary<string, object?> or null || values[1] is List<object?> or Dictionary<string, object?> or null)
        {
            return false;
        }
        if (PyObj.Float(values[0]) is not double a || PyObj.Float(values[1]) is not double b)
        {
            return false;
        }
        left = a;
        right = b;
        return true;
    }

    /// <summary>_resolve_batch_decisions: decisions authorised against this batch's writable events only.</summary>
    public static Dictionary<string, object?> ResolveBatchDecisions(Dictionary<string, object?> plan, EditorBatch batch, double duration)
    {
        var events = batch.Events;
        var lookup = new Dictionary<string, TimelineEvent>();
        var order = new Dictionary<string, int>();
        foreach (TimelineEvent e in events)
        {
            if (e.EventId.Length > 0 && !lookup.ContainsKey(e.EventId))
            {
                order[e.EventId] = lookup.Count;
            }
            if (e.EventId.Length > 0)
            {
                lookup[e.EventId] = e;
            }
        }
        var readonlyIds = batch.ReadonlyEventIds.ToHashSet();
        if (!plan.ContainsKey("delete_events") && !plan.ContainsKey("delete_ranges"))
        {
            var projected = ProjectLegacySeconds(plan.GetValueOrDefault("delete"), batch, duration);
            return new Dictionary<string, object?>
            {
                ["delete"] = projected["delete"],
                ["decision_mode"] = "legacy_seconds_projected",
                ["requested_event_ids"] = new List<object?>(),
                ["accepted_event_ids"] = projected["accepted_event_ids"],
                ["accepted_ranges"] = new List<object?>(),
                ["rejected_context_ids"] = projected["rejected_context_ids"],
                ["rejected_unknown_ids"] = new List<object?>(),
                ["projected_from_seconds"] = projected["projected_from_seconds"],
                ["projection_failed"] = projected["projection_failed"],
                ["unmapped_seconds"] = projected["unmapped_seconds"],
            };
        }
        object? rawEvents = plan.GetValueOrDefault("delete_events");
        object? rawRanges = plan.GetValueOrDefault("delete_ranges");
        var requested = DecisionIds(PyObj.Truthy(rawEvents) ? rawEvents : new List<object?>());
        var requestedRanges = DecisionRangeIds(PyObj.Truthy(rawRanges) ? rawRanges : new List<object?>());
        var accepted = new List<string>();
        var acceptedRanges = new List<object?>();
        var rejectedContext = new List<string>();
        var rejectedUnknown = new List<string>();
        var spans = new List<Interval>();
        void Reject(string id)
        {
            var target = readonlyIds.Contains(id) ? rejectedContext : rejectedUnknown;
            if (!target.Contains(id))
            {
                target.Add(id);
            }
        }
        foreach (string id in requested)
        {
            if (!lookup.TryGetValue(id, out TimelineEvent? e))
            {
                Reject(id);
                continue;
            }
            if (!accepted.Contains(id))
            {
                accepted.Add(id);
            }
            spans.Add(new Interval(e.A, e.B));
        }
        foreach (var (leftId, rightId) in requestedRanges)
        {
            if (!lookup.ContainsKey(leftId) || !lookup.ContainsKey(rightId))
            {
                if (!lookup.ContainsKey(leftId))
                {
                    Reject(leftId);
                }
                if (!lookup.ContainsKey(rightId))
                {
                    Reject(rightId);
                }
                continue;
            }
            int first = Math.Min(order[leftId], order[rightId]), last = Math.Max(order[leftId], order[rightId]);
            var selected = events.Skip(first).Take(last - first + 1).ToList();
            spans.Add(new Interval(selected.Min(e => e.A), selected.Max(e => e.B)));
            acceptedRanges.Add(new List<object?> { events[first].EventId, events[last].EventId });
            foreach (TimelineEvent e in selected)
            {
                if (!accepted.Contains(e.EventId))
                {
                    accepted.Add(e.EventId);
                }
            }
        }
        return new Dictionary<string, object?>
        {
            ["delete"] = CleanDelete(spans, duration),
            ["decision_mode"] = "event_ids",
            ["requested_event_ids"] = requested.Cast<object?>().ToList(),
            ["requested_ranges"] = requestedRanges.Select(r => (object?)new List<object?> { r.First, r.Last }).ToList(),
            ["accepted_event_ids"] = accepted.Cast<object?>().ToList(),
            ["accepted_ranges"] = acceptedRanges,
            ["rejected_context_ids"] = rejectedContext.Cast<object?>().ToList(),
            ["rejected_unknown_ids"] = rejectedUnknown.Cast<object?>().ToList(),
        };
    }

    /// <summary>_clean_script_text: whitespace collapsed, cut to <paramref name="limit"/> characters.</summary>
    public static string CleanScriptText(object? value, int limit) => PyText.Slice(Collapse(PyObj.Truthy(value) ? PyObj.Str(value) : ""), 0, limit);

    /// <summary>_script_context: the writer's mainline and the script sections this batch overlaps.</summary>
    public static (string Text, List<Dictionary<string, object?>> Sections) ScriptContext(Dictionary<string, object?>? script, double start, double end, string level)
    {
        script ??= new Dictionary<string, object?>();
        string mainline = CleanScriptText(script.GetValueOrDefault("mainline"), 120) is { Length: > 0 } m ? m : "（未提供主线）";
        string scriptLevel = CleanScriptText(script.GetValueOrDefault("cut_level"), 24) is { Length: > 0 } l ? l : "未知";
        string strategy = CleanScriptText(script.GetValueOrDefault("strategy"), 220);
        var matched = new List<Dictionary<string, object?>>();
        object? sections = script.GetValueOrDefault("sections");
        if (PyObj.Truthy(sections) && sections is List<object?> list)
        {
            for (int index = 1; index <= list.Count; index++)
            {
                if (list[index - 1] is not Dictionary<string, object?> section
                    || section.GetValueOrDefault("start") is List<object?> or Dictionary<string, object?> or null
                    || section.GetValueOrDefault("end") is List<object?> or Dictionary<string, object?> or null
                    || PyObj.Float(section.GetValueOrDefault("start")) is not double sectionStart
                    || PyObj.Float(section.GetValueOrDefault("end")) is not double sectionEnd)
                {
                    continue;
                }
                if (sectionEnd <= start || sectionStart >= end)
                {
                    continue;
                }
                matched.Add(new Dictionary<string, object?>
                {
                    ["index"] = (long)index,
                    ["start"] = sectionStart,
                    ["end"] = sectionEnd,
                    ["title"] = CleanScriptText(section.GetValueOrDefault("title"), 80) is { Length: > 0 } t ? t : "（未命名）",
                    ["advice"] = CleanScriptText(section.GetValueOrDefault("advice"), 100) is { Length: > 0 } a ? a : "（未给取舍建议）",
                });
            }
        }
        var lines = new List<string> { "【编剧剧本（全局只读目标）】", "主线：" + mainline, $"当前设置力度：{level}；剧本产出力度：{scriptLevel}" };
        if (strategy.Length > 0)
        {
            lines.Add("力度策略：" + strategy);
        }
        if (matched.Count > 0)
        {
            foreach (var section in matched.Take(8))
            {
                lines.Add($"剧本章S{section["index"]} {F2((double)section["start"]!)}-{F2((double)section["end"]!)}｜{section["title"]}｜取舍={section["advice"]}");
            }
        }
        else
        {
            lines.Add("本批没有匹配到剧本章节；仍须服从全局主线和当前力度。");
        }
        return (string.Join("\n", lines), matched);
    }

    /// <summary>
    /// _ask_batches: every batch asked in turn; decisions authorised and mapped to seconds; the
    /// sentence budget of the strength (or of the exact keep target ±5 points) enforced by the code.
    /// </summary>
    public static EditorPlan AskBatches(IChatModel llm, IReadOnlyList<EditorBatch> batches, string level, double duration, Action<string> log,
        Dictionary<string, object?>? script = null, IReadOnlyList<EditorUnit>? units = null, double? targetKeepRatio = null, CancellationToken cancel = default)
    {
        if (batches.Count == 0)
        {
            throw new InvalidOperationException("没有可供模型判断的章节");
        }
        var delete = new List<Interval>();
        var reasons = new List<string>();
        var audit = new List<Dictionary<string, object?>>();
        int total = batches.Count;
        string levelNote = $"当前剪辑力度：{level}。{(LevelEditorRules.TryGetValue(level, out string? rule) ? rule : LevelEditorRules["medium"])}";
        units ??= [];
        var (keepLow, keepHigh) = LevelKeepRange.TryGetValue(level, out var range) ? range : LevelKeepRange["medium"];
        if (targetKeepRatio is { } target)
        {
            target = Math.Max(0.15, Math.Min(1.0, target));
            keepLow = Math.Max(0.15, target - 0.05);
            keepHigh = Math.Min(1.0, target + 0.05);
            levelNote += $"\n全片目标约保留 {Py.FormatFixed(target * 100.0, 0)}%，允许为保证语义完整浮动约 ±5 个百分点。"
                + "重要内容可以多留，重复和跑题可以少留，但全片合计应尽量接近目标。";
        }
        double maxDrop = 1.0 - keepLow;
        long budget = units.Count > 0 ? Math.Max(1, Py.RoundToInteger(units.Count * maxDrop)) : 0;
        long used = 0;
        if (budget > 0)
        {
            log($"   台词预算：{units.Count} 句，{level} 目标保留 {D(keepLow * 100)}%~{D(keepHigh * 100)}%（最多删 {budget} 句）");
        }
        string scriptMainline = script is null ? "" : CleanScriptText(script.GetValueOrDefault("mainline"), 120);
        string scriptLevel = script is null ? "" : PyObj.Truthy(script.GetValueOrDefault("cut_level")) ? PyObj.Str(script["cut_level"]) : "";
        for (int number = 1; number <= total; number++)
        {
            cancel.ThrowIfCancellationRequested();
            EditorBatch batch = batches[number - 1];
            if (budget > 0 && used >= budget)
            {
                log($"   台词预算已用完（{used}/{budget} 句）：剩余 {total - number + 1} 批不再向模型要删除");
                break;
            }
            double start = batch.Start, end = batch.End;
            var (scriptNote, scriptSections) = ScriptContext(script, start, end, level);
            var coreIds = batch.CoreEventIds.Count > 0 ? batch.CoreEventIds : batch.EventIds;
            string before = batch.ContextBefore is { Length: > 0 } b ? b : "（无）";
            string after = batch.ContextAfter is { Length: > 0 } a ? a : "（无）";
            string budgetNote = "";
            if (budget > 0)
            {
                budgetNote = $"台词预算：全片 {units.Count} 句台词。本力度目标保留 {D(keepLow * 100)}%~{D(keepHigh * 100)}%"
                    + $"（差不多就行，不用精确）；已删 {used} 句，最多还能删 {Math.Max(0, budget - used)} 句，删过头的内容不会被执行。\n";
            }
            string prompt = $"{levelNote}\n{scriptNote}\n{budgetNote}"
                + $"这是全片第 {number}/{total} 批，当前批核心范围 {F2(start)}~{F2(end)}s。\n"
                + $"【前一批只读上下文｜不可删除：{Ids(batch.ReadonlyBeforeIds)}】\n{before}\n"
                + $"【当前批可写事件｜只允许这些 ID：{Ids(coreIds)}】\n{batch.Body}\n"
                + $"【后一批只读上下文｜不可删除：{Ids(batch.ReadonlyAfterIds)}】\n{after}\n"
                + "只能用当前批可写 ID 填 delete_events/delete_ranges；只读 ID 与自行填写的秒数一律不会执行。";
            log($"   模型分批：{number}/{total}（{F1(start)}~{F1(end)}s，第 {string.Join(",", batch.Chapters)} 章）");
            Dictionary<string, object?> plan = AskPlan(llm, prompt, log, cancel)
                ?? throw new InvalidOperationException($"模型第 {number}/{total} 批没有给出可用剪辑单（两次都不是 JSON）");
            var decision = ResolveBatchDecisions(plan, batch, duration);
            if (decision.GetValueOrDefault("projection_failed") is true)
            {
                throw new InvalidOperationException($"模型第 {number}/{total} 批仍使用无法安全映射的自由秒数，已拒绝执行");
            }
            var batchDelete = (List<Interval>)decision["delete"]!;
            if (budget > 0 && batchDelete.Count > 0)
            {
                var allowed = new List<Interval>();
                foreach (Interval span in batchDelete)
                {
                    int count = UnitsIn([span], units);
                    if (used + count <= budget)
                    {
                        allowed.Add(span);
                        used += count;
                    }
                    else
                    {
                        log($"   预算封顶：丢弃一段删除（{F1(span.Start)}~{F1(span.End)}s，含 {count} 句台词；已用 {used}/{budget} 句）");
                    }
                }
                if (allowed.Count != batchDelete.Count)
                {
                    log($"   本批删除被力度预算压到 {allowed.Count} 段（原 {batchDelete.Count} 段）");
                }
                batchDelete = allowed;
            }
            object? reasonValue = plan.GetValueOrDefault("reason");
            string reason = Py.Strip(PyObj.Truthy(reasonValue) ? PyObj.Str(reasonValue) : "");
            if (reason.Length > 0)
            {
                reasons.Add($"第{number}批：{reason}");
            }
            delete.AddRange(batchDelete);
            List<object?> Field(string key) => PyObj.Truthy(decision.GetValueOrDefault(key)) ? (List<object?>)decision[key]! : [];
            audit.Add(new Dictionary<string, object?>
            {
                ["batch"] = (long)number,
                ["start"] = Py.Round(start, 3),
                ["end"] = Py.Round(end, 3),
                ["chapters"] = batch.Chapters.Select(c => (object?)(long)c).ToList(),
                ["event_ids"] = batch.EventIds.Cast<object?>().ToList(),
                ["readonly_before_ids"] = batch.ReadonlyBeforeIds.Cast<object?>().ToList(),
                ["readonly_after_ids"] = batch.ReadonlyAfterIds.Cast<object?>().ToList(),
                ["decision_mode"] = decision["decision_mode"],
                ["requested_event_ids"] = Field("requested_event_ids"),
                ["requested_ranges"] = Field("requested_ranges"),
                ["accepted_event_ids"] = Field("accepted_event_ids"),
                ["accepted_ranges"] = Field("accepted_ranges"),
                ["rejected_context_ids"] = Field("rejected_context_ids"),
                ["rejected_unknown_ids"] = Field("rejected_unknown_ids"),
                ["projected_from_seconds"] = Field("projected_from_seconds"),
                ["unmapped_seconds"] = Field("unmapped_seconds"),
                ["script_mainline"] = scriptMainline,
                ["script_level"] = scriptLevel,
                ["script_sections"] = scriptSections.Cast<object?>().ToList(),
                ["body_chars"] = (long)PyText.Length(batch.Body),
                ["delete"] = batchDelete.Select(s => (object?)new List<object?> { Py.Round(s.Start, 3), Py.Round(s.End, 3) }).ToList(),
                ["reason"] = reason,
            });
        }
        return new EditorPlan(delete, string.Join("；", reasons), reasons, audit);
    }

    /// <summary>_clean_delete: clamped into the video, shorter than 0.2 s dropped, overlaps (and gaps up to 50 ms) merged.</summary>
    public static List<Interval> CleanDelete(IEnumerable<Interval> raw, double duration)
    {
        var spans = new List<Interval>();
        foreach (Interval item in raw)
        {
            double a = Math.Max(0.0, Math.Min(item.Start, duration));
            double b = Math.Max(0.0, Math.Min(item.End, duration));
            if (b - a >= 0.2)
            {
                spans.Add(new Interval(a, b));
            }
        }
        spans.Sort((x, y) => x.Start != y.Start ? x.Start.CompareTo(y.Start) : x.End.CompareTo(y.End));
        var merged = new List<Interval>();
        foreach (Interval s in spans)
        {
            if (merged.Count > 0 && s.Start <= merged[^1].End + 0.05)
            {
                merged[^1] = new Interval(merged[^1].Start, Math.Max(merged[^1].End, s.End));
            }
            else
            {
                merged.Add(s);
            }
        }
        return merged;
    }

    /// <summary>The kept timeline: the video minus the deletions, pieces under 0.3 s dropped, times rounded to 10 ms.</summary>
    public static List<Interval> KeepSpans(IReadOnlyCollection<Interval> delete, double duration) =>
        SmartCut.Core.Editing.AutoCut.Subtract([new Interval(0.0, duration)], delete)
            .Where(s => s.End - s.Start >= 0.3)
            .Select(s => new Interval(Py.Round(s.Start, 2), Py.Round(s.End, 2)))
            .ToList();

    /// <summary>_voiced_start: the first second louder than <paramref name="floorDb"/> in analysis.audio_1s (minus 150 ms), else the first sentence.</summary>
    public static double VoicedStart(IReadOnlyList<object?> audio1s, IReadOnlyList<(double Start, double End, string Text)> segments, double floorDb = -45.0)
    {
        for (int index = 0; index < audio1s.Count; index++)
        {
            if (audio1s[index] is not (List<object?> or Dictionary<string, object?> or null) && PyObj.Float(audio1s[index]) is double value && value > floorDb)
            {
                return Math.Max(0.0, index - 0.15);
            }
        }
        return segments.Count > 0 ? segments[0].Start : 0.0;
    }

    /// <summary>
    /// _first_voiced_near's envelope: the first run of <paramref name="needSeconds"/> of 20 ms frames
    /// whose peak is above <paramref name="floorDb"/>, in samples decoded from <paramref name="start"/>.
    /// </summary>
    public static double FirstVoiced(ReadOnlySpan<float> audio, double start, int sampleRate = 16000, double floorDb = -45.0, double needSeconds = 0.12)
    {
        int frame = (int)(sampleRate * 0.02);
        int count = frame > 0 ? audio.Length / frame : 0;
        if (count < 1)
        {
            return start;
        }
        int need = Math.Max(1, (int)Py.RoundToInteger(needSeconds / 0.02));
        int run = 0;
        for (int index = 0; index < count; index++)
        {
            float peak = 0f;
            foreach (float sample in audio.Slice(index * frame, frame))
            {
                peak = Math.Max(peak, Math.Abs(sample));
            }
            float db = 20f * (float)Math.Log10(Math.Max(peak, 1e-9f));
            if (db > floorDb)
            {
                run++;
                if (run >= need)
                {
                    return start + Math.Max(0.0, (index - need + 1) * 0.02);
                }
            }
            else
            {
                run = 0;
            }
        }
        return start;
    }

    /// <summary>_enforce_opening: the video starts with a voice; silence before the first voice (beyond 0.5 s) is cut from the first span.</summary>
    public static List<Interval> EnforceOpening(List<Interval> keep, double firstVoice, Action<string> log)
    {
        if (keep.Count == 0)
        {
            return keep;
        }
        var (a, b) = (keep[0].Start, keep[0].End);
        if (a >= firstVoice - 0.2 || firstVoice - a <= 0.5)
        {
            return keep;
        }
        double headCut = Math.Min(firstVoice, b);
        if (headCut - a < 0.3)
        {
            return keep;
        }
        log($"   开头修正：删掉 {F1(a)}~{F1(headCut)}s 的无声/空场，让第一句人声提前出现");
        return [new Interval(headCut, b), .. keep.Skip(1)];
    }

    /// <summary>_coverage_report: what was kept, and how many sentences survive.</summary>
    public static void CoverageReport(IReadOnlyList<Interval> keep, IReadOnlyList<EditorUnit> units, double duration, Action<string> log)
    {
        double kept = Py.Sum(keep.Select(s => s.End - s.Start));
        double dropped = duration - kept;
        log($"   代码核对：保留 {keep.Count} 段 / {F1(kept)} 秒（原 {F1(duration)} 秒，删掉 {F1(dropped)} 秒 = {Py.FormatFixed(duration != 0 ? dropped / duration * 100 : 0, 0)}%）");
        if (units.Count == 0)
        {
            return;
        }
        int covered = units.Count(u => keep.Any(s => u.A < s.End - 0.05 && u.B > s.Start + 0.05));
        log($"   台词存活：{covered}/{units.Count} 句（{Py.FormatFixed(covered / (double)units.Count * 100, 0)}%）");
    }

    private static string Ids(IReadOnlyList<string> ids) => ids.Count > 0 ? string.Join(",", ids) : "无";

    private static string Collapse(string text) => string.Join(" ", PyText.SplitWhitespace(text ?? ""));

    [GeneratedRegex(@"\{.*\}", RegexOptions.Singleline)]
    private static partial Regex OuterObject();

    [GeneratedRegex(@"//[^\n]*")]
    private static partial Regex LineComment();

    [GeneratedRegex(@",\s*([}\]])")]
    private static partial Regex TrailingComma();

    [GeneratedRegex(@"\A\s*([UGug])(\d{1,8})\s*\z")]
    private static partial Regex EventIdText();

    [GeneratedRegex(@"[UGug]\d{1,8}")]
    private static partial Regex EventIdFind();
}
