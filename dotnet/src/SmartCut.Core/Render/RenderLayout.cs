namespace SmartCut.Core.Render;

/// <summary>How render() laid the kept spans out: the pieces, and how many of them are crossfades.</summary>
public sealed record RenderLayout(IReadOnlyList<RenderPiece> Pieces, int Crossfades)
{
    /// <summary>
    /// render()'s step 1: crossfade and short video fade seams become a shortened trim plus a
    /// bridge, an optional micro bridge softens hard cuts, a chapter card fades out to black and
    /// the next piece fades in, sound glue becomes an audio bridge, and every other piece is a
    /// plain trim carrying its seam tone EQ. <paramref name="seamKinds"/> are the judged kinds by
    /// seam index; the transition settings are conf["transition"].
    /// </summary>
    public static RenderLayout Build(
        IReadOnlyList<Interval> spans,
        IReadOnlyDictionary<int, string> seamKinds,
        IReadOnlyDictionary<string, object?> transition,
        SeamPrecheckResult prechecks)
    {
        var work = spans.ToList();
        var pieces = new List<RenderPiece>();
        var fadeInAt = new HashSet<int>();
        double videoFade = Transitions.NumberOr(transition, "chapter_fade_video", 0.30, 0.30);
        double audioFade = Transitions.NumberOr(transition, "chapter_fade_audio", 0.16, 0.16);
        double microBridge = Transitions.NumberOr(transition, "micro_bridge", 0, 0);
        int crossfades = 0;
        int i = 0;
        while (i < work.Count)
        {
            var (a, b) = (work[i].Start, work[i].End);
            string? kind = seamKinds.TryGetValue(i, out string? found) ? found : null;
            if (kind is "crossfade" or "vfade" && i + 1 < work.Count)
            {
                var (na, nb) = (work[i + 1].Start, work[i + 1].End);
                double want = kind == "crossfade"
                    ? PyObj.Float(transition["crossfade"]) ?? throw new InvalidDataException("transition.crossfade 不是数字")
                    : Transitions.Number(transition, "vfade", 0.22);
                double d = Py.Min(Py.Min(want, (b - a) * 0.5), (nb - na) * 0.5);
                if (d > 0.05)
                {
                    pieces.Add(new TrimPiece(a, b - d));
                    if (kind == "vfade")
                    {
                        double audio = Transitions.NumberOr(transition, "vfade_audio", d, d);
                        pieces.Add(new BridgePiece(new Interval(b - d, b), new Interval(na, na + d), Py.Min(audio, d)));
                    }
                    else
                    {
                        pieces.Add(new BridgePiece(new Interval(b - d, b), new Interval(na, na + d)));
                    }
                    work[i + 1] = new Interval(na + d, nb);
                    crossfades++;
                    i++;
                    continue;
                }
            }
            if (kind == "cut" && microBridge > 0.02 && i + 1 < work.Count)
            {
                var (na, nb) = (work[i + 1].Start, work[i + 1].End);
                double d = Py.Min(Py.Min(microBridge, (b - a) * 0.5), (nb - na) * 0.5);
                if (d > 0.02)
                {
                    pieces.Add(new TrimPiece(a, b - d));
                    pieces.Add(new BridgePiece(new Interval(b - d, b), new Interval(na, na + d), d));
                    work[i + 1] = new Interval(na + d, nb);
                    crossfades++;
                    i++;
                    continue;
                }
            }
            if (prechecks.Cards.TryGetValue(i, out double card) && i + 1 < work.Count)
            {
                pieces.Add(new TrimPiece(a, b, "out", videoFade, audioFade));
                pieces.Add(new ChapterPiece(card));
                fadeInAt.Add(i + 1);
                i++;
                continue;
            }
            if (kind == "cut" && prechecks.Glue.TryGetValue(i, out double glue) && i + 1 < work.Count)
            {
                var (na, nb) = (work[i + 1].Start, work[i + 1].End);
                double d = Py.Min(Py.Min(glue, (b - a) * 0.5), (nb - na) * 0.5);
                if (d > 0.05)
                {
                    pieces.Add(new TrimPiece(a, b - d));
                    pieces.Add(new AudioBridgePiece(new Interval(b - d, b), new Interval(na, na + d), d));
                    work[i + 1] = new Interval(na + d, nb);
                    crossfades++;
                    i++;
                    continue;
                }
            }
            var (head, tail) = prechecks.Tone.GetValueOrDefault(i, (0.0, 0.0));
            pieces.Add(fadeInAt.Contains(i)
                ? new TrimPiece(a, b, "in", videoFade, audioFade, head, tail)
                : new TrimPiece(a, b, "", 0.30, 0.16, head, tail));
            i++;
        }
        return new RenderLayout(pieces, crossfades);
    }

