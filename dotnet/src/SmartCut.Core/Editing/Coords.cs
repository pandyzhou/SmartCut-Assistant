namespace SmartCut.Core.Editing;

/// <summary>
/// The single source of thresholds and verdicts (coords.py): every limit the cut, seam and
/// delivery checks use, the three-band grade (ok / edge / over), and the data-driven seam
/// matrix of conf/coords_matrix.json.
/// </summary>
public static class Coords
{
    public const string SpecVersion = "2026-11-24.1";

    // Three axes (E03 / E05 / E04).
    public const double EnergyOkDb = 5.0;
    public const double ToneOkHz = 500.0;
    public const double ShapeOkDb = 5.0;
    public const double EdgeFactor = 2.0;
    public const double JumpP90Db = 10.7;
    public const double JumpPercentile = 90.0;

    // Cut-point search.
    public const long LongchainTries = 6;
    public const double SearchSpan = 3.5;
    public const double SearchRatio = 0.35;
    public const double SearchSpanMax = 10.0;
    public static readonly IReadOnlyList<double> Distances = [0.5, 1.0, 2.0, 3.0, 5.0, 10.0, 20.0, 40.0];

    // Time and energy.
    public const long EnvWindowMs = 20;
    public const double SilenceDb = -45.0;
    public const double ValleyDb = -42.0;
    public const long HollowGapMs = 500;
    public const long GapTargetMs = 250;
    public const long BreathMinMs = 100;
    public const long BreathMaxMs = 300;
    public const long TailHardMs = 20;
    public const double TailChopDb = 20.0;
    public const double TailDropRatio = 0.8;

    // Qualitative energy bands for the model.
    public const double EnergyVeryStrongDb = -12.0;
    public const double EnergyStrongDb = -20.0;
    public const double EnergyUpperMidDb = -28.0;
    public const double EnergyMidDb = -35.0;
    public const double EnergyWeakDb = -45.0;
    public const double SuddenSegmentS = 0.08;
    public const double EnergyFpsDefault = 5.0;
    public const long EnergyPointsMax = 600;
    public const long TailNaturalMs = 80;
    public const double CliffDb20Ms = 15.0;
    public const long HedgePadMs = 280;

    // Cut standards.
    public const long CutPadMs = 150;
    public const double CutWordSlackS = 0.10;
    public const double CutPauseMinS = 0.22;
    public const double CutPauseSearchS = 3.0;

    /// <summary>The share of dialogue each legacy level keeps, as a range.</summary>
    public static readonly IReadOnlyDictionary<string, (double Low, double High)> LevelKeepRange = new Dictionary<string, (double Low, double High)>
    {
        ["light"] = (0.85, 1.00),
        ["medium"] = (0.70, 0.85),
        ["heavy"] = (0.35, 0.55),
    };

    // Frequency bands.
    public static readonly (double Low, double High) BandVoiceHz = (300.0, 3000.0);
    public static readonly (double Low, double High) BandLowHz = (80.0, 300.0);
    public const double BandHighHz = 3000.0;
    public const double VoiceGate = 0.6;

    // Text axis.
    public const double TextSentenceGapS = 0.45;
    public const double TextClauseGapS = 0.22;
    public const long TextMaxChars = 160;
    public const long TextConceptMin = 2;
    public const long TextConceptCore = 5;

    // Picture.
    public const double PictureBrightGap = 60.0;
    public const double PictureHistCorr = 0.55;
    public const double PictureEdgeGap = 0.060;
    public const double PictureMotion = 0.180;

