namespace SmartCut.Core;

/// <summary>Text the way Python's open(path, "w") writes it.</summary>
public static class TextFile
{
    /// <summary>Text mode turns every "\n" into the platform's line ending: "\r\n" on Windows.</summary>
    public static string PythonNewlines(string text) =>
        OperatingSystem.IsWindows() ? text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal) : text;
}
