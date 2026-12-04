using System.Diagnostics;
using System.Text;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Core.Render;
using SmartCut.Media;

namespace SmartCut.Pipeline;

/// <summary>
/// visual_critic.review_video for the director: pick the key nodes, read three frames each
/// (exact source seeks for seams; the other nodes on the 2 fps review grid Python's shared
/// proxy uses), analyse them and write visual_critic_report.json. FFmpeg hands the frames over
/// as raw BGR pictures 384 pixels wide instead of JPEG files, so the measures can differ from
/// Python's in the last digits.
/// </summary>
public static class VisualReview
{
    private const double ProxyFps = 2.0;

    public static Dictionary<string, object?> Run(string ffmpeg, string source, IndexData data, IReadOnlyList<Interval> spans,
        string outputDir, int maxNodes, bool useVlm, string vlmTier, bool apiEnabled, Action<string> log, CancellationToken cancel)
    {
        var watch = Stopwatch.StartNew();
        MediaInfo media = MediaProbe.Probe(source, ffmpeg);
        List<Dictionary<string, object?>> nodes = VisualCritic.SelectNodes(data.Data, spans, null, apiEnabled, maxNodes);
        var (rows, centers) = AnalyzeNodes(ffmpeg, source, media, Math.Max(media.Duration, data.Duration), nodes,
            (index, node) => log($"视觉审稿：抽取节点 {index}/{nodes.Count}（{Py.FormatFixed((double)node["time"]!, 1)} 秒，{node["kind"]}）"), cancel);
        VisualCritic.AddCrossNodeDuplicates(rows, centers);
        if (useVlm)
        {
            log("视觉审稿：本地视觉模型复核不在 C# 版里，只用规则检查");
        }
        Dictionary<string, object?> report = VisualCritic.Report(source, data.Duration, rows, useVlm, vlmTier, watch.Elapsed.TotalSeconds);
        Directory.CreateDirectory(outputDir);
        File.WriteAllText(Path.Combine(outputDir, "visual_critic_report.json"), PyJson.DumpsIndented(report, 2), new UTF8Encoding(false));
        return report;
    }

    /// <summary>
    /// extract_node_frames + analyze_node for every node: exact frames for seams and the output's
    /// ends, the 2 fps review grid for the rest. Returns the analysed rows and their centre frames' measures.
    /// </summary>
    public static (List<Dictionary<string, object?>> Rows, List<FrameFeatures?> Centers) AnalyzeNodes(string ffmpeg, string source, MediaInfo media,
        double duration, List<Dictionary<string, object?>> nodes, Action<int, Dictionary<string, object?>>? onNode, CancellationToken cancel)
    {
        int lastProxyFrame = Math.Max(0, (int)Math.Ceiling(duration * ProxyFps) - 1);
        var plans = new List<(Dictionary<string, object?> Node, bool Exact, List<double> Requested, List<double> Actual)>();
        foreach (Dictionary<string, object?> node in nodes)
        {
            bool exact = VisualCritic.ExactKinds.Contains(PyObj.Str(node.GetValueOrDefault("kind")));
            List<double> requested = PyObj.Items(node["sample_times"]).Select(v => Math.Max(0.0, PyObj.Float(v)!.Value)).ToList();
            List<double> actual = exact ? requested
                : requested.Select(t => Math.Min((int)Math.Round(t * ProxyFps, MidpointRounding.ToEven), lastProxyFrame) / ProxyFps).ToList();
            plans.Add((node, exact, requested, actual));
        }
        Dictionary<double, BgrFrame?> frames = plans.Count == 0 ? []
            : FrameGrabber.Grab(ffmpeg, source, media, plans.SelectMany(p => p.Actual), width: 384, cancel: cancel, scaleFlags: "area");
        var features = new Dictionary<double, FrameFeatures?>();
        FrameFeatures? Of(double time)
        {
            if (!features.TryGetValue(time, out FrameFeatures? f))
            {
                f = frames.GetValueOrDefault(time) is BgrFrame frame ? VisualCritic.Features(frame) : null;
                features[time] = f;
            }
            return f;
        }
        var rows = new List<Dictionary<string, object?>>();
        var centers = new List<FrameFeatures?>();
        int index = 0;
        foreach (var (node, exact, requested, actual) in plans)
        {
            cancel.ThrowIfCancellationRequested();
            index++;
            onNode?.Invoke(index, node);
            string precision = exact ? "source_seek_nearest_frame" : "review_proxy_nearest_0.5s";
            var loaded = actual.Select(Of).ToList();
            List<string?> paths = actual.Select((t, i) => loaded[i] is null ? null : $"{source}@{Py.FormatFixed(t, 3)}").ToList();
            node["frame_cache_evidence"] = requested.Select((t, i) => (object?)new Dictionary<string, object?>
            {
                ["requested_time"] = Py.Round(t, 6),
                ["actual_time"] = exact ? null : Py.Round(actual[i], 6),
                ["time_error"] = exact ? null : Py.Round(actual[i] - t, 6),
                ["precision"] = loaded[i] is null ? "unavailable" : precision,
                ["reused"] = false,
            }).ToList();
            node["frame_precision"] = precision;
            node["visual_authority"] = exact ? "seam_evidence" : "context_only_no_veto";
            rows.Add(VisualCritic.AnalyzeNode(node, paths, loaded));
            centers.Add(loaded.Count > 1 ? loaded[1] : null);
        }
        return (rows, centers);
    }
}
