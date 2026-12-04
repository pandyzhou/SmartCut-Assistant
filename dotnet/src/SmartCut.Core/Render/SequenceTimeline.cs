using System.Security.Cryptography;
using System.Text;

namespace SmartCut.Core.Render;

/// <summary>A piece of the rendered video, as autocut.render lays them out.</summary>
public abstract record RenderPiece(string Kind);

/// <summary>
/// Source seconds Start..End played as they are. The rest are the renderer's extras on the
/// piece tuple ("trim", a, b, tag, video fade, audio fade, EQ head dB, EQ tail dB): a chapter
/// card fades the piece "out" or "in", and seam tone alignment may shelve its head or tail.
/// </summary>
public sealed record TrimPiece(
    double Start,
    double End,
    string Tag = "",
    double VideoFade = 0.30,
    double AudioFade = 0.16,
    double EqHead = 0.0,
    double EqTail = 0.0) : RenderPiece("trim");

/// <summary>
/// A crossfade: the end of Left (outgoing) under the start of Right (incoming), picture and
/// sound. AudioDuration (the tuple's fourth item) may make the sound crossfade shorter.
/// </summary>
public sealed record BridgePiece(Interval Left, Interval Right, double? AudioDuration = null) : RenderPiece("bridge");

/// <summary>A hard picture cut to Right with the sound crossfaded from Left over AudioDuration.</summary>
public sealed record AudioBridgePiece(Interval Left, Interval Right, double? AudioDuration = null) : RenderPiece("audio_bridge");

/// <summary>A synthetic chapter card with no source media.</summary>
public sealed record ChapterPiece(double Duration) : RenderPiece("chapter");

/// <summary>One lane of a piece: which source seconds play where in the output. SourceTrack only on audio lanes.</summary>
public sealed record LaneMapping(
    string Lane,
    string Role,
    double OutputStart,
    double OutputEnd,
    double SourceStart,
    double SourceEnd,
    double Rate,
    int? SourceTrack);

/// <summary>How a piece joins: a chapter card (Synthetic), or a bridge with its video/audio transition and duration.</summary>
public sealed record PieceTransition(string Kind, bool? Synthetic = null, string? Video = null, string? Audio = null, double? Duration = null);

public sealed record TimelinePiece(
    string Id,
    string Kind,
    double OutputStart,
    double OutputEnd,
    double Duration,
    IReadOnlyList<LaneMapping> Video,
    IReadOnlyList<LaneMapping> Audio,
    PieceTransition? Transition);

/// <summary>The source file a timeline was rendered from; size and mtime when it could be read.</summary>
public sealed record SourceInfo(string Path, long? Size = null, long? MtimeNs = null);

