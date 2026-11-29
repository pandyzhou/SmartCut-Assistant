using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Render;

namespace SmartCut.Tests;

/// <summary>RenderCommand against autocut's single-input timeline renderer: the same FFmpeg arguments, character for character.</summary>
public class RenderGoldenTests
{
    private const string Ff = "C:\\SmartCut\\bin\\ffmpeg.exe";
    private const string Src = "D:\\录像\\素材 01.mkv";
    private const string Out = "D:\\导出\\素材 01_自动剪辑.mp4";

    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("render");
        foreach (JsonElement c in GoldenData.Cases("render"))
        {
            string fn = c.GetProperty("fn").GetString()!;
            switch (fn)
            {
                case "filter_number":
                {
                    double value = GoldenData.Number(c.GetProperty("value"));
                    string got = RenderCommand.FilterNumber(value);
                    string want = c.GetProperty("result").GetString()!;
                    bad.Check(got == want, () => $"_filter_number({c.GetProperty("value").GetRawText()}) 应为 {want}，C# 得到 {got}");
                    break;
                }
                case "out_resolution":
                {
                    var render = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("render"))!;
                    int? width = c.GetProperty("width").ValueKind == JsonValueKind.Number ? c.GetProperty("width").GetInt32() : null;
                    int? height = c.GetProperty("height").ValueKind == JsonValueKind.Number ? c.GetProperty("height").GetInt32() : null;
                    var (w, h) = RenderCommand.OutResolution(render, width, height);
                    var want = c.GetProperty("result").EnumerateArray().Select(e => e.GetInt32()).ToArray();
                    bad.Check(w == want[0] && h == want[1],
                        () => $"out_resolution({c.GetProperty("render").GetRawText()}, {width}x{height}) 应为 {want[0]}x{want[1]}，C# 得到 {w}x{h}");
                    break;
                }
                case "video_enc_args":
                {
                    var render = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("render"))!;
                    object? crf = GoldenData.ToObject(c.GetProperty("crf"));
                    bool nvenc = c.GetProperty("nvenc").GetBoolean();
                    List<string> got = RenderCommand.VideoEncoderArgs(render, crf, () => nvenc);
                    CompareList(bad, $"_video_enc_args({c.GetProperty("render").GetRawText()}, crf={c.GetProperty("crf").GetRawText()}, nvenc={nvenc})", c.GetProperty("result"), got);
                    break;
                }
                case "eligibility":
                {
                    List<RenderPiece> pieces = Pieces(c.GetProperty("pieces"));
                    int[]? free = c.GetProperty("free").ValueKind == JsonValueKind.Array ? c.GetProperty("free").EnumerateArray().Select(e => e.GetInt32()).ToArray() : null;
                    var (ok, reason) = RenderCommand.SingleDecodeEligibility(pieces, free);
                    bad.Check(ok == c.GetProperty("ok").GetBoolean() && reason == c.GetProperty("reason").GetString(),
                        () => $"_single_decode_eligibility({c.GetProperty("pieces").GetRawText()}) 应为 {c.GetProperty("ok")}/{c.GetProperty("reason")}，C# 得到 {ok}/{reason}");
                    break;
                }
                case "single_select":
                case "filter_script":
                {
                    var render = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("render"))!;
                    List<RenderPiece> pieces = Pieces(c.GetProperty("pieces"));
                    int fps = fn == "filter_script" ? 60 : c.GetProperty("fps").GetInt32();
                    string? scale = fn == "filter_script" ? "1920:-2" : c.GetProperty("scale").ValueKind == JsonValueKind.String ? c.GetProperty("scale").GetString() : null;
                    List<int>? tracks = c.GetProperty("tracks").ValueKind == JsonValueKind.Array ? c.GetProperty("tracks").EnumerateArray().Select(e => e.GetInt32()).ToList() : null;
                    var kinds = c.GetProperty("kinds").ValueKind == JsonValueKind.Object ? (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("kinds"))! : null;
                    List<string>? stems = c.TryGetProperty("stems", out JsonElement s) && s.ValueKind == JsonValueKind.Array ? s.EnumerateArray().Select(e => e.GetString()!).ToList() : null;
                    string? ass = c.TryGetProperty("ass", out JsonElement a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                    string? progress = c.TryGetProperty("progress", out JsonElement p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                    var size = fn == "filter_script" ? (1920, 1080) : (c.GetProperty("size")[0].GetInt32(), c.GetProperty("size")[1].GetInt32());
                    string label = $"{fn} {GoldenData.Str(c, "conf")} fps={fps} tracks={c.GetProperty("tracks").GetRawText()} pieces={pieces.Count}";
                    try
                    {
                        var (command, duration) = RenderCommand.SingleSelectTimeline(
                            Ff, Src, pieces, Out, render, fps, scale, size, () => false, tracks, ass, kinds, stems, progress);
                        if (fn == "filter_script")
                        {
                            var (scripted, text) = RenderCommand.WithFilterScript(command, c.GetProperty("script_path").GetString()!);
                            command = scripted;
                            string want = c.GetProperty("script").GetString()!;
                            bad.Check(text == want, () => $"{label} 滤镜脚本\n{GoldenData.FirstDifference(want, text)}");
                        }
                        JsonElement expected = c.GetProperty("command");
                        if (fn == "filter_script")
                        {
                            // Deliberate difference: the pinned FFmpeg dropped -filter_complex_script; C# uses -/filter_complex.
                            var modern = expected.EnumerateArray().Select(e => e.GetString() == "-filter_complex_script" ? "-/filter_complex" : e.GetString()).ToList();
                            expected = JsonSerializer.SerializeToElement(modern);
                        }
                        CompareList(bad, label, expected, command);
                        bad.Check(GoldenData.Same(duration, GoldenData.Number(c.GetProperty("duration"))),
                            () => $"{label} 时长应为 {c.GetProperty("duration").GetRawText()}，C# 得到 {Py.Repr(duration)}");
                    }
                    catch (Exception ex)
                    {
                        bad.Check(false, () => $"{label} 抛出 {ex.GetType().Name}: {ex.Message}");
                    }
                    break;
                }
                default:
                    bad.Check(false, () => $"未知函数：{fn}");
                    break;
            }
        }
        bad.AssertNone();
    }

    /// <summary>Piece tuples as Python wrote them: ["trim", a, b, tag?, video fade?, audio fade?, eq head?, eq tail?], ["chapter", d], ["bridge", [a, b], [c, d], d?].</summary>
    internal static List<RenderPiece> Pieces(JsonElement rows) => rows.EnumerateArray().Select(row =>
    {
        var items = row.EnumerateArray().ToList();
        string kind = items[0].GetString()!;
        double At(int i, double fallback) => items.Count > i ? GoldenData.Number(items[i]) : fallback;
        Interval Span(int i) => new(GoldenData.Number(items[i][0]), GoldenData.Number(items[i][1]));
        return kind switch
        {
            "trim" => (RenderPiece)new TrimPiece(At(1, 0), At(2, 0), items.Count > 3 ? items[3].GetString()! : "", At(4, 0.30), At(5, 0.16), At(6, 0.0), At(7, 0.0)),
            "chapter" => new ChapterPiece(At(1, 0)),
            "bridge" => new BridgePiece(Span(1), Span(2)),
            "audio_bridge" => new AudioBridgePiece(Span(1), Span(2)),
            _ => throw new InvalidDataException("未知片段：" + kind),
        };
    }).ToList();

    private static void CompareList(Mismatches bad, string label, JsonElement want, IReadOnlyList<string> got)
    {
        var expected = want.EnumerateArray().Select(e => e.GetString()!).ToList();
        if (expected.SequenceEqual(got))
        {
            return;
        }
        int i = 0;
        while (i < expected.Count && i < got.Count && expected[i] == got[i])
        {
            i++;
        }
        string w = i < expected.Count ? expected[i] : "<结束>";
        string g = i < got.Count ? got[i] : "<结束>";
        bad.Check(false, () => $"{label} 第 {i} 个参数不同（共 {expected.Count}/{got.Count} 个）\n{GoldenData.FirstDifference(w, g)}");
    }
}
