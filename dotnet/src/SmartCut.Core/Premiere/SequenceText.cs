namespace SmartCut.Core.Premiere;

/// <summary>
/// Reads the pipe-separated text the Premiere panel posts to /sequence, the way
/// sync_server.load_sequence does:
/// <code>
/// SEQ|name|videoTracks|audioTracks|seconds
/// PROJECT|path.prproj
/// TRACK|A|2|1                              (muted: 1, 0 or empty)
/// V|track|start|end|in|out|clip name|media path
/// </code>
/// Lines that don't parse are skipped.
/// </summary>
public static class SequenceText
{
    /// <summary>The sequence, or null when the text has no non-blank line.</summary>
    public static PrSequence? Parse(string text)
    {
        var lines = Py.SplitLines(text).Where(line => Py.Strip(line).Length > 0).ToList();
        if (lines.Count == 0)
        {
            return null;
        }
        string[] head = lines[0].Split('|');
        var clips = new List<PrClip>();
        var tracks = new List<PrTrack>();
        string projectPath = "";
        foreach (string line in lines.Skip(1))
        {
            string[] parts = line.Split('|');
            if (parts[0] == "PROJECT" && parts.Length >= 2)
            {
                projectPath = parts[1];
                continue;
            }
            if (parts[0] == "TRACK" && parts.Length >= 3)
            {
                if (Py.TryParseInt(parts[2], out long number))
                {
                    bool? muted = parts.Length > 3 && parts[3].Length > 0 ? parts[3] == "1" : null;
                    tracks.Add(new PrTrack(parts[1], number, muted));
                }
                continue;
            }
            if (parts.Length < 8 || (parts[0] != "V" && parts[0] != "A"))
            {
                continue;
            }
            if (Py.TryParseInt(parts[1], out long track)
                && Py.TryParseFloat(parts[2], out double start)
                && Py.TryParseFloat(parts[3], out double end)
                && Py.TryParseFloat(parts[4], out double sourceIn)
                && Py.TryParseFloat(parts[5], out double sourceOut))
            {
                clips.Add(new PrClip(parts[0], track, start, end, sourceIn, sourceOut, parts[6], parts[7]));
            }
        }
        return new PrSequence(head, head.Length > 1 ? head[1] : "", projectPath, clips, tracks);
    }
}
