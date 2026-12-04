using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Editing;
using SmartCut.Pipeline;

namespace SmartCut.Tests;

/// <summary>
/// The audio director's relisten-and-repair loop against Python's direct_audio_rework
/// (tools/golden/g_director_loop.py): two calls in a row on synthetic tracks, with the
/// returned timeline, windows, reports, repairs, the log, the attempts, the edge anchors and
/// the saved ledger snapshot compared (waveform metrics to within float32 rounding).
/// </summary>
public class DirectorLoopGoldenTests
{
    private static object? Obj(JsonElement e) => GoldenData.ToObject(e);

    private static object? Pack(AudioDirector.ReworkResult r) => new Dictionary<string, object?>
    {
        ["spans"] = r.Spans.Select(s => (object?)new List<object?> { s.Start, s.End }).ToList(),
        ["windows"] = r.Windows.Select(w => (object?)w).ToList(),
        ["reports"] = r.Reports.Select(w => (object?)w).ToList(),
        ["error"] = r.Error,
        ["rounds"] = (long)r.RoundsUsed,
        ["modifications"] = r.Modifications,
        ["progress_total"] = r.ProgressTotal,
    };

    private static float[] Pcm(long seed, JsonElement blocks) =>
        TransitionGoldenTests.MakePcm(seed, blocks).Select(s => s / 32768f).ToArray();

    /// <summary>The stand-in cache's review_samples: floor(start·sr) to ceil(end·sr), clipped to the track.</summary>
    private static float[] Window(float[] pcm, double start, double end)
    {
        double duration = Py.Round(pcm.Length / 16000.0, 9);
        start = Py.Max(0.0, start);
        end = Py.Min(duration, end);
        if (end <= start)
        {
            return [];
        }
        int first = Math.Max(0, (int)Math.Floor(start * 16000));
        int last = Math.Min(pcm.Length, (int)Math.Ceiling(end * 16000));
        return last > first ? pcm[first..last] : [];
    }

    [Fact]
    public void ReworkLoopMatchesPython()
    {
        var bad = new Mismatches("director_loop");
        foreach (JsonElement c in GoldenData.Cases("director_loop"))
        {
            long seed = c.GetProperty("seed").GetInt64();
            var tracksPcm = new Dictionary<int, float[]>
            {
                [0] = Pcm(seed, c.GetProperty("speech_blocks")),
                [1] = Pcm(seed + 3, c.GetProperty("game_blocks")),
            };
            var data = new IndexData((Dictionary<string, object?>)Obj(c.GetProperty("data"))!);
            List<int>? requested = c.GetProperty("tracks").ValueKind == JsonValueKind.Array
                ? c.GetProperty("tracks").EnumerateArray().Select(e => e.GetInt32()).ToList()
                : null;
            List<int> selected = data.SelectedTracks(requested);
            JsonElement conf = c.GetProperty("conf");
            var logs = new List<string>();
            Dictionary<string, object?>? saved = null;
            var director = new AudioDirector(data, selected, (track, start, end) => Window(tracksPcm[track], start, end),
                new DirectorIssueLedger(), logs.Add, "TASK-LOOP", snapshot => saved = snapshot,
                reworkRounds: conf.GetProperty("director_audio_rework_rounds").GetInt32(),
                maxWindows: conf.GetProperty("director_max_review_windows").GetInt32(),
                audioGuard: GoldenData.Num(conf, "guard"), boundaryMemoryIds: ["mem1"]);
            List<Interval> spans = GoldenData.Spans(c.GetProperty("spans"));
            string label = $"seed={seed}";
            AudioDirector.ReworkResult first = director.DirectAudioRework(spans);
            AudioDirector.ReworkResult second = director.DirectAudioRework(first.Spans, first.ProgressTotal);
            void Check(string what, JsonElement want, object? got, double tolerance = 2e-4)
            {
                string? difference = DirectorAudioGoldenTests.Near(Obj(want), got, tolerance);
                bad.Check(difference is null, () => $"{label} {what}：{difference}");
            }
            Check("第一轮", c.GetProperty("first"), Pack(first));
            Check("第二轮", c.GetProperty("second"), Pack(second));
            var wantLogs = c.GetProperty("logs").EnumerateArray().Select(e => e.GetString()!).ToList();
            bad.Check(wantLogs.SequenceEqual(logs), () => $"{label} 日志应为\n{string.Join("\n", wantLogs)}\nC# 得到\n{string.Join("\n", logs)}");
            Check("修复次数", c.GetProperty("attempts"), director.Attempts.ToDictionary(p => p.Key, p => (object?)p.Value), 0);
            Check("切口锚点", c.GetProperty("lineage"), director.LineageToPython(), 0);
            bad.Check(director.AnchorSerial == c.GetProperty("serial").GetInt64(), () => $"{label} 锚点序号不同");
            Check("引用的经验", c.GetProperty("applied_memory"), director.AppliedMemoryIds.Order(StringComparer.Ordinal).Select(x => (object?)x).ToList(), 0);
            Check("保存的台账", c.GetProperty("saved"), saved);
        }
        bad.AssertNone();
    }
}
