using System.Text.Json;

namespace SmartCut.Core;

/// <summary>
/// How much of the content to keep (cut_strength.py). Users pick a percentage; the old
/// light/medium/heavy level is derived from it for code that still expects one.
/// </summary>
public static class CutStrength
{
    public const int MinKeepPercent = 15;
    public const int MaxKeepPercent = 100;
    public const int DefaultKeepPercent = 75;

    /// <summary>The ratio each legacy level stood for.</summary>
    public static readonly IReadOnlyDictionary<string, double> LegacyKeepRatio = new Dictionary<string, double>
    {
        ["light"] = 0.90,
        ["medium"] = 0.75,
        ["heavy"] = 0.45,
    };

    /// <summary>
    /// A ratio clamped to 0.15–1.00; 45 and 0.45 both mean 45 %. <paramref name="value"/> is
    /// what Python's float() made of the setting, null where it raised; then the fallback
    /// (default 0.75) is used.
    /// </summary>
    public static double NormalizeRatio(double? value, double? fallback = null)
    {
        double number = value ?? fallback ?? DefaultKeepPercent / 100.0;
        if (number > 1.0)
        {
            number /= 100.0;
        }
        return Py.Max(MinKeepPercent / 100.0, Py.Min(MaxKeepPercent / 100.0, number));
    }

    /// <summary>
    /// The ratio a settings object asks for: its keep_ratio when present, else the ratio of
    /// its legacy cut_level. Anything but an object counts as empty settings.
    /// </summary>
    public static double RatioFromSettings(JsonElement settings, double? fallback = null)
    {
        if (settings.ValueKind != JsonValueKind.Object)
        {
            return NormalizeRatio(null, fallback);
        }
        if (settings.TryGetProperty("keep_ratio", out JsonElement keep) && keep.ValueKind != JsonValueKind.Null)
        {
            return NormalizeRatio(PyJson.ToFloat(keep), fallback);
        }
        string level = settings.TryGetProperty("cut_level", out JsonElement cutLevel) && PyJson.Truthy(cutLevel)
            ? PyJson.ToStr(cutLevel).ToLowerInvariant()
            : "";
        return NormalizeRatio(LegacyKeepRatio.TryGetValue(level, out double ratio) ? ratio : (double?)null, fallback);
    }

    /// <summary>The ratio as a whole percentage, halves rounded to even.</summary>
    public static int Percent(double? value, double? fallback = null) =>
        (int)Math.Round(NormalizeRatio(value, fallback) * 100.0, MidpointRounding.ToEven);

    /// <summary>The legacy level for code that still expects light/medium/heavy.</summary>
    public static string LevelForRatio(double? value)
    {
        int keep = Percent(value);
        if (keep >= 85)
        {
            return "light";
        }
        return keep >= 60 ? "medium" : "heavy";
    }

    /// <summary>
    /// The shortest stretch without dialogue that is cut at this percentage, whatever the
    /// game audio does meanwhile: tighter cuts remove shorter gaps.
    /// </summary>
    public static double NoDialogueGapSeconds(double? value)
    {
        int keep = Percent(value);
        if (keep <= 40)
        {
            return 1.8;
        }
        if (keep <= 59)
        {
            return 2.5;
        }
        return keep <= 84 ? 4.0 : 6.0;
    }

    /// <summary>How the strength is shown to users.</summary>
    public static string Describe(double? value) => $"保留 {Percent(value)}% 内容";
}