/// <summary>
/// The Premiere-style lane map of a rendered video (schema smartcut.sequence-timeline v2):
/// unlike the legacy one-source-per-row timeline it can say that two sources play at once,
/// which crossfades and audio bridges need for subtitles and delivery checks.
/// </summary>
public sealed record SequenceTimeline(
    SourceInfo? Source,
    double Duration,
    IReadOnlyList<int> SelectedAudioTracks,
    IReadOnlyList<TimelinePiece> Pieces,
    string SequenceRevision)
{
    public const string Schema = "smartcut.sequence-timeline";
    public const int SchemaVersion = 2;

    /// <summary>
    /// autocut.build_sequence_timeline. Audio tracks are 0-based: <paramref name="tracks"/>
    /// (default [0]) are selected, <paramref name="fixedTracks"/> (default: the selected ones)
    /// follow the cuts, <paramref name="freeTracks"/> run on continuously from the
    /// <paramref name="pieceOffsets"/>. Null pieces are skipped but keep their number.
    /// </summary>
    public static SequenceTimeline Build(
        IReadOnlyList<RenderPiece?> pieces,
        IReadOnlyList<int>? tracks = null,
        IReadOnlyList<int>? fixedTracks = null,
        IReadOnlyList<int>? freeTracks = null,
        IReadOnlyList<double>? pieceOffsets = null,
        string? source = null)
    {
        IReadOnlyList<int> selected = tracks is { Count: > 0 } ? tracks.ToList() : new List<int> { 0 };
        IReadOnlyList<int> fixedLanes = (fixedTracks ?? selected).ToList();
        IReadOnlyList<int> freeLanes = (freeTracks ?? Array.Empty<int>()).ToList();
        IReadOnlyList<double> offsets = pieceOffsets ?? Array.Empty<double>();
        var rows = new List<TimelinePiece>();
        double cursor = 0.0;

        for (int index = 0; index < pieces.Count; index++)
        {
            RenderPiece? piece = pieces[index];
            if (piece is null)
            {
                continue;
            }
            double start = cursor;
            double end;
            double duration;
            var video = new List<LaneMapping>();
            var audio = new List<LaneMapping>();
            PieceTransition? transition = null;
            switch (piece)
            {
                case ChapterPiece chapter:
                    duration = Py.Max(0.0, chapter.Duration);
                    end = start + duration;
                    transition = new PieceTransition("chapter", Synthetic: true);
                    break;
                case TrimPiece trim:
                {
                    duration = Py.Max(0.0, trim.End - trim.Start);
                    end = start + duration;
                    video.Add(Lane("V1", trim.Start, trim.End, start, end, "primary"));
                    foreach (int track in fixedLanes)
                    {
                        audio.Add(Lane($"A{track + 1}", trim.Start, trim.End, start, end, "primary", track));
                    }
                    double freeStart = index < offsets.Count ? offsets[index] : trim.Start;
                    foreach (int track in freeLanes)
                    {
                        audio.Add(Lane($"A{track + 1}", freeStart, freeStart + duration, start, end, "continuous", track));
                    }
                    break;
                }
                case BridgePiece or AudioBridgePiece:
                {
                    bool crossfade = piece is BridgePiece;
                    var (left, right) = piece is BridgePiece b ? (b.Left, b.Right) : (((AudioBridgePiece)piece).Left, ((AudioBridgePiece)piece).Right);
                    double leftDuration = Py.Max(0.0, left.End - left.Start);
                    double rightDuration = Py.Max(0.0, right.End - right.Start);
                    duration = crossfade ? Py.Max(leftDuration, rightDuration) : Py.Min(leftDuration, rightDuration);
                    end = start + duration;
                    if (crossfade)
                    {
                        video.Add(Lane("V1", left.Start, left.End, start, end, "outgoing"));
                        video.Add(Lane("V1", right.Start, right.End, start, end, "incoming"));
                    }
                    else
                    {
                        video.Add(Lane("V1", right.Start, right.End, start, end, "primary"));
                    }
                    foreach (int track in fixedLanes)
                    {
                        string lane = $"A{track + 1}";
                        audio.Add(Lane(lane, left.Start, left.End, start, end, "outgoing", track));
                        audio.Add(Lane(lane, right.Start, right.End, start, end, "incoming", track));
                    }
                    double freeStart = index < offsets.Count ? offsets[index] : right.Start;
                    foreach (int track in freeLanes)
                    {
                        audio.Add(Lane($"A{track + 1}", freeStart, freeStart + duration, start, end, "continuous", track));
                    }
                    transition = new PieceTransition(piece.Kind, Video: crossfade ? "crossfade" : "hard_cut", Audio: "crossfade", Duration: Py.Round(duration, 6));
                    break;
                }
                default:
                    throw new ArgumentException($"unknown render piece: {piece}", nameof(pieces));
            }
            rows.Add(new TimelinePiece(
                $"piece_{index + 1:00000}", piece.Kind,
                Py.Round(start, 6), Py.Round(end, 6), Py.Round(duration, 6),
                video, audio, transition));
            cursor = end;
        }

        SourceInfo? sourceInfo = source is null || source.Length == 0 ? null : ReadSource(source);
        var draft = new SequenceTimeline(sourceInfo, Py.Round(cursor, 6), selected, rows, "");
        byte[] canonical = Encoding.UTF8.GetBytes(PyJson.Dumps(draft.ToPython(includeRevision: false)));
        return draft with { SequenceRevision = Convert.ToHexStringLower(SHA256.HashData(canonical)) };
    }

    /// <summary>The timeline as the dict Python builds, for json.dumps and hashing.</summary>
    public Dictionary<string, object?> ToPython(bool includeRevision = true)
    {
        var payload = new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["schema_version"] = SchemaVersion,
            ["source"] = Source is null ? null : SourceToPython(Source),
            ["duration"] = Duration,
            ["selected_audio_tracks"] = SelectedAudioTracks.Select(t => (object?)t).ToList(),
            ["pieces"] = Pieces.Select(p => (object?)PieceToPython(p)).ToList(),
        };
        if (includeRevision)
        {
            payload["sequence_revision"] = SequenceRevision;
        }
        return payload;
    }

    private static LaneMapping Lane(string lane, double sourceStart, double sourceEnd, double outputStart, double outputEnd, string role, int? track = null) =>
        new(lane, role, Py.Round(outputStart, 6), Py.Round(outputEnd, 6), Py.Round(sourceStart, 6), Py.Round(sourceEnd, 6), 1.0, track);

    private static SourceInfo ReadSource(string source)
    {
        string path = NtPath.AbsPath(source);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return new SourceInfo(path);
            }
            long mtimeNs = (info.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100;
            return new SourceInfo(path, info.Length, mtimeNs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SourceInfo(path);
        }
    }

    private static Dictionary<string, object?> SourceToPython(SourceInfo source)
    {
        var map = new Dictionary<string, object?> { ["path"] = source.Path };
        if (source.Size is not null)
        {
            map["size"] = source.Size.Value;
        }
        if (source.MtimeNs is not null)
        {
            map["mtime_ns"] = source.MtimeNs.Value;
        }
        return map;
    }

    private static Dictionary<string, object?> PieceToPython(TimelinePiece piece) => new()
    {
        ["id"] = piece.Id,
        ["kind"] = piece.Kind,
        ["output_start"] = piece.OutputStart,
        ["output_end"] = piece.OutputEnd,
        ["duration"] = piece.Duration,
        ["video"] = piece.Video.Select(m => (object?)LaneToPython(m)).ToList(),
        ["audio"] = piece.Audio.Select(m => (object?)LaneToPython(m)).ToList(),
        ["transition"] = piece.Transition is null ? null : TransitionToPython(piece.Transition),
    };

    private static Dictionary<string, object?> LaneToPython(LaneMapping m)
    {
        var map = new Dictionary<string, object?>
        {
            ["lane"] = m.Lane,
            ["role"] = m.Role,
            ["output_start"] = m.OutputStart,
            ["output_end"] = m.OutputEnd,
            ["source_start"] = m.SourceStart,
            ["source_end"] = m.SourceEnd,
            ["rate"] = m.Rate,
        };
        if (m.SourceTrack is not null)
        {
            map["source_track"] = m.SourceTrack.Value;
        }
        return map;
    }

    private static Dictionary<string, object?> TransitionToPython(PieceTransition t)
    {
        var map = new Dictionary<string, object?> { ["kind"] = t.Kind };
        if (t.Synthetic is not null)
        {
            map["synthetic"] = t.Synthetic.Value;
        }
        if (t.Video is not null)
        {
            map["video"] = t.Video;
        }
        if (t.Audio is not null)
        {
            map["audio"] = t.Audio;
        }
        if (t.Duration is not null)
        {
            map["duration"] = t.Duration.Value;
        }
        return map;
    }

    /// <summary>
    /// autocut.seam_out_times: where each seam falls in the output, the middle of a crossfade
    /// or the boundary of a hard cut. Only trim and bridge pieces are allowed, as in Python;
    /// like the original, a hard cut is only marked once some seam has been marked before it.
    /// </summary>
    public static List<double> SeamOutTimes(IEnumerable<RenderPiece> pieces)
    {
        var output = new List<double>();
        double accumulated = 0.0;
        bool previousBridge = false;
        foreach (RenderPiece piece in pieces)
        {
            switch (piece)
            {
                case BridgePiece bridge:
                {
                    double duration = Py.Min(bridge.Left.End - bridge.Left.Start, bridge.Right.End - bridge.Right.Start);
                    output.Add(accumulated + (duration / 2.0));
                    accumulated += duration;
                    previousBridge = true;
                    break;
                }
                case TrimPiece trim:
                    if (output.Count > 0 && !previousBridge)
                    {
                        output.Add(accumulated);
                    }
                    accumulated += trim.End - trim.Start;
                    previousBridge = false;
                    break;
                default:
                    throw new ArgumentException($"seam_out_times 只接受 trim 和 bridge：{piece}", nameof(pieces));
            }
        }
        return output;
    }
}
