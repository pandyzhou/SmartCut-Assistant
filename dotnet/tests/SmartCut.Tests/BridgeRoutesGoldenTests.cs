using System.Text;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Premiere;
using SmartCut.Pipeline;

namespace SmartCut.Tests;

/// <summary>
/// The panel routes against Python (tools/golden/g_bridge_routes.py): build_view and find_latest
/// on rebuilt work folders, the standalone transcription's track choice, timeline duration and
/// audio assembly, and pr_engine.plan / step with the scripted stand-in model.
/// </summary>
public class BridgeRoutesGoldenTests
{
    private static IEnumerable<JsonElement> Cases(string fn) =>
        GoldenData.Cases("bridge_routes").Where(c => c.GetProperty("fn").GetString() == fn);

    private static object? Obj(JsonElement e) => GoldenData.ToObject(e);

    private static void Near(Mismatches bad, string label, object? want, object? got, double tolerance = 0)
    {
        string? d = DirectorAudioGoldenTests.Near(want, got, tolerance);
        bad.Check(d is null, () => $"{label}：{d}");
    }

    private static object? Replace(object? value, string token, string with) =>
        GoldenData.ToObject(JsonDocument.Parse(PyJson.Dumps(value).Replace(token, JsonEncodedText.Encode(with).ToString())).RootElement);

