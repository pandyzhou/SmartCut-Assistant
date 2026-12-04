using System.Diagnostics;

namespace SmartCut.App;

/// <summary>
/// Starts the Premiere bridge (<c>smartcut.exe bridge</c>) beside the app, so the PR panel can reach
/// SmartCut while the app is open. The bridge exits by itself when the app does (--parent-pid);
/// when another SmartCut already holds the port, the new bridge just exits.
/// </summary>
internal static class BridgeLauncher
{
    /// <summary>smartcut.exe: SMARTCUT_BRIDGE_EXE, beside the app, or in the home folder's bin.</summary>
    public static string? FindExe(string home)
    {
        foreach (string candidate in new[]
        {
            Environment.GetEnvironmentVariable("SMARTCUT_BRIDGE_EXE") ?? "",
            Path.Combine(AppContext.BaseDirectory, "smartcut.exe"),
            Path.Combine(home, "smartcut.exe"),
            Path.Combine(home, "bin", "smartcut", "smartcut.exe"),
            Path.Combine(home, "bin", "smartcut.exe"),
        })
        {
            if (candidate.Length > 0 && File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }
        return null;
    }

    /// <summary>Starts the bridge; returns a line for the log (where it runs, or why it does not).</summary>
    public static string Start(string home)
    {
        string? exe = FindExe(home);
        if (exe is null)
        {
            return "没有找到 smartcut.exe，Premiere 面板暂时连不上 SmartCut";
        }
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = home,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        info.ArgumentList.Add("bridge");
        info.ArgumentList.Add("--home");
        info.ArgumentList.Add(home);
        info.ArgumentList.Add("--parent-pid");
        info.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        string port = Environment.GetEnvironmentVariable("SMARTCUT_BRIDGE_PORT")?.Trim() ?? "";
        if (port.Length > 0)
        {
            info.ArgumentList.Add("--port");
            info.ArgumentList.Add(port);
        }
        try
        {
            using Process? process = Process.Start(info);
            return process is null ? "Premiere 桥没有启动" : "Premiere 桥已启动";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return "Premiere 桥启动失败：" + ex.Message;
        }
    }
}
