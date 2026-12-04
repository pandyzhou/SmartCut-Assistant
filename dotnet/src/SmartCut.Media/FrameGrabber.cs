using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SmartCut.Core;
using SmartCut.Core.Render;

namespace SmartCut.Media;

/// <summary>
/// The pictures the transition role looks at. Python decodes JPEG stills with OpenCV; here
/// FFmpeg hands over raw BGR frames of the same size, so the histograms see the picture
/// without a JPEG round trip and the distances differ from Python's in the last digits.
/// </summary>
public static class FrameGrabber
{
    private static readonly ConcurrentDictionary<string, IReadOnlyList<string>> HwaccelCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, List<double>> ShotCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>index.hwaccel_args: ["-hwaccel", cuda or d3d11va] when this FFmpeg lists one, else nothing.</summary>
    public static IReadOnlyList<string> HwaccelArgs(string ffmpeg) => HwaccelCache.GetOrAdd(ffmpeg, exe =>
    {
        try
        {
            FfmpegRun run = Ffmpeg.Run(exe, ["-hide_banner", "-hwaccels"], TimeSpan.FromSeconds(30));
            var have = Encoding.UTF8.GetString(run.Stdout).Split('\n').Select(line => line.Trim()).ToHashSet();
            foreach (string candidate in new[] { "cuda", "d3d11va" })
            {
                if (have.Contains(candidate))
                {
                    return ["-hwaccel", candidate];
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
        return [];
    });

    /// <summary>The output size of scale=W:-2: the source aspect, height rounded to an even number.</summary>
    public static (int Width, int Height) ScaledSize(MediaInfo media, int width)
    {
        long height = media.Width > 0 && media.Height > 0 ? MotionSampler.Rescale(width, media.Height, media.Width * 2) * 2 : width * 9 / 16 / 2 * 2;
        return (width, (int)Math.Max(2, height));
    }

    /// <summary>
    /// _grab_frames: one picture per distinct time, <paramref name="width"/> pixels wide, read in
    /// parallel; GPU decoding first, then plain decoding; null where neither gave a frame.
    /// </summary>
    public static Dictionary<double, BgrFrame?> Grab(string ffmpeg, string source, MediaInfo media, IEnumerable<double> times,
        int width = 160, int workers = 8, CancellationToken cancel = default, string? scaleFlags = null)
    {
        var (w, h) = ScaledSize(media, width);
        string scale = scaleFlags is null ? $"scale={w}:{h}" : $"scale={w}:{h}:flags={scaleFlags}";
        IReadOnlyList<string> hw = HwaccelArgs(ffmpeg);
        var result = new ConcurrentDictionary<double, BgrFrame?>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, workers), CancellationToken = cancel };
        try
        {
            GrabAll();
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(
                ex.InnerExceptions.FirstOrDefault(e => e is OperationCanceledException) ?? ex.InnerExceptions[0]).Throw();
            throw;
        }
        return new Dictionary<double, BgrFrame?>(result);

        void GrabAll() => Parallel.ForEach(times.Distinct().Order(), options, t =>
        {
            List<string> tail =
            [
                "-ss", Py.FormatFixed(t, 3), "-i", source, "-frames:v", "1",
                "-vf", scale, "-f", "rawvideo", "-pix_fmt", "bgr24", "pipe:1",
            ];
            List<string> head = ["-hide_banner", "-loglevel", "error", "-nostdin"];
            BgrFrame? frame = null;
            // GPU decoding first; some material and card pairs cannot do it (10-bit 4:2:2), so then plain decoding.
            List<IReadOnlyList<string>> attempts = hw.Count > 0 ? [hw, []] : [[]];
            foreach (IReadOnlyList<string> accel in attempts)
            {
                try
                {
                    FfmpegRun run = Ffmpeg.Run(ffmpeg, head.Concat(accel).Concat(tail), TimeSpan.FromSeconds(60), cancel);
                    if (run.ExitCode == 0 && run.Stdout.Length >= w * h * 3)
                    {
                        frame = new BgrFrame(w, h, run.Stdout[..(w * h * 3)]);
                        break;
                    }
                }
                catch (TimeoutException)
                {
                }
            }
            result[t] = frame;
        });
    }

    /// <summary>
    /// shot_cuts_of: the source's shot cuts (frames.analyze at 2 fps, 192 pixels wide, threshold
    /// 0.45), remembered per file and kept in shot_cuts.json in the index folder, which Python
    /// reads too (it is keyed by path, size and whole-second modification time).
    /// </summary>
    public static List<double> ShotCuts(string ffmpeg, string source, MediaInfo media, string? indexDir,
        Action<string>? log = null, CancellationToken cancel = default)
    {
        if (string.IsNullOrEmpty(source) || !File.Exists(source))
        {
            return [];
        }
        var file = new FileInfo(source);
        long size = file.Length;
        long mtime = (long)Math.Truncate((file.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds);
        string key = $"{source}|{size}|{mtime}";
        if (ShotCache.TryGetValue(key, out List<double>? cached))
        {
            return cached;
        }
        string? cachePath = !string.IsNullOrEmpty(indexDir) && Directory.Exists(indexDir) ? Path.Combine(indexDir, "shot_cuts.json") : null;
        if (cachePath is not null && File.Exists(cachePath))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("size", out JsonElement s) && s.TryGetInt64(out long cachedSize) && cachedSize == size
                    && root.TryGetProperty("mtime", out JsonElement m) && m.TryGetInt64(out long cachedMtime) && cachedMtime == mtime
                    && root.TryGetProperty("source", out JsonElement src) && src.GetString() == source)
                {
                    List<double> cuts = root.GetProperty("cuts").EnumerateArray().Select(e => e.GetDouble()).ToList();
                    ShotCache[key] = cuts;
                    return cuts;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
            }
        }
        List<double> found;
        try
        {
            found = DetectShots(ffmpeg, source, media, log, cancel);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            found = [];
        }
        ShotCache[key] = found;
        if (cachePath is not null)
        {
            try
            {
                var blob = new Dictionary<string, object?>
                {
                    ["source"] = source,
                    ["size"] = size,
                    ["mtime"] = mtime,
                    ["cuts"] = found.Take(4000).Select(c => (object?)c).ToList(),
                };
                File.WriteAllText(cachePath, PyJson.Dumps(blob), new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return found;
    }

    /// <summary>frames.analyze's cuts: 8×8×8 colour histograms of 2 fps frames, streamed so a long recording never sits in memory.</summary>
    public static List<double> DetectShots(string ffmpeg, string source, MediaInfo media, Action<string>? log = null,
        CancellationToken cancel = default, double fps = 2.0, int width = 192, double threshold = 0.45)
    {
        if (!media.HasVideo)
        {
            return [];
        }
        var started = System.Diagnostics.Stopwatch.StartNew();
        var (w, h) = ScaledSize(media, width);
        var sink = new HistogramSink(w, h);
        List<string> args =
        [
            "-hide_banner", "-loglevel", "error", "-nostdin", "-i", source, "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", string.Create(CultureInfo.InvariantCulture, $"fps={fps:g},scale={w}:{h}"),
            "-f", "rawvideo", "-pix_fmt", "bgr24", "pipe:1",
        ];
        Ffmpeg.RunInto(ffmpeg, args, sink, out _, TimeSpan.FromHours(4), cancel);
        List<double> times = Enumerable.Range(0, sink.Histograms.Count).Select(i => i / fps).ToList();
        List<double> cuts = FrameHistograms.ShotBoundaries(times, sink.Histograms, threshold);
        log?.Invoke($"画面识别：抽 {times.Count} 帧（{Py.FormatG(fps)}fps，宽 {width}），找到 {cuts.Count} 个镜头切换点，用时 {Py.FormatFixed(started.Elapsed.TotalSeconds, 1)} 秒");
        return cuts;
    }

    /// <summary>A write-only stream that turns every complete BGR frame into its colour histogram.</summary>
    private sealed class HistogramSink(int width, int height) : Stream
    {
        private readonly byte[] _frame = new byte[width * height * 3];
        private int _filled;

        public List<float[]> Histograms { get; } = [];

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                int take = Math.Min(buffer.Length, _frame.Length - _filled);
                buffer[..take].CopyTo(_frame.AsSpan(_filled));
                _filled += take;
                buffer = buffer[take..];
                if (_filled == _frame.Length)
                {
                    Histograms.Add(FrameHistograms.Colour(new BgrFrame(width, height, _frame)));
                    _filled = 0;
                }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
