namespace SmartCut.Core.Editing;

/// <summary>Limits of the boundary refinement (boundary_refiner.BoundaryConfig), in seconds unless named otherwise.</summary>
public sealed record BoundaryConfig(
    double SearchLead = 0.75,
    double SearchTrail = 0.90,
    double WordGuardBefore = 0.09,
    double WordGuardAfter = 0.12,
    double NormalPreroll = 0.08,
    double NormalPostroll = 0.12,
    double LowConfidencePreroll = 0.22,
    double LowConfidencePostroll = 0.30,
    double LowConfidenceThreshold = 0.68,
    double PrimaryJoinGap = 0.18,
    double SecondaryJoinGap = 0.28,
    double SecondaryMaxSeconds = 1.20,
    double SecondaryEdgeLimit = 0.45,
    double SecondaryWindowCoverage = 0.70,
    double VisualSnapLimit = 0.65,
    double VisualMinConfidence = 0.45,
    double MergeGap = 0.0,
    double ActivityFrameMs = 20.0,
    double ActivityHopMs = 10.0,
    double ActivityMarginDb = 8.0,
    double ActivityMinSeconds = 0.04,
    double ActivityJoinSeconds = 0.12)
{
    public static readonly BoundaryConfig Default = new();

    /// <summary>dataclasses.asdict of the Python config.</summary>
    public Dictionary<string, object?> ToPython() => new()
    {
        ["search_lead"] = SearchLead,
        ["search_trail"] = SearchTrail,
        ["word_guard_before"] = WordGuardBefore,
        ["word_guard_after"] = WordGuardAfter,
        ["normal_preroll"] = NormalPreroll,
        ["normal_postroll"] = NormalPostroll,
        ["low_confidence_preroll"] = LowConfidencePreroll,
        ["low_confidence_postroll"] = LowConfidencePostroll,
        ["low_confidence_threshold"] = LowConfidenceThreshold,
        ["primary_join_gap"] = PrimaryJoinGap,
        ["secondary_join_gap"] = SecondaryJoinGap,
        ["secondary_max_seconds"] = SecondaryMaxSeconds,
        ["secondary_edge_limit"] = SecondaryEdgeLimit,
        ["secondary_window_coverage"] = SecondaryWindowCoverage,
        ["visual_snap_limit"] = VisualSnapLimit,
        ["visual_min_confidence"] = VisualMinConfidence,
        ["merge_gap"] = MergeGap,
        ["activity_frame_ms"] = ActivityFrameMs,
        ["activity_hop_ms"] = ActivityHopMs,
        ["activity_margin_db"] = ActivityMarginDb,
        ["activity_min_seconds"] = ActivityMinSeconds,
        ["activity_join_seconds"] = ActivityJoinSeconds,
    };
}

/// <summary>Limits of the final local waveform-edge pass (boundary_refiner.WaveformEdgeConfig).</summary>
public sealed record WaveformEdgeConfig(
    double SearchSeconds = 0.80,
    double PrerollSeconds = 0.040,
    double PostrollSeconds = 0.070,
    double WordGuardSeconds = 0.005,
    double MinimumSpanSeconds = 0.20);

/// <summary>
/// An activity interval handed in (from a VAD or the energy detector). Null fields take
/// the defaults of where it is used: confidence 1.0, the caller's track and kind, source "provided".
/// </summary>
public sealed record ActivityInput(
    double Start,
    double End,
    double? Confidence = null,
    string? Track = null,
    string? Kind = null,
    string? Source = null);

/// <summary>A normalised activity interval: seconds, confidence 0..1, the track and kind it belongs to, and where it came from.</summary>
public sealed record ActivityInterval(double Start, double End, double Confidence, string Track, string Kind, string Source)
{
    public Dictionary<string, object?> ToPython() => new()
    {
        ["start"] = Start,
        ["end"] = End,
        ["confidence"] = Confidence,
        ["track"] = Track,
        ["kind"] = Kind,
        ["source"] = Source,
    };
}

/// <summary>
/// Secondary-track activity: one flat list, or rows per track (each track normalised on
/// its own, tracks in name order, as Python does for a mapping).
/// </summary>
public sealed class SecondaryActivity
{
    private SecondaryActivity(IReadOnlyList<ActivityInput>? rows, IReadOnlyDictionary<string, IReadOnlyList<ActivityInput>>? byTrack)
    {
        Rows = rows;
        ByTrack = byTrack;
    }

    public IReadOnlyList<ActivityInput>? Rows { get; }

    public IReadOnlyDictionary<string, IReadOnlyList<ActivityInput>>? ByTrack { get; }

