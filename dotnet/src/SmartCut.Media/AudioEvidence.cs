using System.Buffers.Binary;
using System.Text;
using SmartCut.Core;
using SmartCut.Core.Editing;

namespace SmartCut.Media;

/// <summary>
/// audio_evidence_cache.AudioEvidenceCache for one job: every selected audio track decoded
/// once to 16 kHz mono PCM16 (the same FFmpeg arguments), kept in a temporary file, and read
/// back in bounded windows for boundary refinement, silence trimming and waveform edges.
/// The files go away with the object.
/// </summary>
public sealed class AudioEvidence : IDisposable
{
    public const int SampleRate = 16000;

    private readonly string _source;
    private readonly string _ffmpeg;
    private readonly string _folder;
    private readonly CancellationToken _cancel;
    private readonly Dictionary<int, (string Path, long Samples)> _entries = [];
    private readonly object _lock = new();
    private bool _disposed;

    public AudioEvidence(string source, IEnumerable<int> tracks, string ffmpeg, string? tempRoot = null, CancellationToken cancel = default)
    {
        _source = Path.GetFullPath(source);
        if (!File.Exists(_source))
        {
            throw new FileNotFoundException("素材不存在", _source);
        }
        Tracks = tracks.Distinct().Order().ToList();
        _ffmpeg = ffmpeg;
        _cancel = cancel;
        _folder = Path.Combine(tempRoot ?? Path.GetTempPath(), "smartcut-pcm-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_folder);
    }

    /// <summary>The selected tracks (0-based, sorted, once each), as _normalise_tracks keeps them.</summary>
    public IReadOnlyList<int> Tracks { get; }

    /// <summary>_decode_ffmpeg's arguments for one track.</summary>
    public static List<string> DecodeArguments(string source, int track, string output, int sampleRate = SampleRate) =>
    [
        "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-i", source,
        "-map", $"0:a:{track}", "-vn", "-ac", "1", "-ar", sampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "-c:a", "pcm_s16le", "-f", "s16le", output,
    ];

    /// <summary>prepare: decodes every selected track that is not decoded yet.</summary>
    public void Prepare()
    {
        foreach (int track in Tracks)
        {
            Entry(track);
        }
    }

    /// <summary>Samples in the decoded track.</summary>
    public long SampleCount(int track) => Entry(track).Samples;

    /// <summary>The decoded track's length: round(samples / 16000, 9), as the manifest records it.</summary>
    public double Duration(int track) => Py.Round(Entry(track).Samples / (double)SampleRate, 9);

    /// <summary>
    /// review_samples: the absolute window [start, end) clipped to the track, from sample
    /// floor(start·sr) to ceil(end·sr), as floats (PCM16 / 32768).
    /// </summary>
    public float[] ReviewSamples(int track, double start, double end)
    {
        var (path, samples) = Entry(track);
        start = Py.Max(0.0, start);
        end = Py.Min(Py.Round(samples / (double)SampleRate, 9), end);
        if (end <= start)
        {
            return [];
        }
        long first = Math.Max(0, (long)Math.Floor(start * SampleRate));
        long last = Math.Min(samples, (long)Math.Ceiling(end * SampleRate));
        if (last <= first)
        {
            return [];
        }
        int count = checked((int)(last - first));
        byte[] buffer = new byte[count * 2];
        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int got = RandomAccess.Read(handle, buffer.AsSpan(read), (first * 2) + read);
                if (got <= 0)
                {
                    break;
                }
                read += got;
            }
        }
        var result = new float[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(2 * i)) / 32768f;
        }
        return result;
    }

    /// <summary>
    /// activity_intervals: the energy detector on one window, its times moved back onto the
    /// source clock (window start plus local time, rounded to 1 ns).
    /// </summary>
    public List<ActivityInterval> ActivityIntervals(int track, double start, double end, string kind = "speech", BoundaryConfig? config = null)
    {
        double clippedStart = Py.Max(0.0, start);
        double clippedEnd = Py.Min(Duration(track), end);
        float[] samples = ReviewSamples(track, clippedStart, clippedEnd);
        if (samples.Length == 0)
        {
            return [];
        }
        return BoundaryRefiner.DetectActivityIntervals(samples, SampleRate, config, track.ToString(System.Globalization.CultureInfo.InvariantCulture), kind)
            .Select(row => row with { Start = Py.Round(clippedStart + row.Start, 9), End = Py.Round(clippedStart + row.End, 9) })
            .ToList();
    }

    private (string Path, long Samples) Entry(int track)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Tracks.Contains(track))
            {
                throw new KeyNotFoundException($"track {track} was not selected");
            }
            if (_entries.TryGetValue(track, out var entry))
            {
                return entry;
            }
            _cancel.ThrowIfCancellationRequested();
            string path = Path.Combine(_folder, $"track{track}.s16le");
            FfmpegRun run = Ffmpeg.Run(_ffmpeg, DecodeArguments(_source, track, path), cancel: _cancel);
            if (run.ExitCode != 0)
            {
                string message = Encoding.UTF8.GetString(run.Stderr);
                throw new MediaException($"audio track {track} decode failed: {(message.Length > 1200 ? message[^1200..] : message)}");
            }
            long size = File.Exists(path) ? new FileInfo(path).Length : 0;
            if (size <= 0 || size % 2 != 0)
            {
                throw new MediaException($"decoded PCM for track {track} is empty or truncated");
            }
            entry = (path, size / 2);
            _entries[track] = entry;
            return entry;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _entries.Clear();
        }
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
