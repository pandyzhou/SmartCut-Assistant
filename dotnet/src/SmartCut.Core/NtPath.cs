namespace SmartCut.Core;

/// <summary>
/// Windows paths the way Python's ntpath handles them (CPython 3.12). The original
/// code identifies files by <c>os.path.normcase(os.path.abspath(path))</c>, and that
/// text goes into hashes, so it has to come out the same here.
/// </summary>
public static class NtPath
{
    /// <summary>ntpath.splitroot: drive (C: or \\server\share), root separator, rest.</summary>
    public static (string Drive, string Root, string Tail) SplitRoot(string p)
    {
        const char sep = '\\';
        string normp = p.Replace('/', sep);
        if (normp.Length >= 1 && normp[0] == sep)
        {
            if (normp.Length >= 2 && normp[1] == sep)
            {
                // UNC drives, e.g. \\server\share or \\?\UNC\server\share;
                // device drives, e.g. \\.\device or \\?\device.
                int start = normp.Length >= 8 && normp[..8].ToUpperInvariant() == @"\\?\UNC\" ? 8 : 2;
                int index = start <= normp.Length ? normp.IndexOf(sep, start) : -1;
                if (index == -1)
                {
                    return (p, "", "");
                }
                int index2 = normp.IndexOf(sep, index + 1);
                if (index2 == -1)
                {
                    return (p, "", "");
                }
                return (p[..index2], p.Substring(index2, 1), p[(index2 + 1)..]);
            }
            return ("", p[..1], p[1..]); // rooted but no drive, e.g. \Windows
        }
        if (normp.Length >= 2 && normp[1] == ':')
        {
            if (normp.Length >= 3 && normp[2] == sep)
            {
                return (p[..2], p.Substring(2, 1), p[3..]); // e.g. X:\Windows
            }
            return (p[..2], "", p[2..]); // drive-relative, e.g. X:Windows
        }
        return ("", "", p);
    }

    /// <summary>ntpath.normpath: backslashes, no doubled separators, "." and ".." folded where possible.</summary>
    public static string NormPath(string path)
    {
        path = path.Replace('/', '\\');
        var (drive, root, tail) = SplitRoot(path);
        string prefix = drive + root;
        var comps = tail.Split('\\').ToList();
        int i = 0;
        while (i < comps.Count)
        {
            if (comps[i].Length == 0 || comps[i] == ".")
            {
                comps.RemoveAt(i);
            }
            else if (comps[i] == "..")
            {
                if (i > 0 && comps[i - 1] != "..")
                {
                    comps.RemoveRange(i - 1, 2);
                    i--;
                }
                else if (i == 0 && root.Length > 0)
                {
                    comps.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }
            else
            {
                i++;
            }
        }
        if (prefix.Length == 0 && comps.Count == 0)
        {
            comps.Add(".");
        }
        return prefix + string.Join('\\', comps);
    }

    /// <summary>
    /// ntpath.abspath: normpath, then made absolute by Windows (GetFullPathNameW).
    /// Relative paths are taken from <paramref name="cwd"/>, the current directory by default.
    /// </summary>
    public static string AbsPath(string path, string? cwd = null)
    {
        string normalized = NormPath(path);
        try
        {
            if (cwd is null || Path.IsPathFullyQualified(normalized))
            {
                return Path.GetFullPath(normalized);
            }
            return Path.GetFullPath(normalized, cwd);
        }
        catch (ArgumentException)
        {
            // Python falls back to joining with the current directory when Windows refuses the path.
            string baseDir = cwd ?? Environment.CurrentDirectory;
            return Path.IsPathFullyQualified(normalized) ? normalized : NormPath(baseDir + "\\" + normalized);
        }
    }

    /// <summary>ntpath.normcase: forward slashes to backslashes, lower case.</summary>
    public static string NormCase(string s) => s.Length == 0 ? s : s.Replace('/', '\\').ToLowerInvariant();

    /// <summary>
    /// <c>os.path.normcase(os.path.abspath(str(path or "")))</c>, the key the original code
    /// compares files and timelines by. An empty path means the current directory, as in Python.
    /// </summary>
    public static string NormCaseAbs(string? path, string? cwd = null) => NormCase(AbsPath(path ?? "", cwd));
}