    public static SecondaryActivity FromRows(IEnumerable<ActivityInput> rows) => new(rows.ToList(), null);

    public static SecondaryActivity FromTracks(IReadOnlyDictionary<string, IReadOnlyList<ActivityInput>> byTrack) => new(null, byTrack);
}

/// <summary>A transcript word for boundary work. Null confidence and track take the defaults of where it is used.</summary>
public sealed record BoundaryWord(
    double Start,
    double End,
    string Text = "",
    double? Confidence = null,
    string? Track = null,
    bool Required = true);

/// <summary>A word inside a semantic span that the refined cut must keep whole.</summary>
public sealed record RequiredWord(double Start, double End, string Text, double Confidence, string Track)
{
    public Dictionary<string, object?> ToPython() => new()
    {
        ["start"] = Start,
        ["end"] = End,
        ["text"] = Text,
        ["confidence"] = Confidence,
        ["track"] = Track,
    };
}

/// <summary>A picture boundary handed in; a null Time is ignored, null confidence means 1.0, null kind "visual_boundary".</summary>
public sealed record VisualInput(double? Time, double? Confidence = null, string? Kind = null);

/// <summary>A picture boundary a cut may snap to.</summary>
public sealed record VisualBoundary(double Time, double Confidence, string Kind)
{
    public Dictionary<string, object?> ToPython() => new()
    {
        ["time"] = Time,
        ["confidence"] = Confidence,
        ["kind"] = Kind,
    };
}

/// <summary>A span the editor chose to keep; its confidence (0.75 when null) weighs into how much margin it gets.</summary>
public sealed record SemanticSpan(double Start, double End, double? Confidence = null);

/// <summary>One refined span (schema boundary_refinement_v1), with the evidence that decided it.</summary>
public sealed record BoundaryRefinement(
    IReadOnlyList<int> SourceSpanIndices,
    Interval SemanticSpan,
    Interval SearchWindow,
    Interval ImmutableSemanticCore,
    Interval SpeechProtectionInterval,
    Interval FinalInterval,
    double Confidence,
    bool LowConfidence,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<RequiredWord> RequiredWords,
    IReadOnlyList<ActivityInterval> PrimaryActivity,
    IReadOnlyList<ActivityInterval> SecondaryActivity,
    IReadOnlyList<VisualBoundary> VisualBoundaries,
    double Fps,
    string? TaskSeed,
    BoundaryConfig Config)
{
    public const string Schema = "boundary_refinement_v1";

    public Dictionary<string, object?> ToPython() => new()
    {
        ["schema"] = Schema,
        ["source_span_indices"] = SourceSpanIndices.Select(i => (object?)i).ToList(),
        ["semantic_span"] = Pair(SemanticSpan),
        ["search_window"] = Pair(SearchWindow),
        ["immutable_semantic_core"] = Pair(ImmutableSemanticCore),
        ["speech_protection_interval"] = Pair(SpeechProtectionInterval),
        ["final_interval"] = Pair(FinalInterval),
        ["confidence"] = Confidence,
        ["low_confidence"] = LowConfidence,
        ["reasons"] = Reasons.Select(r => (object?)r).ToList(),
        ["evidence"] = new Dictionary<string, object?>
        {
            ["required_words"] = RequiredWords.Select(w => (object?)w.ToPython()).ToList(),
            ["primary_activity"] = PrimaryActivity.Select(a => (object?)a.ToPython()).ToList(),
            ["secondary_activity"] = SecondaryActivity.Select(a => (object?)a.ToPython()).ToList(),
            ["visual_boundaries"] = VisualBoundaries.Select(v => (object?)v.ToPython()).ToList(),
        },
        ["fps"] = Fps,
        ["task_seed"] = TaskSeed,
        ["config"] = Config.ToPython(),
    };

    private static List<object?> Pair(Interval interval) => new() { interval.Start, interval.End };
}

/// <summary>A cut the waveform-edge pass moved, with the activity edges it used.</summary>
public sealed record SnapChange(int SpanIndex, Interval Before, Interval After, ActivityInterval? StartActivity, ActivityInterval? EndActivity)
{
    public const string Source = "local_waveform_energy";

    public Dictionary<string, object?> ToPython() => new()
    {
        ["span_index"] = SpanIndex,
        ["before"] = new List<object?> { Before.Start, Before.End },
        ["after"] = new List<object?> { After.Start, After.End },
        ["start_activity"] = StartActivity?.ToPython(),
        ["end_activity"] = EndActivity?.ToPython(),
        ["source"] = Source,
    };
}
