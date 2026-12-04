using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Tests;

/// <summary>
/// The reviews after rendering against Python (tools/golden/g_render_qc.py): rendered_output_qc's
/// pure parts, track_audit, paragraph_qc, seam_continuity's scores and coords_report's receipt and gate.
/// </summary>
public class RenderQcGoldenTests
{
    private static IEnumerable<JsonElement> Cases(string fn) =>
        GoldenData.Cases("render_qc").Where(c => c.GetProperty("fn").GetString() == fn);

    private static object? Obj(JsonElement e) => GoldenData.ToObject(e);

    private static float[] Pcm(long seed, JsonElement blocks) =>
        TransitionGoldenTests.MakePcm(seed, blocks).Select(s => s / 32768f).ToArray();

    private static void Near(Mismatches bad, string label, JsonElement want, object? got, double tolerance)
    {
        string? d = DirectorAudioGoldenTests.Near(Obj(want), got, tolerance);
        bad.Check(d is null, () => $"{label}：{d}");
    }

    private static List<object?> Boxed(IEnumerable<Dictionary<string, object?>> rows) => rows.Select(r => (object?)r).ToList();

    [Fact]
    public void RenderedReviewPartsMatchPython()
    {
        var bad = new Mismatches("render_qc/rendered_output_qc");
        foreach (JsonElement c in Cases("rqc_pure"))
        {
            object? timeline = Obj(c.GetProperty("timeline"));
            double duration = GoldenData.Num(c, "duration");
            string label = $"时长 {Py.Repr(duration)}";
            Near(bad, label + " _timeline_rows", c.GetProperty("rows"), RenderedQc.TimelineRows(timeline).Select(r => (object?)r.ToPython()).ToList(), 1e-12);
            Near(bad, label + " select_review_nodes", c.GetProperty("nodes"),
                Boxed(RenderedQc.SelectReviewNodes(duration, timeline, c.GetProperty("max_nodes").GetInt32())), 1e-12);
            var words = (List<object?>)Obj(c.GetProperty("words"))!;
            var segments = (List<object?>)Obj(c.GetProperty("segments"))!;
            Near(bad, label + " find_word_boundary_cuts", c.GetProperty("cut_words"), Boxed(RenderedQc.FindWordBoundaryCuts(timeline, words)), 1e-12);
            Near(bad, label + " find_half_sentences", c.GetProperty("half"), Boxed(RenderedQc.FindHalfSentences(timeline, segments)), 1e-12);
        }
        foreach (JsonElement c in Cases("rqc_audio"))
        {
            float[] samples = Pcm(c.GetProperty("seed").GetInt64(), c.GetProperty("blocks"));
            var node = (Dictionary<string, object?>)Obj(c.GetProperty("node"))!;
            var report = RenderedQc.AnalyzeRenderedAudioWindow(samples, 16000, node, GoldenData.Num(c, "offset"), "rendered_audio_0");
            Near(bad, $"analyze_rendered_audio_window {node["kind"]}", c.GetProperty("report"), report, 2e-4);
        }
        foreach (JsonElement c in Cases("rqc_report"))
        {
            var rows = ((List<object?>)Obj(c.GetProperty("visual_rows"))!).OfType<Dictionary<string, object?>>().ToList();
            List<Dictionary<string, object?>> findings = RenderedQc.VisualFindings(rows);
            Near(bad, "_visual_findings", c.GetProperty("visual_findings"), Boxed(findings), 0);
            var extra = ((List<object?>)Obj(c.GetProperty("extra"))!).OfType<Dictionary<string, object?>>().ToList();
            var probe = (Dictionary<string, object?>)Obj(c.GetProperty("probe"))!;
            var audioReports = ((List<object?>)Obj(c.GetProperty("audio_reports"))!).OfType<Dictionary<string, object?>>().ToList();
            var report = RenderedQc.FinishReport("D:/out/成片.mp4", probe, audioReports, rows,
                ((List<object?>)Obj(c.GetProperty("visual_findings"))!).OfType<Dictionary<string, object?>>().Concat(extra), 30.0, [0, 2],
                [], c.GetProperty("expect_audio").GetBoolean());
            Near(bad, "_finish_report", c.GetProperty("report"), report, 0);
        }
        bad.AssertNone();
    }

