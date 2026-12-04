using System.Security.Cryptography;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Core.Render;

namespace SmartCut.Tests;

/// <summary>
/// The director's visual review against Python's visual_critic (tools/golden/g_visual.py):
/// the grey image, area resize and Canny edges of recipe pictures, frame_features,
/// frame_distance, select_nodes, and the analysed nodes and verdict of review_video.
/// </summary>
public class DirectorVisualGoldenTests
{
    private static IEnumerable<JsonElement> Cases(string fn) =>
        GoldenData.Cases("visual").Where(c => c.GetProperty("fn").GetString() == fn);

    private static object? Obj(JsonElement e) => GoldenData.ToObject(e);

    private static long FloorDiv(long a, long b) => (long)Math.Floor(a / (double)b);

    /// <summary>g_visual.make_image: fill, gradient, rectangles, horizontal roll, hash noise.</summary>
    internal static BgrFrame MakeImage(JsonElement recipe)
    {
        int w = recipe.GetProperty("w").GetInt32(), h = recipe.GetProperty("h").GetInt32();
        var img = new long[h * w * 3];
        long[] fill = recipe.GetProperty("fill").EnumerateArray().Select(e => e.GetInt64()).ToArray();
        for (int i = 0; i < img.Length; i++)
        {
            img[i] = fill[i % 3];
        }
        if (recipe.GetProperty("grad").ValueKind == JsonValueKind.Array)
        {
            int axis = recipe.GetProperty("grad")[0].GetInt32();
            long strength = recipe.GetProperty("grad")[1].GetInt64();
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    long ramp = axis == 0 ? FloorDiv(x * strength, w) : FloorDiv(y * strength, h);
                    for (int c = 0; c < 3; c++)
                    {
                        img[(((y * w) + x) * 3) + c] += ramp;
                    }
                }
            }
        }
        if (recipe.TryGetProperty("rects", out JsonElement rects) && rects.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement r in rects.EnumerateArray())
            {
                int[] v = r.EnumerateArray().Select(e => e.GetInt32()).ToArray();
                for (int y = v[1]; y < Math.Min(h, v[3]); y++)
                {
                    for (int x = v[0]; x < Math.Min(w, v[2]); x++)
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            img[(((y * w) + x) * 3) + c] = v[4 + c];
                        }
                    }
                }
            }
        }
        int shift = recipe.TryGetProperty("shift", out JsonElement s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
        if (shift != 0)
        {
            var rolled = new long[img.Length];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int to = (((x + shift) % w) + w) % w;
                    for (int c = 0; c < 3; c++)
                    {
                        rolled[(((y * w) + to) * 3) + c] = img[(((y * w) + x) * 3) + c];
                    }
                }
            }
            img = rolled;
        }
        if (recipe.TryGetProperty("noise", out JsonElement noise) && noise.ValueKind == JsonValueKind.Array)
        {
            ulong seed = noise[0].GetUInt64();
            long amp = noise[1].GetInt64();
            for (int i = 0; i < img.Length; i++)
            {
                ulong v = (((ulong)i * 2654435761UL) + (seed * 40503UL) + 12345UL) & 0xFFFFFFFFUL;
                img[i] += (long)((v >> 16) % (ulong)((2 * amp) + 1)) - amp;
            }
        }
        return new BgrFrame(w, h, img.Select(v => (byte)Math.Clamp(v, 0, 255)).ToArray());
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));

    private static string Sha(float[] values)
    {
        var bytes = new byte[values.Length * 4];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        return Sha(bytes);
    }

    private static Dictionary<string, JsonElement> Recipes()
    {
        JsonElement row = Cases("recipes").Single().GetProperty("recipes");
        return row.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
    }

    [Fact]
    public void PictureMeasuresMatchOpenCv()
    {
        var bad = new Mismatches("visual/picture");
        foreach (JsonElement c in Cases("picture"))
        {
            string key = GoldenData.Str(c, "key");
            BgrFrame frame = MakeImage(c.GetProperty("recipe"));
            byte[] gray = VisualCritic.Gray(frame);
            bad.Check(Sha(gray) == GoldenData.Str(c, "gray_sha"), () => $"{key} 灰度图不同（和 {gray.Sum(g => (long)g)}/{c.GetProperty("gray_sum")}）");
            byte[] small = VisualCritic.ResizeArea(gray, frame.Width, frame.Height, 32, 18);
            int[] wantSmall = c.GetProperty("small").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            int firstSmall = Enumerable.Range(0, small.Length).FirstOrDefault(i => small[i] != wantSmall[i], -1);
            bad.Check(firstSmall < 0, () => $"{key} {frame.Width}×{frame.Height} 缩略图第 {firstSmall} 格：Python {wantSmall[firstSmall]}，C# {small[firstSmall]}");
            bool[] edges = VisualCritic.Canny(gray, frame.Width, frame.Height, 80, 160);
            byte[] edgeBytes = edges.Select(e => e ? (byte)255 : (byte)0).ToArray();
            bad.Check(Sha(edgeBytes) == GoldenData.Str(c, "edge_sha"),
                () => $"{key} Canny 边缘不同：Python {c.GetProperty("edge_count")} 个，C# {edges.Count(e => e)} 个");
            FrameFeatures f = VisualCritic.Features(frame);
            var got = new Dictionary<string, object?>
            {
                ["brightness"] = f.Brightness, ["dark_ratio"] = f.DarkRatio, ["bright_ratio"] = f.BrightRatio,
                ["edge_density"] = f.EdgeDensity, ["entropy"] = f.Entropy, ["contrast"] = f.Contrast,
            };
            string? difference = DirectorAudioGoldenTests.Near(Obj(c.GetProperty("features")), got, 1e-9);
            bad.Check(difference is null, () => $"{key} frame_features：{difference}");
            bad.Check(Sha(f.Hist) == GoldenData.Str(c, "hist_sha"), () => $"{key} 颜色直方图不同");
            bad.Check(Sha(f.Small) == GoldenData.Str(c, "small_sha"), () => $"{key} 缩略图浮点值不同");
        }
        bad.AssertNone();
    }

    [Fact]
    public void FrameDistanceMatchesPython()
    {
        var bad = new Mismatches("visual/distance");
        Dictionary<string, JsonElement> recipes = Recipes();
        var cache = new Dictionary<string, FrameFeatures>();
        FrameFeatures Of(string key) => cache.TryGetValue(key, out FrameFeatures? f) ? f : cache[key] = VisualCritic.Features(MakeImage(recipes[key]));
        foreach (JsonElement c in Cases("distance"))
        {
            string a = GoldenData.Str(c, "a"), b = GoldenData.Str(c, "b");
            double want = GoldenData.Num(c, "distance"), got = VisualCritic.Distance(Of(a), Of(b));
            bad.Check(Math.Abs(want - got) <= 1e-12, () => $"frame_distance({a}, {b})：Python {Py.Repr(want)}，C# {Py.Repr(got)}");
        }
        bad.AssertNone();
    }

    private static List<Interval>? SpansOf(JsonElement e) => e.ValueKind == JsonValueKind.Array ? GoldenData.Spans(e) : null;

    [Fact]
    public void NodeSelectionMatchesPython()
    {
        var bad = new Mismatches("visual/select_nodes");
        foreach (JsonElement c in Cases("select"))
        {
            var data = (Dictionary<string, object?>)Obj(c.GetProperty("data"))!;
            List<double>? scores = c.GetProperty("scores").ValueKind == JsonValueKind.Array ? GoldenData.Numbers(c.GetProperty("scores")) : null;
            var nodes = VisualCritic.SelectNodes(data, SpansOf(c.GetProperty("spans")), scores, c.GetProperty("api").GetBoolean(),
                c.GetProperty("max_nodes").GetInt32());
            string want = PyJson.DumpsCanonical(Obj(c.GetProperty("nodes")));
            string got = PyJson.DumpsCanonical(nodes.Select(n => (object?)n).ToList());
            bad.Check(want == got, () => $"select_nodes max={c.GetProperty("max_nodes")}\n{GoldenData.FirstDifference(want, got)}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void ReviewReportMatchesPython()
    {
        var bad = new Mismatches("visual/review_video");
        Dictionary<string, JsonElement> recipes = Recipes();
        var cache = new Dictionary<string, FrameFeatures>();
        FrameFeatures? Of(string? key) => key is null || !recipes.ContainsKey(key) ? null
            : cache.TryGetValue(key, out FrameFeatures? f) ? f : cache[key] = VisualCritic.Features(MakeImage(recipes[key]));
        foreach (JsonElement c in Cases("review"))
        {
            var data = (Dictionary<string, object?>)Obj(c.GetProperty("data"))!;
            var nodes = VisualCritic.SelectNodes(data, SpansOf(c.GetProperty("spans")), null, false, c.GetProperty("max_nodes").GetInt32());
            JsonElement frames = c.GetProperty("frames");
            var rows = new List<Dictionary<string, object?>>();
            var centers = new List<FrameFeatures?>();
            foreach (Dictionary<string, object?> node in nodes)
            {
                List<string?> paths = frames.GetProperty((string)node["id"]!).EnumerateArray().Select(e => e.GetString()).ToList();
                rows.Add(VisualCritic.AnalyzeNode(node, paths, paths.Select(Of).ToList()));
                centers.Add(Of(paths[1]));
            }
            VisualCritic.AddCrossNodeDuplicates(rows, centers);
            var report = VisualCritic.Report("src.mkv", PyObj.Float(data["duration"])!.Value, rows, false, "fast", 0);
            report.Remove("elapsed_seconds");
            string? difference = DirectorAudioGoldenTests.Near(Obj(c.GetProperty("report")), report, 1e-9);
            bad.Check(difference is null, () => $"review_video {nodes.Count} 个节点：{difference}");
        }
        bad.AssertNone();
    }

    [Fact]
    public void TransitionDirectivesMatchPython()
    {
        var bad = new Mismatches("visual/prepare_visual_report");
        foreach (JsonElement c in Cases("prepare"))
        {
            var (prepared, directives) = AudioRework.PrepareVisualReport(Obj(c.GetProperty("report")) as Dictionary<string, object?>);
            bad.Check(PyJson.DumpsCanonical(Obj(c.GetProperty("prepared"))) == PyJson.DumpsCanonical(prepared), () => "prepare_visual_report 报告不同");
            bad.Check(PyJson.DumpsCanonical(Obj(c.GetProperty("directives"))) == PyJson.DumpsCanonical(directives), () => "prepare_visual_report 指令不同");
        }
        bad.AssertNone();
    }
}
