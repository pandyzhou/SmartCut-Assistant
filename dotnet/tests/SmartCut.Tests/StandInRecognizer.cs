using SmartCut.Core.Analysis;
using SmartCut.Core.Asr;

namespace SmartCut.Tests;

/// <summary>
/// Hears one sentence per talking stretch (optionally only the stretches <paramref name="hears"/>
/// accepts by start time), one "word" per character, evenly timed.
/// </summary>
internal sealed class StandInRecognizer(Func<double, bool>? hears = null) : ISpeechRecognizer
{
    public string EngineName => "test-stand-in";

    public IReadOnlyList<AsrSegment> Transcribe(float[] samples, Dictionary<string, object?> asrProfile, Action<string> log, CancellationToken cancel)
    {
        (float[] rms, double hop) = AudioAnalysis.Energy(samples);
        var segments = new List<AsrSegment>();
        int n = 0;
        foreach ((double start, double end) in AudioAnalysis.SpeechRuns(rms, hop))
        {
            if (hears is not null && !hears(start))
            {
                continue;
            }
            string text = n++ % 3 == 0 ? "子凤说的硅盐定" : "我们先做好机器";
            double each = (end - start) / text.Length;
            var words = text.Select((c, i) => new AsrWord(start + (i * each), start + ((i + 1) * each), c.ToString(), 0.9)).ToList();
            segments.Add(new AsrSegment(start, end, text, words, -0.2, 0.01));
        }
        return segments;
    }
}