    [Fact]
    public void TrackAuditMatchesPython()
    {
        var bad = new Mismatches("render_qc/track_audit");
        foreach (JsonElement c in Cases("track_audit"))
        {
            var tracks = new Dictionary<int, float[]>();
            foreach (JsonProperty p in c.GetProperty("seeds").EnumerateObject())
            {
                tracks[int.Parse(p.Name)] = Pcm(p.Value.GetInt64(), c.GetProperty("blocks").GetProperty(p.Name));
            }
            var kinds = (Dictionary<string, object?>)Obj(c.GetProperty("kinds"))!;
            if (kinds.ContainsKey("9"))
            {
                tracks[9] = tracks[0];
            }
            var spans = c.GetProperty("spans").EnumerateArray().Select(s => (s[0].GetDouble(), s[1].GetDouble())).ToList();
            var findings = TrackAudit.Audit(kinds, spans.Count > 0 ? spans : null, track =>
            {
                if (track == 9)
                {
                    throw new InvalidOperationException("读不到这条轨");
                }
                return (tracks[track], 16000);
            });
            Near(bad, "audit", c.GetProperty("findings"), Boxed(findings), 1e-9);
            Near(bad, "summarize", c.GetProperty("summary"), TrackAudit.Summarize(findings), 0);
        }
        bad.AssertNone();
    }

    [Fact]
    public void ParagraphReviewMatchesPython()
    {
        var bad = new Mismatches("render_qc/paragraph_qc");
        foreach (JsonElement c in Cases("paragraph"))
        {
            var sections = (List<object?>)Obj(c.GetProperty("sections"))!;
            List<Interval> spans = GoldenData.Spans(c.GetProperty("spans"));
            Near(bad, "summarize", c.GetProperty("report"), ParagraphQc.Summarize(sections, spans), 0);
        }
        bad.AssertNone();
    }

    [Fact]
    public void SeamContinuityMatchesPython()
    {
        var bad = new Mismatches("render_qc/seam_continuity");
        foreach (JsonElement c in Cases("seam_audio"))
        {
            float[] audio = Pcm(c.GetProperty("seed").GetInt64(), c.GetProperty("blocks"));
            int centre = c.GetProperty("centre").GetInt32();
            var (score, detail) = SeamContinuity.AudioSeam(audio, centre);
            string label = $"seed={c.GetProperty("seed")} centre={centre}";
            Near(bad, label + " audio_seam 分", c.GetProperty("score"), score, 1e-9);
            Near(bad, label + " audio_seam 明细", c.GetProperty("detail"), detail, 1e-9);
            JsonElement parts = c.GetProperty("parts");
            var head = audio.AsSpan(0, Math.Min(4000, audio.Length));
            Near(bad, label + " band_energy", parts.GetProperty("band"), SeamContinuity.BandEnergy(head), 1e-6);
            Near(bad, label + " spectral_centroid", parts.GetProperty("centroid"), SeamContinuity.SpectralCentroid(head), 1e-6);
            Near(bad, label + " high_ratio", parts.GetProperty("high"), SeamContinuity.HighRatio(head), 1e-9);
            Near(bad, label + " mfcc_like", parts.GetProperty("mfcc"),
                SeamContinuity.MfccLike(audio.AsSpan(0, Math.Min(4800, audio.Length))).Select(v => (object?)v).ToList(), 1e-6);
            Near(bad, label + " cross_seam_drop_db", parts.GetProperty("drop"), SeamContinuity.CrossSeamDropDb(audio, centre), 1e-6);
            Near(bad, label + " tail_drop_db", parts.GetProperty("tail"), SeamContinuity.TailDropDb(audio, centre), 1e-4);
            Near(bad, label + " valley_db", parts.GetProperty("valley"), SeamContinuity.ValleyDb(audio, centre), 1e-4);
        }
        foreach (JsonElement c in Cases("seam_visual"))
        {
            foreach (JsonElement row in c.GetProperty("rows").EnumerateArray())
            {
                var (score, detail) = SeamContinuity.VisualSeam(DirectorVisualGoldenTests.MakeImage(row.GetProperty("a")), DirectorVisualGoldenTests.MakeImage(row.GetProperty("b")));
                Near(bad, "visual_seam 分", row.GetProperty("score"), score, 2e-3);
                Near(bad, "visual_seam 明细", row.GetProperty("detail"), detail, 1.01e-2);
            }
        }
        foreach (JsonElement c in Cases("seam_summary"))
        {
            var rows = ((List<object?>)Obj(c.GetProperty("rows"))!).OfType<Dictionary<string, object?>>().ToList();
            Near(bad, "summarize", c.GetProperty("summary"), SeamContinuity.Summarize(rows), 0);
            Near(bad, "combine", c.GetProperty("combine"), new List<object?>
            {
                SeamContinuity.Combine(0.2, 0.9, 0.7), SeamContinuity.Combine(1.0, 0.0, 1.4), SeamContinuity.Combine(0.5, 0.5, -1),
            }, 0);
            var stamps = new List<(double, double, double)> { (0.0, 3.0, 2.0), (2.0, 5.0, 1.0), (3.0, 9.0, 4.0), (7.0, 13.0, 1.0) };
            Near(bad, "_is_bridge", c.GetProperty("bridge"), Enumerable.Range(0, 5).Select(i => (object?)SeamContinuity.IsBridge(stamps, i)).ToList(), 0);
        }
        bad.AssertNone();
    }

