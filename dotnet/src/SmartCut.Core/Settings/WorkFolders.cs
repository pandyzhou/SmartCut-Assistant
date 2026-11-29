namespace SmartCut.Core.Settings;

/// <summary>index.work_root: where indexes and exports go by default.</summary>
public static class WorkFolders
{
    /// <summary>
    /// SC_WORK when set, else 工作目录 under SmartCut's home ("everything stays where it was
    /// installed"), else %LOCALAPPDATA%\素材卡片 when the home is read-only (Program Files):
    /// the first folder that can be created and written to. The home itself as a last resort.
    /// </summary>
    public static string Root(string home)
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("SC_WORK") is { } forced && forced.Trim().Length > 0)
        {
            candidates.Add(forced.Trim());
        }
        candidates.Add(Path.Combine(home, "工作目录"));
        string local = Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } appData
            ? appData
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        candidates.Add(Path.Combine(local, "素材卡片"));
        foreach (string candidate in candidates)
        {
            if (Writable(candidate))
            {
                return candidate;
            }
        }
        return home;
    }

    private static bool Writable(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            string probe = Path.Combine(folder, ".writable");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
