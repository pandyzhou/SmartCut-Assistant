namespace SmartCut.Core.Premiere;

/// <summary>
/// A clip of the Premiere sequence as the panel's host.jsx reports it: Kind "V" or "A",
/// track numbers from 1, timeline start/end and source in/out in seconds.
/// </summary>
public sealed record PrClip(string Kind, long Track, double Start, double End, double In, double Out, string Name, string Path);

/// <summary>A track of the sequence; Muted is unknown (null) when the panel sent nothing.</summary>
public sealed record PrTrack(string Kind, long Track, bool? Muted);

/// <summary>The sequence the panel posted (sync_server.load_sequence).</summary>
public sealed record PrSequence(
    IReadOnlyList<string> Head,
    string Name,
    string ProjectPath,
    IReadOnlyList<PrClip> Clips,
    IReadOnlyList<PrTrack> Tracks)
{
    public IReadOnlyList<PrClip> Video => Clips.Where(c => c.Kind == "V").ToList();

    public IReadOnlyList<PrClip> Audio => Clips.Where(c => c.Kind == "A").ToList();
}

/// <summary>A stretch to delete from one clip, in timeline seconds, with the length it should take away.</summary>
public sealed record PrDeleteRange(double Start, double End, double Expected, int Clip);

/// <summary>One step for the panel: "seek" to T, or press key K ("Ctrl+K", or "Q" expecting to remove Expected seconds).</summary>
public sealed record PrOperation(string Op, double? T = null, string? K = null, double? Expected = null);