    /// <summary>coords.thresholds(): every numeric limit by its Python name, sorted.</summary>
    public static SortedDictionary<string, object> Thresholds() => new(StringComparer.Ordinal)
    {
        ["BAND_HIGH_HZ"] = BandHighHz,
        ["BREATH_MAX_MS"] = BreathMaxMs,
        ["BREATH_MIN_MS"] = BreathMinMs,
        ["CLIFF_DB_20MS"] = CliffDb20Ms,
        ["CUT_PAD_MS"] = CutPadMs,
        ["CUT_PAUSE_MIN_S"] = CutPauseMinS,
        ["CUT_PAUSE_SEARCH_S"] = CutPauseSearchS,
        ["CUT_WORD_SLACK_S"] = CutWordSlackS,
        ["EDGE_FACTOR"] = EdgeFactor,
        ["ENERGY_FPS_DEFAULT"] = EnergyFpsDefault,
        ["ENERGY_MID_DB"] = EnergyMidDb,
        ["ENERGY_OK_DB"] = EnergyOkDb,
        ["ENERGY_POINTS_MAX"] = EnergyPointsMax,
        ["ENERGY_STRONG_DB"] = EnergyStrongDb,
        ["ENERGY_UPPER_MID_DB"] = EnergyUpperMidDb,
        ["ENERGY_VERY_STRONG_DB"] = EnergyVeryStrongDb,
        ["ENERGY_WEAK_DB"] = EnergyWeakDb,
        ["ENV_WINDOW_MS"] = EnvWindowMs,
        ["GAP_TARGET_MS"] = GapTargetMs,
        ["HEDGE_PAD_MS"] = HedgePadMs,
        ["HOLLOW_GAP_MS"] = HollowGapMs,
        ["JUMP_P90_DB"] = JumpP90Db,
        ["JUMP_PERCENTILE"] = JumpPercentile,
        ["LONGCHAIN_TRIES"] = LongchainTries,
        ["PICTURE_BRIGHT_GAP"] = PictureBrightGap,
        ["PICTURE_EDGE_GAP"] = PictureEdgeGap,
        ["PICTURE_HIST_CORR"] = PictureHistCorr,
        ["PICTURE_MOTION"] = PictureMotion,
        ["SEARCH_RATIO"] = SearchRatio,
        ["SEARCH_SPAN"] = SearchSpan,
        ["SEARCH_SPAN_MAX"] = SearchSpanMax,
        ["SHAPE_OK_DB"] = ShapeOkDb,
        ["SILENCE_DB"] = SilenceDb,
        ["SUDDEN_SEGMENT_S"] = SuddenSegmentS,
        ["TAIL_CHOP_DB"] = TailChopDb,
        ["TAIL_DROP_RATIO"] = TailDropRatio,
        ["TAIL_HARD_MS"] = TailHardMs,
        ["TAIL_NATURAL_MS"] = TailNaturalMs,
        ["TEXT_CLAUSE_GAP_S"] = TextClauseGapS,
        ["TEXT_CONCEPT_CORE"] = TextConceptCore,
        ["TEXT_CONCEPT_MIN"] = TextConceptMin,
        ["TEXT_MAX_CHARS"] = TextMaxChars,
        ["TEXT_SENTENCE_GAP_S"] = TextSentenceGapS,
        ["TONE_OK_HZ"] = ToneOkHz,
        ["VALLEY_DB"] = ValleyDb,
        ["VOICE_GATE"] = VoiceGate,
    };

    /// <summary>
    /// grade: "ok" within the centre tolerance, "edge" up to <paramref name="edgeFactor"/> times
    /// it (usable but reported), "over" beyond. A value that isn't a number is "over".
    /// </summary>
    public static string Grade(object? value, double center, double? edgeFactor = null)
    {
        if (PyObj.Float(value) is not double number)
        {
            return "over";
        }
        double v = Math.Abs(number);
        double factor = edgeFactor ?? EdgeFactor;
        if (v <= center)
        {
            return "ok";
        }
        return v <= center * factor ? "edge" : "over";
    }

    public static string EnergyGrade(object? gapDb) => Grade(gapDb, EnergyOkDb);

    public static string ToneGrade(object? gapHz) => Grade(gapHz, ToneOkHz);

    public static string ShapeGrade(object? rmsDb) => Grade(rmsDb, ShapeOkDb);

    /// <summary>jump_grade: against the clip's own P90 jump, the default when none (or 0) is given.</summary>
    public static string JumpGrade(object? jumpDb, double? p90 = null) =>
        Grade(jumpDb, p90 is double p && p != 0 ? p : JumpP90Db);

    /// <summary>combine: any "over" makes over, any "edge" makes edge; empty grades are ignored.</summary>
    public static string Combine(params string?[] grades)
    {
        var present = grades.Where(g => !string.IsNullOrEmpty(g)).ToList();
        if (present.Contains("over"))
        {
            return "over";
        }
        return present.Contains("edge") ? "edge" : "ok";
    }

