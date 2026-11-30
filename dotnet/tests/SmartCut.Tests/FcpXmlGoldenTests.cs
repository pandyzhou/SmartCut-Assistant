using System.Text;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Premiere;

namespace SmartCut.Tests;

/// <summary>
/// FcpXml against export_xml.build_xml: the same file, byte for byte. export_xml.py is gone (C# took
/// it over), so the cases are its last output, frozen in Fixedcpxml.json.
/// </summary>
public class FcpXmlGoldenTests
{
    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("fcpxml");
        foreach (JsonElement c in GoldenData.FixedCases("fcpxml"))
        {
            switch (c.GetProperty("fn").GetString())
            {
                case "build_xml":
                {
                    using var folder = new TempFolder();
                    string path = Path.Combine(folder.Path, "t.xml");
                    string src = c.GetProperty("src").GetString()!;
                    FcpXml.Write(path, src, GoldenData.Spans(c.GetProperty("keeps")), GoldenData.Number(c.GetProperty("media_duration")),
                        c.GetProperty("audio_count").GetInt32(), c.GetProperty("name").GetString()!);
                    string got = Encoding.UTF8.GetString(File.ReadAllBytes(path));
                    string want = c.GetProperty("text").GetString()!;
                    bad.Check(got == want, () => $"build_xml({src})\n{GoldenData.FirstDifference(want, got)}");
                    break;
                }
                case "path_url":
                {
                    string got = FcpXml.PathUrl(c.GetProperty("value").GetString()!);
                    bad.Check(got == c.GetProperty("result").GetString(), () => $"_path_url({c.GetProperty("value")}) 应为 {c.GetProperty("result")}，C# 得到 {got}");
                    break;
                }
            }
        }
        bad.AssertNone();
    }

    [Fact]
    public void NtscRatesUseNtscFrames()
    {
        var format = new FcpXml.Format(Fps: 29.97);
        Assert.True(format.Ntsc);
        Assert.Equal(30, format.Timebase);
        Assert.Equal(2997, FcpXml.Frames(100.0, format));
        string xml = FcpXml.Build("D:\\a.mp4", [new Interval(0, 10)], 20, 1, format: format);
        Assert.Contains("<rate><timebase>30</timebase><ntsc>TRUE</ntsc></rate>", xml, StringComparison.Ordinal);
        Assert.False(new FcpXml.Format(Fps: 25).Ntsc);
    }
}
