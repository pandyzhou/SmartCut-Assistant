using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SmartCut.Core;

namespace SmartCut.Bridge;

/// <summary>The parts of the bridge that still run in Python (bridge_worker.py).</summary>
public interface IPythonWorker
{
    /// <summary>A one-shot command; the HTTP status and payload the Python handler would answer with.</summary>
    (int Status, object? Payload) Run(string command, string input = "");

    /// <summary>The full smart edit, reporting each protocol message (log, progress, result or error) as it arrives.</summary>
    void RunSmartEdit(Action<Dictionary<string, object?>> onMessage);
}

/// <summary>
/// Runs bridge_worker.py in the app's Python, one process per request, and reads its
/// "@@SMARTCUT@@ {json}" lines; whatever else the pipeline prints is ignored.
/// </summary>
public sealed class PythonWorker(string home, string python, bool runScriptFlag = false) : IPythonWorker
{
    public const string Prefix = "@@SMARTCUT@@ ";

    private ProcessStartInfo StartInfo(string command)
    {
        var info = new ProcessStartInfo(python)
        {
            WorkingDirectory = home,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        if (runScriptFlag)
        {
            info.ArgumentList.Add("--run-script");
        }
        info.ArgumentList.Add(Path.Combine(home, "bridge_worker.py"));
        info.ArgumentList.Add(command);
        info.Environment["SMARTCUT_HOME"] = home;
        info.Environment["PYTHONUTF8"] = "1";
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["PYTHONUNBUFFERED"] = "1";
        return info;
    }

    public (int Status, object? Payload) Run(string command, string input = "")
    {
        var stderr = new StringBuilder();
        Dictionary<string, object?>? answer = null;
        int exitCode;
        try
        {
            using var process = new Process { StartInfo = StartInfo(command) };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (stderr)
                    {
                        stderr.AppendLine(e.Data);
                    }
                }
            };
            process.Start();
            process.BeginErrorReadLine();
            process.StandardInput.Write(input);
            process.StandardInput.Close();
            while (process.StandardOutput.ReadLine() is { } line)
            {
                if (Parse(line) is { } message)
                {
                    answer = message;
                }
            }
            process.WaitForExit();
            exitCode = process.ExitCode;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (200, Failure($"无法启动 Python：{ex.Message}"));
        }
        if (answer is not null && PyObj.Get(answer, "status") is long status)
        {
            return ((int)status, PyObj.Get(answer, "payload"));
        }
        string tail;
        lock (stderr)
        {
            tail = stderr.ToString().Trim();
        }
        if (tail.Length > 300)
        {
            tail = tail[^300..];
        }
        return (200, Failure($"Python 子进程没有返回结果（退出码 {exitCode}）：{tail}"));
    }

    public void RunSmartEdit(Action<Dictionary<string, object?>> onMessage)
    {
        var stderr = new StringBuilder();
        bool finished = false;
        try
        {
            using var process = new Process { StartInfo = StartInfo("smart-edit") };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (stderr)
                    {
                        stderr.AppendLine(e.Data);
                    }
                }
            };
            process.Start();
            process.BeginErrorReadLine();
            process.StandardInput.Close();
            while (process.StandardOutput.ReadLine() is { } line)
            {
                if (Parse(line) is not { } message)
                {
                    continue;
                }
                finished |= message.ContainsKey("result") || message.ContainsKey("error");
                onMessage(message);
            }
            process.WaitForExit();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            onMessage(new Dictionary<string, object?> { ["error"] = $"无法启动 Python：{ex.Message}" });
            return;
        }
        if (!finished)
        {
            string tail;
            lock (stderr)
            {
                tail = stderr.ToString().Trim();
            }
            onMessage(new Dictionary<string, object?> { ["error"] = $"Python 子进程意外退出：{(tail.Length > 300 ? tail[^300..] : tail)}" });
        }
    }

    /// <summary>A protocol line's message, or null for any other output.</summary>
    internal static Dictionary<string, object?>? Parse(string line)
    {
        if (!line.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line[Prefix.Length..]);
            return PyObj.FromJson(doc.RootElement) as Dictionary<string, object?>;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<string, object?> Failure(string message) =>
        new() { ["ok"] = false, ["error"] = "服务异常：" + message };
}