    [Fact]
    public void SequenceViewMatchesPython()
    {
        var bad = new Mismatches("bridge_routes/view");
        foreach (JsonElement c in Cases("view"))
        {
            string home = Directory.CreateTempSubdirectory("golden_bridge_").FullName;
            try
            {
                string work = PrRoutes.IndexRoot(home);
                Directory.CreateDirectory(work);
                string sequenceText = GoldenData.Str(c, "sequence_text").Replace("{HOME}", home);
                foreach (string line in sequenceText.Split('\n'))
                {
                    string[] parts = line.Split('|');
                    if (parts.Length >= 8 && parts[0] is "V" or "A" && !File.Exists(parts[7]))
                    {
                        File.WriteAllBytes(parts[7], "x"u8.ToArray());
                    }
                }
                var indexes = (Dictionary<string, object?>)Replace(Obj(c.GetProperty("indexes")), "{HOME}", home)!;
                foreach (var (name, data) in indexes)
                {
                    string source = PyObj.Str(((Dictionary<string, object?>)data!)["source"]);
                    if (!File.Exists(source))
                    {
                        File.WriteAllBytes(source, "x"u8.ToArray());
                    }
                    Directory.CreateDirectory(Path.Combine(work, name, "plans"));
                    File.WriteAllText(Path.Combine(work, name, "index.json"), PyJson.Dumps(data), new UTF8Encoding(false));
                }
                foreach (JsonElement plan in c.GetProperty("plans").EnumerateArray())
                {
                    string path = Path.Combine(work, GoldenData.Str(plan, "index"), "plans", GoldenData.Str(plan, "file"));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, plan.GetProperty("doc").GetRawText(), new UTF8Encoding(false));
                    File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddSeconds(GoldenData.Num(plan, "mtime")));
                }
                Directory.CreateDirectory(PrRoutes.WorkRoot(home));
                File.WriteAllText(Path.Combine(PrRoutes.WorkRoot(home), "pr_sequence.txt"), sequenceText, new UTF8Encoding(false));
                string signature = "";
                PrSequence? sequence = SequenceText.Parse(sequenceText);
                if (c.GetProperty("cache").ValueKind == JsonValueKind.Object)
                {
                    // The fingerprint covers the clips' absolute paths, which live in another temporary
                    // folder here: a cache that was current for Python's sequence is re-stamped for this one.
                    var cache = (Dictionary<string, object?>)Obj(c.GetProperty("cache"))!;
                    if (cache.GetValueOrDefault("sequence_fingerprint") as string != "old")
                    {
                        cache["sequence_fingerprint"] = PrWorkflow.SequenceFingerprint(sequence);
                    }
                    Directory.CreateDirectory(PrRoutes.SubtitleDir(home));
                    File.WriteAllText(Path.Combine(PrRoutes.SubtitleDir(home), "序列字幕.json"), PyJson.Dumps(cache), new UTF8Encoding(false));
                    signature = GoldenData.Str(c, "asr_signature");
                }
                var settings = (Dictionary<string, object?>)Obj(c.GetProperty("settings"))!;
                List<long> configured = PrRoutes.ConfiguredTracks(settings);
                Dictionary<string, object?> view = PrRoutes.BuildView(sequence, home, configured, signature);
                Near(bad, "build_view", Obj(c.GetProperty("view")), Replace(view, JsonEncodedText.Encode(home).ToString(), "{HOME}"));
                Dictionary<string, object?>? latest = PrRoutes.FindLatest(home);
                if (latest is not null)
                {
                    latest["index_dir"] = Path.GetRelativePath(home, (string)latest["index_dir"]!);
                    latest["source"] = Path.GetRelativePath(home, (string)latest["source"]!);
                }
                Near(bad, "find_latest", Obj(c.GetProperty("latest")), latest);
                object selected;
                try
                {
                    selected = PrRoutes.SelectedTranscriptionTracks(sequence!, configured).Select(t => (object?)t).ToList();
                }
                catch (ArgumentException ex)
                {
                    selected = "ValueError: " + ex.Message;
                }
                Near(bad, "_selected_transcription_tracks", Obj(c.GetProperty("selected")), selected);
                object duration;
                try
                {
                    duration = PrRoutes.SequenceDuration(sequence!);
                }
                catch (ArgumentException ex)
                {
                    duration = "ValueError: " + ex.Message;
                }
                Near(bad, "_sequence_duration", Obj(c.GetProperty("duration")), duration);
            }
            finally
            {
                try
                {
                    Directory.Delete(home, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
        bad.AssertNone();
    }

    [Fact]
    public void TimelineAudioMatchesPython()
    {
        var bad = new Mismatches("bridge_routes/assemble");
        string folder = Directory.CreateTempSubdirectory("golden_assemble_").FullName;
        string media = Path.Combine(folder, "src.mkv");
        File.WriteAllBytes(media, "x"u8.ToArray());
        try
        {
            foreach (JsonElement c in Cases("assemble"))
            {
                var seq = (Dictionary<string, object?>)Replace(Obj(c.GetProperty("sequence")), "{MEDIA}", media)!;
                var clips = PyObj.Items(seq["clips"]).OfType<Dictionary<string, object?>>().Select(r => new PrClip(
                    PyObj.Str(r["kind"]), (long)PyObj.Float(r["track"])!.Value, PyObj.Float(r["start"])!.Value, PyObj.Float(r["end"])!.Value,
                    PyObj.Float(r["in"])!.Value, PyObj.Float(r["out"])!.Value, PyObj.Str(r["name"]), PyObj.Str(r["path"]))).ToList();
                var sequence = new PrSequence(PyObj.Items(seq["head"]).Select(PyObj.Str).ToList(), "s", "", clips, []);
                JsonElement seeds = c.GetProperty("seeds");
                float[] Load(string path, int stream, double start, double end)
                {
                    string key = $"{stream}|{Py.FormatFixed(start, 3)}|{Py.FormatFixed(end, 3)}";
                    JsonElement row = seeds.GetProperty(key);
                    var blocks = JsonDocument.Parse($"[[{row[1].GetInt64()}, 30, 2]]").RootElement;
                    return TransitionGoldenTests.MakePcm(row[0].GetInt64(), blocks).Select(v => v / 32768f).ToArray();
                }
                var tracks = c.GetProperty("tracks").EnumerateArray().Select(e => e.GetInt64()).ToList();
                var (audio, duration, decoded) = PrRoutes.AssembleSequenceAudio(sequence, tracks, Load, _ => { }, []);
                string label = $"{clips.Count} 段";
                bad.Check(audio.Length == c.GetProperty("samples").GetInt32(), () => $"{label} 采样数 {audio.Length}/{c.GetProperty("samples")}");
                bad.Check(decoded == c.GetProperty("decoded").GetInt32(), () => $"{label} 片段数");
                Near(bad, label + " 时长", GoldenData.Num(c, "duration"), duration);
                double checksum = NumpyMathAccess.Sum(audio.Select(v => (double)Math.Abs(v)).ToArray());
                Near(bad, label + " 校验和", GoldenData.Num(c, "checksum"), checksum, 1e-6);
                var simplified = c.GetProperty("simplified").EnumerateArray().Select(r => (r[0].GetDouble(), r[1].GetDouble(), r[2].GetString()!)).ToList();
                Near(bad, label + " 缓存行", Obj(c.GetProperty("cache_rows")), PrRoutes.CacheRows(simplified, audio, duration).Select(r => (object?)r).ToList(), 1e-9);
                foreach (JsonElement row in c.GetProperty("energy").EnumerateArray())
                {
                    double? db = row[0].ValueKind == JsonValueKind.Number ? row[0].GetDouble() : null;
                    bad.Check(PrRoutes.EnergyWord(db) == row[1].GetString(), () => $"_energy_word({row[0]})");
                }
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
        bad.AssertNone();
    }

    [Fact]
    public void PremiereEngineMatchesPython()
    {
        var bad = new Mismatches("bridge_routes/pr_engine");
        foreach (JsonElement c in Cases("engine"))
        {
            string home = Directory.CreateTempSubdirectory("golden_engine_").FullName;
            try
            {
                Directory.CreateDirectory(Path.Combine(home, "conf"));
                File.WriteAllText(Path.Combine(home, "conf", "settings.json"), GoldenData.Str(c, "settings"), new UTF8Encoding(false));
                var view = (Dictionary<string, object?>)Obj(c.GetProperty("view"))!;
                string answer = GoldenData.Str(c, "answer");
                foreach (string fn in new[] { "plan", "step" })
                {
                    JsonElement want = c.GetProperty(fn);
                    var calls = new List<object?>();
                    var logs = new List<string>();
                    string Chat(string system, string user, int tokens)
                    {
                        calls.Add(new Dictionary<string, object?> { ["system"] = system, ["user"] = user, ["max_tokens"] = (long)tokens });
                        return answer;
                    }
                    Dictionary<string, object?> result = fn == "plan" ? PrRoutes.Plan(view, home, Chat, logs.Add) : PrRoutes.Step(view, Chat, logs.Add);
                    Near(bad, fn + " 结果", Obj(want.GetProperty("result")), result, 1e-9);
                    var wantCalls = PyObj.Items(Obj(want.GetProperty("calls"))).OfType<Dictionary<string, object?>>().Where(r => r.ContainsKey("system")).Select(r => (object?)r).ToList();
                    Near(bad, fn + " 问模型", wantCalls, calls);
                    Near(bad, fn + " 日志", Obj(want.GetProperty("logs")), logs.Select(l => (object?)l).ToList());
                }
            }
            finally
            {
                Directory.Delete(home, recursive: true);
            }
        }
        foreach (JsonElement c in Cases("engine_bad"))
        {
            Near(bad, "plan(不可读)", Obj(c.GetProperty("plan")), PrRoutes.Plan(new Dictionary<string, object?> { ["ok"] = false }, ".", (_, _, _) => "", _ => { }));
            Near(bad, "step(无片段)", Obj(c.GetProperty("step")), PrRoutes.Step(new Dictionary<string, object?> { ["ok"] = true, ["clips"] = new List<object?>() }, (_, _, _) => "", _ => { }));
            Near(bad, "plan(无台词)", Obj(c.GetProperty("empty")), PrRoutes.Plan(new Dictionary<string, object?>
            {
                ["ok"] = true, ["clips"] = new List<object?> { new Dictionary<string, object?> { ["segments"] = new List<object?>() } },
            }, ".", (_, _, _) => "", _ => { }));
        }
        bad.AssertNone();
    }

    /// <summary>numpy's pairwise float64 sum (np.abs(audio).astype(np.float64).sum()).</summary>
    private static class NumpyMathAccess
    {
        public static double Sum(double[] values) => SmartCut.Core.Analysis.NumpyMath.PairwiseSum(values);
    }
}