    private static string RepoHome()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "conf", "coords_matrix.json")))
        {
            dir = Path.GetDirectoryName(dir);
        }
        return dir ?? throw new FileNotFoundException("找不到仓库里的 conf/coords_matrix.json");
    }

    [Fact]
    public void CoordsReceiptMatchesPython()
    {
        var bad = new Mismatches("render_qc/coords_report");
        string home = RepoHome();
        IReadOnlyList<object?> matrix = CoordsReport.MatrixRows(home);
        Dictionary<string, object?> limits = CoordsReport.Limits(home);
        foreach (JsonElement c in Cases("coords"))
        {
            float[] audio = Pcm(c.GetProperty("seed").GetInt64(), c.GetProperty("blocks"));
            var seams = c.GetProperty("seams").EnumerateArray().Select(e => e.GetDouble()).ToList();
            var report = CoordsReport.Build("D:/out/成片.mp4", audio, 16000, seams, matrix,
                new Dictionary<string, object?> { ["source"] = "src.mkv", ["spans"] = 3L });
            var want = (Dictionary<string, object?>)Obj(c.GetProperty("report"))!;
            // Not ported: the model-facing enrichments of the worst seams and the timeline document's summary.
            foreach (Dictionary<string, object?> row in PyObj.Items(want["seams"]).Concat(PyObj.Items(want["worst"])).OfType<Dictionary<string, object?>>())
            {
                row.Remove("safe_edges");
                row.Remove("axis");
                row.Remove("picture");
            }
            ((Dictionary<string, object?>)want["summary"]!).Remove("timeline");
            string? d = DirectorAudioGoldenTests.Near(want, report, 1e-9);
            bad.Check(d is null, () => $"seed={c.GetProperty("seed")} 回执：{d}");
            Near(bad, "verdict", c.GetProperty("verdict"), CoordsReport.Verdict(report, limits), 0);
            Near(bad, "verdict（收紧）", c.GetProperty("verdict_strict"), CoordsReport.Verdict(report, limits,
                new Dictionary<string, object?> { ["max_p0"] = 0L, ["max_relative_over"] = 0.1 }), 0);
        }
        foreach (JsonElement c in Cases("percentile"))
        {
            foreach (JsonElement row in c.GetProperty("rows").EnumerateArray())
            {
                double got = CoordsReport.Percentile(row[0].EnumerateArray().Select(e => e.GetDouble()), row[1].GetDouble());
                bad.Check(Math.Abs(got - row[2].GetDouble()) == 0, () => $"_percentile {row}");
            }
        }
        bad.AssertNone();
    }
}
