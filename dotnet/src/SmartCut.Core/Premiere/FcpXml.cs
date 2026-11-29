using System.Globalization;
using System.Text;

namespace SmartCut.Core.Premiere;

/// <summary>
/// export_xml.build_xml: the kept source spans as a Final Cut Pro 7 XML sequence that Premiere
/// imports (File → Import) as an ordinary timeline, every cut an editable edit point. One video
/// track and one audio track per source audio stream; the defaults are export_xml's constants
/// (60 fps, 1920×1080, 48 kHz). NTSC rates (29.97, 59.94…) get the NTSC flag and frame counts.
/// </summary>
public static class FcpXml
{
    public sealed record Format(double Fps = 60, int Width = 1920, int Height = 1080, int SampleRate = 48000)
    {
        public int Timebase => (int)Math.Max(1, Py.RoundToInteger(Fps));

        public bool Ntsc => Math.Abs(Fps - Timebase) > 0.01 && Math.Abs((Timebase * 1000.0 / 1001.0) - Fps) < 0.01;

        public double FrameRate => Ntsc ? Timebase * 1000.0 / 1001.0 : Timebase;

        public string Rate => $"<rate><timebase>{Timebase}</timebase><ntsc>{(Ntsc ? "TRUE" : "FALSE")}</ntsc></rate>";
    }

    /// <summary>_frames: seconds to whole frames, Python's round (half to even).</summary>
    public static long Frames(double seconds, Format format) => Py.RoundToInteger(seconds * format.FrameRate);

    /// <summary>_path_url: file://localhost/ and the path with forward slashes, percent-encoded (UTF-8) except "/" and ":".</summary>
    public static string PathUrl(string path)
    {
        var sb = new StringBuilder("file://localhost/");
        foreach (byte b in Encoding.UTF8.GetBytes(path.Replace('\\', '/')))
        {
            char c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '/' or ':'))
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    /// <summary>xml.sax.saxutils.escape: &amp;, &lt; and &gt;.</summary>
    public static string Escape(string text) => text.Replace("&", "&amp;").Replace(">", "&gt;").Replace("<", "&lt;");

    private static string FileBlock(string fileId, string source, long durationFrames, Format f)
    {
        string name = Escape(NtPathBase(source));
        string url = Escape(PathUrl(source));
        return string.Join("\n",
            $"      <file id=\"{fileId}\">",
            $"        <name>{name}</name>",
            $"        <pathurl>{url}</pathurl>",
            $"        {f.Rate}",
            $"        <duration>{durationFrames}</duration>",
            "        <media>",
            "          <video>",
            "            <samplecharacteristics>",
            $"              {f.Rate}",
            $"              <width>{f.Width}</width>",
            $"              <height>{f.Height}</height>",
            "              <anamorphic>FALSE</anamorphic>",
            "              <pixelaspectratio>square</pixelaspectratio>",
            "              <fielddominance>none</fielddominance>",
            "            </samplecharacteristics>",
            "          </video>",
            "          <audio>",
            "            <samplecharacteristics>",
            "              <depth>16</depth>",
            $"              <samplerate>{f.SampleRate}</samplerate>",
            "            </samplecharacteristics>",
            "            <channelcount>2</channelcount>",
            "          </audio>",
            "        </media>",
            "      </file>");
    }

