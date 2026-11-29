using System.Security.Cryptography;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Media;

namespace SmartCut.Tests;

/// <summary>
/// The media layer against index.py / autocut.py: banner parsing, track labels and the exact
/// ffmpeg arguments without ffmpeg; and, on files the golden job made with the pinned ffmpeg,
/// probing, level measuring and decoding with that same ffmpeg (SMARTCUT_FFMPEG).
/// </summary>
public class MediaGoldenTests
{
    private const string Source = "in 素材.mp4";

    [Fact]
    public void MatchesPython()
    {
        var bad = new Mismatches("media");
        IReadOnlyList<JsonElement> cases = GoldenData.Cases("media");
        bool real = cases.Any(c => c.GetProperty("fn").GetString()!.StartsWith("real_", StringComparison.Ordinal));
        if (Environment.GetEnvironmentVariable("CI") == "true")
        {
            Assert.True(real, "CI 的 golden 数据里没有真实媒体用例：golden 任务应设置 SMARTCUT_FFMPEG");
        }
        string? ffmpeg = Environment.GetEnvironmentVariable("SMARTCUT_FFMPEG");
        if (real)
        {
            Assert.False(string.IsNullOrEmpty(ffmpeg), "golden 数据有真实媒体用例，但没有设置 SMARTCUT_FFMPEG");
        }
        foreach (JsonElement c in cases)
        {
            string fn = c.GetProperty("fn").GetString()!;
            switch (fn)
            {
                case "probe_streams":
                {
                    byte[] stderr = Convert.FromBase64String(c.GetProperty("stderr").GetString()!);
                    string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
                    string got = GoldenData.Try(() => PyJson.Dumps(MediaProbe.Parse(stderr).ToPython()));
                    bad.Check(got == want, () =>
                    {
                        string shown = PyJson.Dumps(MediaProbe.DecodeText(stderr));
                        return $"probe_streams({shown[..Math.Min(200, shown.Length)]})：{GoldenData.FirstDifference(want, got)}";
                    });
                    break;
                }
                case "track_label":
                {
                    string want = c.GetProperty("result").GetString()!;
                    string got = MediaProbe.TrackLabel((int)GoldenData.Int(c, "ordinal"), GoldenData.Str(c, "codec"),
                        GoldenData.Int(c, "channels"), GoldenData.Int(c, "sample_rate"));
                    bad.Check(got == want, () => $"_track_label 应为 {want}，C# 得到 {got}");
                    break;
                }
                case "extract_args":
                {
                    double? limit = c.GetProperty("max_seconds").ValueKind == JsonValueKind.Null ? null : GoldenData.Number(c.GetProperty("max_seconds"));
                    List<string> got = AudioDecoder.DecodeArguments(Source, Tracks(c), limit, (int)GoldenData.Int(c, "sr"),
                        c.GetProperty("normalize").GetBoolean(), "C:\\tmp\\out.wav");
                    CompareArgs(bad, "extract_audio_wav", c.GetProperty("args"), got);
                    break;
                }
                case "window_args":
                {
                    List<string>? got = AudioDecoder.WindowCommand(Source, Tracks(c), GoldenData.Number(c.GetProperty("start")),
                        GoldenData.Number(c.GetProperty("end")));
                    CompareArgs(bad, "load_audio_window_mono16k", c.GetProperty("args"), got);
                    break;
                }
                case "level_args":
                {
                    double step = Py.Min(GoldenData.Number(c.GetProperty("seconds")), 8.0);
                    double[] spots = TrackLevels.Spots(GoldenData.Number(c.GetProperty("duration")));
                    var got = new List<object?>();
                    foreach (JsonElement ordinal in c.GetProperty("ordinals").EnumerateArray())
                    {
                        foreach (double spot in spots)
                        {
                            List<string> args = TrackLevels.SpotArguments(Source, ordinal.GetInt32(), spot, step);
                            got.Add(args.GetRange(0, args.Count - 3).Cast<object?>().ToList()); // Python ends with a WAV path instead of -f s16le pipe:1
                        }
                    }
                    string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("args")));
                    string gotText = PyJson.Dumps(got);
                    bad.Check(gotText == want, () => $"probe_track_levels 的命令：{GoldenData.FirstDifference(want, gotText)}");
                    break;
                }
                case "ffmpeg_sources":
                {
                    string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
                    string got = PyJson.Dumps(FfmpegInstaller.Sources
                        .Select(s => (object?)new List<object?> { s.Url, s.Label, s.Size, s.Sha256 }).ToList());
                    bad.Check(got == want, () => $"FfmpegInstaller.Sources 和 installer.FFMPEG_SOURCES 不同：{GoldenData.FirstDifference(want, got)}");
                    break;
                }
                case "real_probe":
                {
                    string want = PyJson.Dumps(GoldenData.ToObject(c.GetProperty("result")));
                    string got = GoldenData.Try(() => PyJson.Dumps(MediaProbe.Probe(MediaFile(c), ffmpeg).ToPython()));
                    bad.Check(got == want, () => $"{GoldenData.Str(c, "file")} 的 probe_streams：{GoldenData.FirstDifference(want, got)}");
                    break;
                }
                case "real_levels":
                    CheckLevels(bad, c, ffmpeg!);
                    break;
                case "real_decode":
                    ComparePcm(bad, c, () => AudioDecoder.Decode(MediaFile(c), Tracks(c), ffmpeg: ffmpeg));
                    break;
                case "real_window":
                    ComparePcm(bad, c, () => AudioDecoder.DecodeWindow(MediaFile(c), Tracks(c),
                        GoldenData.Number(c.GetProperty("start")), GoldenData.Number(c.GetProperty("end")), ffmpeg));
                    break;
                case "real_extract":
                {
                    double? limit = c.GetProperty("max_seconds").ValueKind == JsonValueKind.Null ? null : GoldenData.Number(c.GetProperty("max_seconds"));
                    ComparePcm(bad, c, () => AudioDecoder.Decode(MediaFile(c), Tracks(c), limit, c.GetProperty("normalize").GetBoolean(), ffmpeg));
                    break;
                }
                case "identity":
                    CheckIdentity(bad, c);
                    break;
                case "real_motion":
                {
                    string file = GoldenData.Str(c, "file");
                    double step = GoldenData.Number(c.GetProperty("step"));
                    List<double> wantTimes = GoldenData.Numbers(c.GetProperty("times"));
                    List<double> wantDiffs = GoldenData.Numbers(c.GetProperty("diffs"));
                    (List<double> times, List<double> diffs) = MotionSampler.Sample(MediaFile(c), step, 96, ffmpeg);
                    bad.Check(times.Count == wantTimes.Count && times.Zip(wantTimes).All(p => GoldenData.Same(p.First, p.Second)),
                        () => $"{file} 的画面采样时间（step {step}）：Python {wantTimes.Count} 个，C# {times.Count} 个");
                    // Different resampling and no JPEG round trip: close, not identical.
                    bad.Check(diffs.Count == wantDiffs.Count && diffs.Zip(wantDiffs).All(p => Math.Abs(p.First - p.Second) <= Math.Max(0.02, 0.2 * Math.Abs(p.Second))),
                        () => $"{file} 的画面变化（step {step}）：\n  Python {PyJson.Dumps(wantDiffs.Take(12).ToList())}\n  C#     {PyJson.Dumps(diffs.Take(12).ToList())}");
                    break;
                }
                case "normalized_path":
                {
                    string create = GoldenData.Str(c, "create");
                    if (!File.Exists(create))
                    {
                        File.WriteAllText(create, "x");
                    }
                    string path = GoldenData.Str(c, "path");
                    string want = GoldenData.Str(c, "result");
                    string got = GoldenData.Try(() => MediaIdentity.NormalizedPath(path));
                    bad.Check(got == want, () => $"normalized_path({path}) 应为 {want}，C# 得到 {got}");
                    break;
                }
                default:
                    bad.Check(false, () => $"未知用例类型 {fn}");
                    break;
            }
        }
        bad.AssertNone();
    }

    private static List<int> Tracks(JsonElement c) => c.GetProperty("tracks").EnumerateArray().Select(t => t.GetInt32()).ToList();

    private static string MediaFile(JsonElement c) => Path.Combine(GoldenData.Dir, "media", GoldenData.Str(c, "file"));

    private static void CompareArgs(Mismatches bad, string fn, JsonElement wantArgs, List<string>? got)
    {
        string want = PyJson.Dumps(GoldenData.ToObject(wantArgs));
        string gotText = PyJson.Dumps(got?.Cast<object?>().ToList());
        bad.Check(gotText == want, () => $"{fn} 的命令：{GoldenData.FirstDifference(want, gotText)}");
    }

    private static void CheckLevels(Mismatches bad, JsonElement c, string ffmpeg)
    {
        string file = GoldenData.Str(c, "file");
        List<TrackLevel> got;
        try
        {
            got = TrackLevels.Probe(MediaFile(c), 12.0, ffmpeg);
        }
        catch (Exception ex)
        {
            bad.Check(false, () => $"{file} 的 probe_track_levels 抛出 {ex.GetType().Name}: {ex.Message}");
            return;
        }
        List<JsonElement> want = c.GetProperty("result").EnumerateArray().ToList();
        List<double> raw = GoldenData.Numbers(c.GetProperty("raw"));
        bad.Check(got.Count == want.Count, () => $"{file}：Python 测了 {want.Count} 条音轨，C# {got.Count} 条");
        for (int i = 0; i < Math.Min(got.Count, want.Count); i++)
        {
            TrackLevel level = got[i];
            JsonElement row = want[i];
            double wantDb = GoldenData.Number(row.GetProperty("db"));
            int index = i;
            bad.Check(level.Ordinal == row.GetProperty("ordinal").GetInt32() && level.Label == GoldenData.Str(row, "label")
                      && level.Silent == row.GetProperty("silent").GetBoolean(),
                () => $"{file} 第 {index} 条音轨：Python {row.GetRawText()}，C# {PyJson.Dumps(level.ToPython())}");
            // Python sums float32 and C# double, so the unrounded levels differ by a hair;
            // the rounded ones must agree unless Python's value sits right on a rounding edge.
            bad.Check(Math.Abs(level.RawDb - raw[i]) <= 1e-3,
                () => $"{file} 第 {index} 条音轨的电平：Python {Py.Repr(raw[i])} dB，C# {Py.Repr(level.RawDb)} dB");
            double edge = Math.Abs((Math.Abs(raw[i]) * 10 % 1) - 0.5);
            bad.Check(GoldenData.Same(level.Db, wantDb) || edge < 1e-3,
                () => $"{file} 第 {index} 条音轨显示的电平：Python {Py.Repr(wantDb)}，C# {Py.Repr(level.Db)}");
        }
    }

    private static void CheckIdentity(Mismatches bad, JsonElement c)
    {
        string file = GoldenData.Str(c, "file");
        string path = MediaFile(c);
        var python = (Dictionary<string, object?>)GoldenData.ToObject(c.GetProperty("identity"))!;
        string fingerprint = GoldenData.Try(() => MediaIdentity.SampledSha256(path));
        bad.Check(fingerprint == GoldenData.Str(c, "fingerprint"), () => $"{file} 的 sampled_sha256：Python {GoldenData.Str(c, "fingerprint")}，C# {fingerprint}");
        string small = GoldenData.Try(() => MediaIdentity.SampledSha256(path, 1000));
        bad.Check(small == GoldenData.Str(c, "fingerprint_small"), () => $"{file} 的 sampled_sha256(1000)：Python {GoldenData.Str(c, "fingerprint_small")}，C# {small}");
        bad.Check(MediaIdentity.IdentityKey(python) == (string)python["identity_key"]!, () => $"{file} 的 identity_key 和 Python 不同");
        bad.Check(MediaIdentity.IdentityKey(python, "pcm-cache") == GoldenData.Str(c, "purpose_key"), () => $"{file} 带用途的 identity_key 和 Python 不同");
        string recorded = GoldenData.Str(c, "path");
        string normalized = GoldenData.Try(() => MediaIdentity.NormalizedPath(recorded));
        bad.Check(normalized == GoldenData.Str(c, "normalized"), () => $"normalized_path({recorded})：Python {GoldenData.Str(c, "normalized")}，C# {normalized}");
        Dictionary<string, object?> mine = MediaIdentity.SourceIdentity(path);
        bad.Check(Equals(mine["source_fingerprint"], python["source_fingerprint"]) && Equals(mine["source_size"], python["source_size"])
                  && Equals(mine["fingerprint_bytes"], python["fingerprint_bytes"]) && Equals(mine["schema"], python["schema"]),
            () => $"{file} 的 source_identity：Python {PyJson.Dumps(python)}，C# {PyJson.Dumps(mine)}");
        bad.Check(MediaIdentity.Matches(mine, MediaIdentity.SourceIdentity(path)), () => $"{file}：同一文件的两次 source_identity 不匹配");
        var changed = new Dictionary<string, object?>(mine) { ["source_size"] = (long)mine["source_size"]! + 1 };
        bad.Check(!MediaIdentity.Matches(changed, mine), () => $"{file}：大小不同也判成匹配");
    }

    private static void ComparePcm(Mismatches bad, JsonElement c, Func<float[]> decode)
    {
        JsonElement pcm = c.GetProperty("pcm");
        long wantCount = GoldenData.Int(pcm, "n");
        string wantHash = GoldenData.Str(pcm, "sha256");
        string got;
        try
        {
            float[] samples = decode();
            got = $"{samples.Length} 个采样 {PcmHash(samples)}";
        }
        catch (Exception ex)
        {
            got = $"<{ex.GetType().Name}: {ex.Message}>";
        }
        string want = $"{wantCount} 个采样 {wantHash}";
        bad.Check(got == want, () => $"{c.GetProperty("fn").GetString()} {GoldenData.Str(c, "file")} 音轨 {c.GetProperty("tracks").GetRawText()}：Python {want}，C# {got}");
    }

    internal static string PcmHash(float[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short value = (short)(samples[i] * 32768f);
            bytes[2 * i] = (byte)value;
            bytes[(2 * i) + 1] = (byte)(value >> 8);
        }
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