    /// <summary>
    /// Which renderer makes these pieces: one source decode when every piece allows it and
    /// render.single_decode is not off, otherwise the segmented renderer, with the reason; and
    /// the two lines render() logs about it.
    /// </summary>
    public (bool Single, string Reason, string[] Log) Engine(IReadOnlyDictionary<string, object?> render)
    {
        var (single, reason) = RenderCommand.SingleDecodeEligibility(Pieces);
        if (!PyObj.Truthy(render.TryGetValue("single_decode", out object? wanted) ? wanted : true))
        {
            (single, reason) = (false, "配置显式使用兼容渲染器");
        }
        string[] log =
        [
            $"开始渲染：{Pieces.Count} 个片段（其中 {Crossfades} 处叠化）",
            single
                ? "渲染引擎：单输入时间轴（原素材只打开、顺序解码一次）"
                : $"渲染引擎：兼容分段（{(reason.Length > 0 ? reason : "特殊时间线")}；会重复读取原素材）",
        ];
        return (single, reason, log);
    }

    /// <summary>
    /// render()'s step 2: the legacy timeline rows (output start, source start, duration, each to
    /// 1 ms; a bridge counts from its outgoing side, an audio bridge from its incoming picture),
    /// the output range of every chapter card, and after each source piece whether its seam is
    /// smooth (a picture crossfade) or hard.
    /// </summary>
    public static (List<Subtitles.Remap.TimelineRow> Timeline, List<(double Start, double End)> ChapterRanges, List<(double At, string Kind)> SeamKinds)
        Timeline(IReadOnlyList<RenderPiece> pieces)
    {
        var timeline = new List<Subtitles.Remap.TimelineRow>();
        var chapters = new List<(double, double)>();
        var seams = new List<(double, string)>();
        double cursor = 0.0;
        for (int k = 0; k < pieces.Count; k++)
        {
            RenderPiece piece = pieces[k];
            double duration, sourceStart;
            switch (piece)
            {
                case ChapterPiece chapter:
                    chapters.Add((Py.Round(cursor, 3), Py.Round(cursor + chapter.Duration, 3)));
                    cursor += chapter.Duration;
                    continue;
                case TrimPiece trim:
                    duration = Py.Max(0.0, trim.End - trim.Start);
                    sourceStart = trim.Start;
                    break;
                case AudioBridgePiece audio:
                    duration = Py.Min(audio.Left.End - audio.Left.Start, audio.Right.End - audio.Right.Start);
                    sourceStart = audio.Right.Start;
                    break;
                case BridgePiece bridge:
                    duration = Py.Max(bridge.Left.End - bridge.Left.Start, bridge.Right.End - bridge.Right.Start);
                    sourceStart = bridge.Left.Start;
                    break;
                default:
                    throw new ArgumentException($"unknown render piece: {piece}", nameof(pieces));
            }
            timeline.Add(new Subtitles.Remap.TimelineRow(Py.Round(cursor, 3), Py.Round(sourceStart, 3), Py.Round(duration, 3)));
            bool nextIsBridge = k + 1 < pieces.Count && pieces[k + 1] is BridgePiece;
            bool smooth = piece is BridgePiece || (nextIsBridge && piece is not AudioBridgePiece);
            seams.Add((Py.Round(cursor + duration, 3), smooth ? "smooth" : "hard"));
            cursor += duration;
        }
        return (timeline, chapters, seams);
    }
}