    /// <summary>
    /// The XML document build_xml writes: <paramref name="keeps"/> are source seconds, laid end
    /// to end; spans shorter than a frame are skipped (their number is still used up).
    /// </summary>
    public static string Build(string source, IEnumerable<Interval> keeps, double mediaDuration, int audioCount, string name = "SmartCut 剪辑", Format? format = null)
    {
        Format f = format ?? new Format();
        long mediaFrames = Frames(mediaDuration, f);
        audioCount = Math.Max(1, audioCount);
        long cursor = 0;
        var videoItems = new List<string>();
        var audioTracks = Enumerable.Range(0, audioCount).Select(_ => new List<string>()).ToList();
        string clipName = Escape(NtPathBase(source));
        int index = 0;
        foreach (Interval keep in keeps)
        {
            index++;
            long begin = Frames(keep.Start, f);
            long finish = Frames(keep.End, f);
            long length = Math.Max(0, finish - begin);
            if (length <= 0)
            {
                continue;
            }
            long timelineStart = cursor;
            long timelineEnd = cursor + length;
            cursor = timelineEnd;
            const string fileId = "file-1";
            string common =
                $"      <duration>{mediaFrames}</duration>\n" +
                $"      {f.Rate}\n" +
                $"      <start>{timelineStart}</start>\n" +
                $"      <end>{timelineEnd}</end>\n" +
                $"      <in>{begin}</in>\n" +
                $"      <out>{finish}</out>\n" +
                "      <alphatype>none</alphatype>\n";
            videoItems.Add(
                $"    <clipitem id=\"clipitem-v{index}\">\n" +
                $"      <name>{clipName}</name>\n" +
                $"{common}{FileBlock(fileId, source, mediaFrames, f)}\n" +
                "    </clipitem>");
            for (int track = 1; track <= audioCount; track++)
            {
                audioTracks[track - 1].Add(
                    $"    <clipitem id=\"clipitem-a{track}-{index}\">\n" +
                    $"      <name>{clipName}</name>\n" +
                    $"{common}      <sourcetrack>\n" +
                    "        <mediatype>audio</mediatype>\n" +
                    $"        <trackindex>{track}</trackindex>\n" +
                    "      </sourcetrack>\n" +
                    $"{FileBlock(fileId, source, mediaFrames, f)}\n" +
                    "    </clipitem>");
            }
        }
        var audioXml = new StringBuilder();
        foreach (List<string> items in audioTracks)
        {
            audioXml.Append("\n        <track>\n").Append(string.Join("\n", items)).Append("\n        </track>");
        }
        return
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE xmeml>\n" +
            "<xmeml version=\"5\">\n" +
            "  <sequence id=\"sequence-1\">\n" +
            $"    <name>{Escape(name)}</name>\n" +
            $"    <duration>{cursor}</duration>\n" +
            $"    {f.Rate}\n" +
            "    <timecode>\n" +
            $"      {f.Rate}\n" +
            "      <string>00:00:00:00</string>\n" +
            "      <frame>0</frame>\n" +
            $"      <displayformat>{(f.Ntsc ? "DF" : "NDF")}</displayformat>\n" +
            "    </timecode>\n" +
            "    <media>\n" +
            "      <video>\n" +
            "        <format>\n" +
            "          <samplecharacteristics>\n" +
            $"            {f.Rate}\n" +
            $"            <width>{f.Width}</width>\n" +
            $"            <height>{f.Height}</height>\n" +
            "            <anamorphic>FALSE</anamorphic>\n" +
            "            <pixelaspectratio>square</pixelaspectratio>\n" +
            "            <fielddominance>none</fielddominance>\n" +
            "          </samplecharacteristics>\n" +
            "        </format>\n" +
            "        <track>\n" +
            string.Join("\n", videoItems) + "\n" +
            "        </track>\n" +
            "      </video>\n" +
            "      <audio>\n" +
            "        <format>\n" +
            "          <samplecharacteristics>\n" +
            "            <depth>16</depth>\n" +
            $"            <samplerate>{f.SampleRate}</samplerate>\n" +
            "          </samplecharacteristics>\n" +
            $"        </format>{audioXml}\n" +
            "      </audio>\n" +
            "    </media>\n" +
            "  </sequence>\n" +
            "</xmeml>\n";
    }

    /// <summary>Writes the document as UTF-8 without BOM (CRLF line ends, as Python's text mode does on Windows).</summary>
    public static string Write(string path, string source, IEnumerable<Interval> keeps, double mediaDuration, int audioCount, string name = "SmartCut 剪辑", Format? format = null)
    {
        string xml = Build(source, keeps, mediaDuration, audioCount, name, format);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, xml.Replace("\n", "\r\n"), new UTF8Encoding(false));
        return path;
    }

    private static string NtPathBase(string path)
    {
        int cut = Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));
        string tail = cut >= 0 ? path[(cut + 1)..] : path;
        return tail.Length >= 2 && tail[1] == ':' && cut < 0 ? tail[2..] : tail;
    }
}
