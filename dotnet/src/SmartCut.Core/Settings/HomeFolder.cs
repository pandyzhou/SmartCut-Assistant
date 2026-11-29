namespace SmartCut.Core.Settings;

/// <summary>Where SmartCut lives: the folder holding conf\, models\, bin\ and 工作目录\.</summary>
public static class HomeFolder
{
    /// <summary>
    /// SMARTCUT_HOME when set; else the program's folder or one of its parents (up to three
    /// levels: the exe may sit in bin\ or bin\smartcut\) that has a conf folder; else the
    /// program's folder.
    /// </summary>
    public static string Find(string? programFolder = null)
    {
        if (Environment.GetEnvironmentVariable("SMARTCUT_HOME") is { } forced && forced.Trim().Length > 0)
        {
            return Path.GetFullPath(forced.Trim());
        }
        string start = Path.GetFullPath(programFolder ?? AppContext.BaseDirectory);
        string? folder = start;
        for (int level = 0; level <= 3 && folder is not null; level++)
        {
            if (Directory.Exists(Path.Combine(folder, "conf")))
            {
                return folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            folder = Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        return start.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
