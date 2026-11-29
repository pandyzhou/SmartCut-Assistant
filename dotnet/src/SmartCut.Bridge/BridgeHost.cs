using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SmartCut.Bridge;

/// <summary>How to run the bridge: SmartCut's home folder, the port, and the Python that runs bridge_worker.py.</summary>
public sealed record BridgeOptions(
    string Home,
    int Port = 17890,
    string? Python = null,
    bool PythonRunScript = false,
    string? SessionPath = null,
    string? Token = null,
    IPythonWorker? Worker = null);

/// <summary>
/// The running bridge (sync_server.main): binds 127.0.0.1, publishes the session descriptor,
/// listens for the F9 hotkey, and clears its descriptor when it stops.
/// </summary>
public sealed class BridgeHost : IDisposable
{
    private readonly HttpServer _server;
    private readonly string _sessionPath;

    private BridgeHost(BridgeOptions options)
    {
        Token = options.Token ?? BridgeSession.NewToken();
        IPythonWorker worker = options.Worker
            ?? new PythonWorker(options.Home, options.Python ?? DefaultPython(options.Home), options.PythonRunScript);
        Service = new BridgeService(options.Home, () => _server!.Port, Token, worker);
        _server = new HttpServer(options.Port, Service.Handle);
        _sessionPath = options.SessionPath ?? BridgeSession.DefaultPath();
    }

    public BridgeService Service { get; }

    public string Token { get; }

    /// <summary>The port actually bound.</summary>
    public int Port => _server.Port;

    public string SessionPath => _sessionPath;

    /// <summary>Starts the bridge and publishes its session; throws SocketException when the port is already taken.</summary>
    public static BridgeHost Start(BridgeOptions options)
    {
        var host = new BridgeHost(options);
        host._server.Start();
        BridgeSession.Write(host.Port, host.Token, host._sessionPath);
        host.StartHotkeys();
        return host;
    }

    /// <summary>The app's Python: the source checkout's .venv, the bundled runtime, or python on PATH.</summary>
    public static string DefaultPython(string home)
    {
        foreach (string candidate in new[]
        {
            Path.Combine(home, ".venv", "Scripts", "python.exe"),
            Path.Combine(home, "runtime", "python", "python.exe"),
        })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return "python";
    }

    private void StartHotkeys()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        new Thread(HotkeyLoop) { IsBackground = true, Name = "bridge-hotkeys" }.Start();
    }

    /// <summary>F9 queues "AI 剪一步" for the panel, which collects it from /pending.</summary>
    private void HotkeyLoop()
    {
        try
        {
            const uint ModNoRepeat = 0x4000;
            const uint VkF9 = 0x78;
            const uint WmHotkey = 0x0312;
            if (!RegisterHotKey(IntPtr.Zero, 1, ModNoRepeat, VkF9))
            {
                Console.WriteLine("[热键] F9 注册失败（可能被别的程序占用）");
                return;
            }
            Console.WriteLine("[热键] F9 = AI 剪一步（已就绪）");
            while (GetMessageW(out Msg message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.Message == WmHotkey)
                {
                    Service.QueueAction("ai_step");
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Msg msg, IntPtr hWnd, uint filterMin, uint filterMax);

    /// <summary>Stops answering and removes the descriptor if it is still this bridge's.</summary>
    public void Dispose()
    {
        _server.Dispose();
        BridgeSession.Clear(Token, _sessionPath);
    }

    /// <summary>Waits until the parent process (the SmartCut app) is gone, or until cancelled.</summary>
    public static void WaitForParentExit(int parentPid, CancellationToken cancel)
    {
        Process parent;
        try
        {
            parent = Process.GetProcessById(parentPid);
        }
        catch (ArgumentException)
        {
            return;
        }
        using (parent)
        {
            while (!cancel.IsCancellationRequested && !parent.WaitForExit(1000))
            {
            }
        }
    }
}