    /// <summary>grade_seam: a seam with a silent side is never a technical fault; otherwise the three axes combined.</summary>
    public static (string Grade, string Note) GradeSeam(object? energyDb, object? toneHz, object? shapeDb, bool leftSilent = false, bool rightSilent = false)
    {
        if (leftSilent && rightSilent)
        {
            return ("ok", "pause_to_pause");
        }
        if (leftSilent || rightSilent)
        {
            return ("ok", "pause_edge");
        }
        return (Combine(EnergyGrade(energyDb), ToneGrade(toneHz), ShapeGrade(shapeDb)), "切在语音里");
    }

    public static string Label(string? grade) => grade switch
    {
        "ok" => "合格",
        "edge" => "边缘",
        "over" => "超限",
        _ => "未知",
    };

    public static double ScoreOf(string? grade) => grade switch
    {
        "ok" => 1.0,
        "edge" => 0.7,
        "over" => 0.0,
        _ => 0.5,
    };

    private static readonly Dictionary<string, int> SeverityRank = new() { ["P0"] = 3, ["P1"] = 2, ["P2"] = 1, ["none"] = 0 };

    private static readonly Dictionary<string, string> CompareNames = new()
    {
        ["energy_gap_db"] = "d_energy",
        ["tone_gap_hz"] = "d_centroid",
        ["shape_rms_db"] = "d_shape",
        ["tail_decay_ms"] = "tail_decay_ms",
        ["gap_ms"] = "gap_ms",
        ["silence_db"] = "silence_db",
        ["high_ratio_gap"] = "hf_gap",
        ["low_band_gap_db"] = "low_band_gap",
        ["cliff_db_20ms"] = "cliff_db",
        ["pitch_jump_semitones"] = "pitch_jump",
    };

    /// <summary>
    /// judge: the most severe matrix row whose requirements are all in the seam state and
    /// whose conditions all hold. Rows missing a key are skipped — better no verdict than a
    /// guess. Returns Python's dict: row, verdict, severity, action, spec, passed, matched, compares.
    /// </summary>
    public static Dictionary<string, object?> Judge(Dictionary<string, object?> state, IReadOnlyList<object?> rows)
    {
        Dictionary<string, object?>? best = null;
        int bestRank = -1;
        var matched = new List<object?>();
        foreach (object? item in rows)
        {
            if (item is not Dictionary<string, object?> row)
            {
                continue;
            }
            object? requires = PyObj.Get(row, "requires");
            if (!PyObj.Truthy(requires))
            {
                continue;
            }
            if (PyObj.Items(requires).Any(key => key is not string name || !state.ContainsKey(name)))
            {
                continue;
            }
            if (!RowMatches(row, state))
            {
                continue;
            }
            matched.Add(PyObj.Get(row, "id"));
            object? severityValue = PyObj.Get(row, "severity");
            string severityName = PyObj.Truthy(severityValue) ? PyObj.Str(severityValue) : "none";
            int rank = SeverityRank.TryGetValue(severityName, out int r) ? r : 0;
            if (best is null || rank > bestRank)
            {
                best = row;
                bestRank = rank;
            }
        }
        if (best is null)
        {
            return new Dictionary<string, object?>
            {
                ["row"] = null,
                ["verdict"] = null,
                ["severity"] = null,
                ["action"] = null,
                ["spec"] = null,
                ["passed"] = null,
                ["matched"] = matched,
                ["compares"] = new List<object?>(),
            };
        }
        object? severityRaw = PyObj.Get(best, "severity");
        string severity = PyObj.Truthy(severityRaw) ? PyObj.Str(severityRaw) : "none";
        return new Dictionary<string, object?>
        {
            ["row"] = PyObj.Get(best, "id"),
            ["verdict"] = PyObj.Get(best, "verdict"),
            ["severity"] = severity,
            ["action"] = PyObj.Get(best, "action"),
            ["spec"] = PyObj.Get(best, "spec"),
            ["passed"] = severity is "none" or "P2",
            ["matched"] = matched,
            ["compares"] = Compares(best, state),
        };
    }

