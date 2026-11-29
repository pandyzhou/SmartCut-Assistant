using System.Diagnostics;

namespace SmartCut.Media;

/// <summary>What one ffmpeg run left behind.</summary>
public sealed record FfmpegRun(int ExitCode, byte[] Stdout, byte[] Stderr);

/// <summary>An ffmpeg run that failed in a way the caller should report (index.py's RuntimeError).</summary>
public sealed class MediaException(string message) : Exception(message);

/// <summary>Finding ffmpeg.exe and running it without a console window (index.find_ffmpeg, index._run).</summary>
public static class Ffmpeg
{
    public const string MissingMessage = "找不到 ffmpeg：请把 bin\\ffmpeg.exe 放进程序目录。";

    private static readonly TimeSpan NoLimit = Timeout.InfiniteTimeSpan;

    /// <summary>
    /// index.find_ffmpeg for the C# app: SMARTCUT_FFMPEG when it names a file, then bin\ffmpeg.exe
    /// under SmartCut's home (the given folder, then SMARTCUT_HOME), then next to smartcut.exe
    /// (smartcut.exe may sit in bin\, in bin\smartcut\ or in the home folder), then PATH.
    /// </summary>
    public static string Find(string? home = null)
    {
        foreach (string candidate in Candidates(home))
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }
        return FindOnPath() ?? throw new FileNotFoundException(MissingMessage);
    }

    internal static IEnumerable<string> Candidates(string? home)
    {
        if (Environment.GetEnvironmentVariable("SMARTCUT_FFMPEG") is { Length: > 0 } forced)
        {
            yield return forced;
        }
        foreach (string? root in new[] { home, Environment.GetEnvironmentVariable("SMARTCUT_HOME") })
        {
            if (!string.IsNullOrWhiteSpace(root))
            {
                yield return Path.Combine(root, "bin", ExeName);
            }
        }
        string exeDir = AppContext.BaseDirectory;
        yield return Path.Combine(exeDir, ExeName);
        yield return Path.Combine(exeDir, "..", ExeName);
        yield return Path.Combine(exeDir, "bin", ExeName);
    }

    private static string ExeName => OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    private static string? FindOnPath()
    {
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (dir.Length == 0)
            {
                continue;
            }
            try
            {
                string candidate = Path.Combine(dir.Trim('"'), ExeName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }

    /// <summary>
    /// Runs ffmpeg with the arguments exactly as given, no console window and no input
    /// (stdin is closed at once), collecting stdout and stderr. A run that outlives
    /// <paramref name="timeout"/> is killed and reported as a TimeoutException, as
    /// subprocess.run(timeout=...) does.
    /// </summary>
    public static FfmpegRun Run(string exe, IEnumerable<string> arguments, TimeSpan? timeout = null, CancellationToken cancel = default)
    {
        using var stdout = new MemoryStream();
        int exitCode = RunInto(exe, arguments, stdout, out byte[] stderr, timeout, cancel);
        return new FfmpegRun(exitCode, stdout.ToArray(), stderr);
    }

    /// <summary>Like <see cref="Run"/>, but copies stdout into <paramref name="output"/> while ffmpeg runs.</summary>
    public static int RunInto(string exe, IEnumerable<string> arguments, Stream output, out byte[] stderr,
        TimeSpan? timeout = null, CancellationToken cancel = default)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        using var process = new Process { StartInfo = info };
        process.Start();
        process.StandardInput.Close();
        using var errors = new MemoryStream();
        Task copyOut = process.StandardOutput.BaseStream.CopyToAsync(output, cancel);
        Task copyErr = process.StandardError.BaseStream.CopyToAsync(errors, cancel);
        TimeSpan limit = timeout ?? NoLimit;
        try
        {
            if (!process.WaitForExitAsync(cancel).Wait(limit))
            {
                Kill(process);
                throw new TimeoutException($"ffmpeg 超过 {limit.TotalSeconds:0} 秒没有结束");
            }
        }
        catch (AggregateException ex) when (ex.InnerException is OperationCanceledException)
        {
            Kill(process);
            throw ex.InnerException;
        }
        try
        {
            Task.WaitAll(copyOut, copyErr);
        }
        catch (AggregateException ex) when (ex.InnerException is OperationCanceledException)
        {
            throw ex.InnerException;
        }
        stderr = errors.ToArray();
        return process.ExitCode;
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
