using System.Text;
using System.Text.Json;
using SmartCut.Core;

namespace SmartCut.Bridge;

/// <summary>A refusal with the message the panel shows (Python's ValueError in the bridge).</summary>
public sealed class BridgeInputException(string message) : Exception(message);

/// <summary>
/// The audio and strength choice shared by SmartCut and the Premiere panel, kept in
/// conf/settings.json (load_pr_audio_settings / save_pr_audio_settings in sync_server.py).
/// </summary>
public static class AudioSettings
{
    private static readonly object SaveLock = new();

    private static string SettingsPath(string home) => Path.Combine(home, "conf", "settings.json");

    /// <summary>The settings file as a Python dict, or an empty one when it is missing or unreadable.</summary>
    internal static Dictionary<string, object?> ReadSettings(string home)
    {
        try
        {
            string text = Encoding.UTF8.GetString(File.ReadAllBytes(SettingsPath(home)));
            using JsonDocument doc = JsonDocument.Parse(text);
            return PyObj.FromJson(doc.RootElement) as Dictionary<string, object?> ?? new Dictionary<string, object?>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Dictionary<string, object?>();
        }
    }

    /// <summary>_normalise_audio_tracks: "2,3"-style one-based tracks, sorted and unique, 1–64.</summary>
    public static string NormaliseTracks(object? value)
    {
        IEnumerable<object?> parts;
        if (value is IReadOnlyList<object?> list)
        {
            parts = list;
        }
        else
        {
            string text = (PyObj.Truthy(value) ? PyObj.Str(value) : "").Replace("，", ",").Replace("；", ",");
            parts = text.Replace(";", ",").Split(',');
        }
        var tracks = new List<long>();
        foreach (object? part in parts)
        {
            string token = Py.Strip(PyObj.Str(part));
            if (token.Length == 0)
            {
                continue;
            }
            if (!token.All(char.IsDigit) || !Py.TryParseInt(token, out long number))
            {
                throw new BridgeInputException("音轨只能填写正整数，例如 2,3");
            }
            if (number < 1 || number > 64)
            {
                throw new BridgeInputException("音轨编号必须在 1 到 64 之间");
            }
            if (!tracks.Contains(number))
            {
                tracks.Add(number);
            }
        }
        tracks.Sort();
        return string.Join(",", tracks);
    }

    /// <summary>load_pr_audio_settings.</summary>
    public static Dictionary<string, object?> Load(string home)
    {
        Dictionary<string, object?> data = ReadSettings(home);
        string tracks;
        try
        {
            object? raw = PyObj.Get(data, "autocut_tracks");
            tracks = NormaliseTracks(PyObj.Truthy(raw) ? raw : "");
        }
        catch (BridgeInputException)
        {
            tracks = "";
        }
        object? modeValue = PyObj.Get(data, "pr_output_audio_mode");
        string outputMode = (PyObj.Truthy(modeValue) ? PyObj.Str(modeValue) : "all").ToLowerInvariant();
        if (outputMode is not ("all" or "selected"))
        {
            outputMode = "all";
        }
        using JsonDocument settings = JsonDocument.Parse(PyJson.Dumps(data));
        double keepRatio = CutStrength.RatioFromSettings(settings.RootElement);
        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["tracks"] = tracks,
            ["track_numbers"] = tracks.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => (object?)long.Parse(t)).ToList(),
            ["output_mode"] = outputMode,
            ["cut_level"] = CutStrength.LevelForRatio(keepRatio),
            ["keep_ratio"] = keepRatio,
            ["keep_percent"] = (long)CutStrength.Percent(keepRatio),
        };
    }

    /// <summary>save_pr_audio_settings: validates the panel's choice, writes it without touching other settings, returns the new state.</summary>
    public static Dictionary<string, object?> Save(string home, object? payload)
    {
        if (payload is not Dictionary<string, object?> request)
        {
            throw new BridgeInputException("音轨设置格式无效");
        }
        object? tracksValue = PyObj.Get(request, "tracks");
        string tracks = NormaliseTracks(PyObj.Truthy(tracksValue) ? tracksValue : "");
        object? modeValue = PyObj.Get(request, "output_mode");
        string outputMode = (PyObj.Truthy(modeValue) ? PyObj.Str(modeValue) : "all").ToLowerInvariant();
        if (outputMode is not ("all" or "selected"))
        {
            throw new BridgeInputException("最终工程音轨模式无效");
        }
        if (outputMode == "selected" && tracks.Length == 0)
        {
            throw new BridgeInputException("只保留所选轨时，至少填写一条音轨");
        }

        string path = SettingsPath(home);
        lock (SaveLock)
        {
            Dictionary<string, object?> data = ReadSettings(home);
            double keepRatio;
            object? requestedValue = PyObj.Get(request, "keep_ratio");
            if (requestedValue is not null)
            {
                if (PyObj.Float(requestedValue) is not double requested)
                {
                    throw new BridgeInputException("剪辑保留比例必须是 15% 到 100%");
                }
                if (requested > 1.0)
                {
                    requested /= 100.0;
                }
                if (!(0.15 <= requested && requested <= 1.0))
                {
                    throw new BridgeInputException("剪辑保留比例必须是 15% 到 100%");
                }
                keepRatio = CutStrength.NormalizeRatio(requested);
            }
            else
            {
                object? level = PyObj.Get(request, "cut_level");
                if (!PyObj.Truthy(level))
                {
                    level = PyObj.Get(data, "cut_level");
                }
                string legacyLevel = (PyObj.Truthy(level) ? PyObj.Str(level) : "medium").ToLowerInvariant();
                using JsonDocument settings = JsonDocument.Parse(PyJson.Dumps(data));
                double fallback = CutStrength.RatioFromSettings(settings.RootElement);
                keepRatio = CutStrength.NormalizeRatio(
                    CutStrength.LegacyKeepRatio.TryGetValue(legacyLevel, out double legacy) ? legacy : (double?)null, fallback);
            }
            data["autocut_tracks"] = tracks;
            data["pr_output_audio_mode"] = outputMode;
            data["cut_level"] = CutStrength.LevelForRatio(keepRatio);
            data["keep_ratio"] = keepRatio;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = $"{path}.tmp.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}";
            try
            {
                // Python writes it in text mode, so on Windows every line ends in CRLF.
                File.WriteAllText(temp, (PyJson.DumpsIndented(data) + "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                }
            }
        }
        return Load(home);
    }
}
