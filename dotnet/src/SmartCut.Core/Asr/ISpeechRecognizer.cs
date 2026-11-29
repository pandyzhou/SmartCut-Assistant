namespace SmartCut.Core.Asr;

/// <summary>A speech recogniser for one whole track: levelled 16 kHz mono samples in, segments with source times out.</summary>
public interface ISpeechRecognizer
{
    /// <summary>Recorded in asr_profile.engine, e.g. "sherpa-onnx/sense-voice-int8-2024-07-17".</summary>
    string EngineName { get; }

    IReadOnlyList<AsrSegment> Transcribe(float[] samples, Dictionary<string, object?> asrProfile, Action<string> log, CancellationToken cancel);
}
