using System.Globalization;
using SmartCut.Core;

namespace SmartCut.Media;

/// <summary>
/// The picture-change signal of video_frame_cache.analyze_motion: every <c>step</c> seconds,
/// the mean absolute difference between neighbouring small grey frames, divided by 64.
/// Python decodes a 2 fps, 384-pixel JPEG proxy with OpenCV and shrinks it to 96 pixels;
/// here ffmpeg produces the same 2 fps frames already grey and small, so the values follow
/// Python's closely but not to the last digit (different resampling and no JPEG round trip).
/// </summary>
public static class MotionSampler
{
    public const double ProxyFps = 2.0;
    public const int ProxyWidth = 384;

    /// <summary>Times (seconds) and picture changes (0–1); empty when the file has no video.</summary>
    public static (List<double> Times, List<double> Diffs) Sample(string path, double step = 1.0, int smallWidth = 96,
        string? ffmpeg = null, MediaInfo? info = null, CancellationToken cancel = default)
    {
        string exe = ffmpeg ?? Ffmpeg.Find();
        info ??= MediaProbe.Probe(path, exe);
        if (!info.HasVideo || info.Width <= 0 || info.Height <= 0)
        {
            return ([], []);
        }
        // The proxy's height follows ffmpeg's scale=384:-2 rule (rounded, even); Python then
        // shrinks it to smallWidth with int() truncation.
        long proxyHeight = Rescale(ProxyWidth, info.Height, info.Width * 2) * 2;
        int width = smallWidth;
        int height = Math.Max(2, (int)(proxyHeight * smallWidth / (double)ProxyWidth));
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-i", path,
            "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", string.Create(CultureInfo.InvariantCulture,
                $"fps={ProxyFps:g},scale={ProxyWidth}:-2:flags=area,scale={width}:{height}:flags=bilinear,format=gray"),
            "-f", "rawvideo", "pipe:1",
        };
        using var frames = new MemoryStream();
        Ffmpeg.RunInto(exe, args, frames, out _, TimeSpan.FromHours(4), cancel);
        int frameBytes = width * height;
        byte[] data = frames.GetBuffer();
        int frameCount = (int)(frames.Length / frameBytes);
        if (frameCount == 0)
        {
            return ([], []);
        }
        double duration = Math.Max(0.0, (frameCount - 1) / ProxyFps);
        step = Math.Max(0.1, step);
        int count = Math.Max(1, (int)(duration / step) + 1);
        var times = new List<double>(count);
        var diffs = new List<double>(count);
        int previous = -1;
        for (int i = 0; i < count; i++)
        {
            double requested = Py.Min(duration, i * step);
            int index = (int)Math.Min(Py.RoundToInteger(requested * ProxyFps), frameCount - 1);
            times.Add(requested);
            diffs.Add(previous < 0 ? 0.0 : MeanAbsDiff(data.AsSpan(previous * frameBytes, frameBytes), data.AsSpan(index * frameBytes, frameBytes)) / 64.0);
            previous = index;
        }
        return (times, diffs);
    }

    /// <summary>av_rescale(a, b, c): a·b/c rounded to nearest, halves away from zero (all positive here).</summary>
    internal static long Rescale(long a, long b, long c) => ((a * b) + (c / 2)) / c;

    private static double MeanAbsDiff(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        long sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            sum += Math.Abs(a[i] - b[i]);
        }
        return sum / (double)a.Length;
    }
}