    private static IReadOnlyList<object?> Conditions(Dictionary<string, object?> row)
    {
        object? when = PyObj.Get(row, "when");
        return PyObj.Truthy(when) ? PyObj.Items(when) : Array.Empty<object?>();
    }

    private static bool RowMatches(Dictionary<string, object?> row, Dictionary<string, object?> state)
    {
        foreach (object? item in Conditions(row))
        {
            if (item is not Dictionary<string, object?> cond)
            {
                return false;
            }
            string axis = ConditionText(cond, "axis");
            if (!state.TryGetValue(axis, out object? actual))
            {
                return false;
            }
            bool? result = Compare(actual, ConditionText(cond, "op"), PyObj.Get(cond, "value"));
            if (result != true)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>str(cond.get(key) or "").</summary>
    private static string ConditionText(Dictionary<string, object?> cond, string key)
    {
        object? value = PyObj.Get(cond, key);
        return PyObj.Truthy(value) ? PyObj.Str(value) : "";
    }

    private static List<object?> Compares(Dictionary<string, object?> row, Dictionary<string, object?> state)
    {
        var output = new List<object?>();
        foreach (object? item in Conditions(row))
        {
            if (item is not Dictionary<string, object?> cond)
            {
                continue;
            }
            string axis = ConditionText(cond, "axis");
            object? actual = PyObj.Get(state, axis);
            bool ok = Compare(actual, ConditionText(cond, "op"), PyObj.Get(cond, "value")) == true;
            output.Add(new List<object?> { CompareNames.GetValueOrDefault(axis, axis), actual, PyObj.Get(cond, "op"), PyObj.Get(cond, "value"), ok });
        }
        var limits = new Dictionary<string, double> { ["energy_gap_db"] = EnergyOkDb, ["tone_gap_hz"] = ToneOkHz, ["shape_rms_db"] = ShapeOkDb };
        object? explain = PyObj.Get(row, "explain");
        foreach (object? name in PyObj.Truthy(explain) ? PyObj.Items(explain) : Array.Empty<object?>())
        {
            if (name is not string axis || !state.TryGetValue(axis, out object? value))
            {
                continue;
            }
            bool hasLimit = limits.TryGetValue(axis, out double limit);
            bool ok = hasLimit && PyObj.Float(value) is double v && Math.Abs(v) <= limit;
            output.Add(new List<object?> { CompareNames.GetValueOrDefault(axis, axis), value, "<=", hasLimit ? (object?)limit : null, ok });
        }
        return output;
    }

    /// <summary>A Python comparison of two JSON-like values; null where Python raises TypeError (or the operator is unknown).</summary>
    internal static bool? Compare(object? left, string op, object? right)
    {
        if (op is "==" or "!=")
        {
            bool equal = PyEquals(left, right);
            return op == "==" ? equal : !equal;
        }
        int? order = PyOrder(left, right);
        if (order is not int o)
        {
            return null;
        }
        return op switch
        {
            ">" => o > 0,
            ">=" => o >= 0,
            "<" => o < 0,
            "<=" => o <= 0,
            _ => null,
        };
    }

    private static double? Number(object? value) => value switch
    {
        bool b => b ? 1.0 : 0.0,
        long l => l,
        int i => i,
        double d => d,
        _ => null,
    };

    private static bool PyEquals(object? left, object? right)
    {
        if (Number(left) is double a && Number(right) is double b)
        {
            return a == b;
        }
        if (left is string s && right is string t)
        {
            return s == t;
        }
        return left is null && right is null;
    }

    /// <summary>Sign of left − right for values Python can order (numbers with numbers, str with str); null otherwise.</summary>
    private static int? PyOrder(object? left, object? right)
    {
        if (Number(left) is double a && Number(right) is double b)
        {
            // Every ordering involving NaN is false in Python; no order satisfies none of the operators,
            // so it is reported like a refused comparison, which every caller treats as false.
            if (double.IsNaN(a) || double.IsNaN(b))
            {
                return null;
            }
            return a.CompareTo(b);
        }
        if (left is string s && right is string t)
        {
            return Math.Sign(PyText.Compare(s, t));
        }
        return null;
    }
}
