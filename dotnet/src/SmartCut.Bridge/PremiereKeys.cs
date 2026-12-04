using System.Runtime.InteropServices;
using System.Text;

namespace SmartCut.Bridge;

/// <summary>
/// sync_server.send_keys and click_timeline: keystrokes posted to the Premiere main window
/// (Q / W ripple trims, Ctrl+K add edit, from Premiere's own keyboard layout), after Shift+3
/// activates the timeline panel; and a click on the empty band above the tracks to take the
/// keyboard focus back from the CEP panel.
/// </summary>
public static class PremiereKeys
{
    private static readonly Dictionary<string, int> VkCodes = new()
    {
        ["Q"] = 0x51, ["W"] = 0x57, ["K"] = 0x4B, ["E"] = 0x45, ["R"] = 0x52,
        ["HOME"] = 0x24, ["END"] = 0x23, ["DELETE"] = 0x2E, ["BACKSPACE"] = 0x08,
        ["LEFT"] = 0x25, ["RIGHT"] = 0x27, ["UP"] = 0x26, ["DOWN"] = 0x28,
        ["I"] = 0x49, ["O"] = 0x4F, ["SPACE"] = 0x20,
    };

    private const int VkControl = 0x11, VkShift = 0x10;
    private const uint WmKeyDown = 0x0100, WmKeyUp = 0x0101;

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW")]
    private static extern int GetWindowTextLength(nint hwnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hwnd, StringBuilder buffer, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", EntryPoint = "mouse_event")]
    private static extern void MouseEvent(uint flags, uint dx, uint dy, uint data, nuint extra);

    /// <summary>_pr_hwnd: the first visible window whose title contains "Adobe Premiere" (0 when none).</summary>
    public static nint PremiereWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }
        nint found = 0;
        EnumWindows((hwnd, _) =>
        {
            int length = GetWindowTextLength(hwnd);
            if (length > 0)
            {
                var buffer = new StringBuilder(length + 1);
                GetWindowText(hwnd, buffer, length + 1);
                if (buffer.ToString().Contains("Adobe Premiere", StringComparison.Ordinal) && IsWindowVisible(hwnd))
                {
                    found = hwnd;
                    return false;
                }
            }
            return true;
        }, 0);
        return found;
    }

    /// <summary>send_keys: "Q", "Ctrl+K", "Shift+End"…; (ok, message).</summary>
    public static (bool Ok, string Message) SendKeys(string spec, bool activateTimeline = true)
    {
        nint hwnd = PremiereWindow();
        if (hwnd == 0)
        {
            return (false, "找不到 PR 主窗口（PR 没开？）");
        }
        var parts = (spec ?? "").Split('+').Select(p => p.Trim().ToUpperInvariant()).Where(p => p.Length > 0).ToList();
        if (parts.Count == 0)
        {
            return (false, "空的按键");
        }
        var keys = new List<int>();
        foreach (string part in parts)
        {
            if (part is "CTRL" or "CONTROL")
            {
                keys.Add(VkControl);
            }
            else if (part == "SHIFT")
            {
                keys.Add(VkShift);
            }
            else if (VkCodes.TryGetValue(part, out int vk))
            {
                keys.Add(vk);
            }
            else
            {
                return (false, "不认识的键：" + part);
            }
        }
        SetForegroundWindow(hwnd);
        Thread.Sleep(200);
        void Tap(int vk, IReadOnlyList<int> mods)
        {
            foreach (int mod in mods)
            {
                SendMessage(hwnd, WmKeyDown, mod, 0);
            }
            SendMessage(hwnd, WmKeyDown, vk, 0);
            Thread.Sleep(40);
            SendMessage(hwnd, WmKeyUp, vk, 0);
            foreach (int mod in mods.Reverse())
            {
                SendMessage(hwnd, WmKeyUp, mod, 0);
            }
        }
        if (activateTimeline)
        {
            Tap(0x33, [VkShift]);
            Thread.Sleep(150);
        }
        var mods = keys.Where(k => k is VkControl or VkShift).ToList();
        foreach (int key in keys.Where(k => k is not (VkControl or VkShift)))
        {
            Tap(key, mods);
            Thread.Sleep(50);
        }
        return (true, $"已发送 {string.Join("+", parts)}（窗口 {hwnd}）");
    }

    /// <summary>click_timeline: click 60% down the Premiere window to give the timeline the keyboard focus.</summary>
    public static (bool Ok, string Message) ClickTimeline()
    {
        nint hwnd = PremiereWindow();
        if (hwnd == 0)
        {
            return (false, "找不到 PR 窗口");
        }
        if (!GetWindowRect(hwnd, out Rect rect))
        {
            return (false, "拿不到窗口矩形");
        }
        int x = (rect.Left + rect.Right) / 2;
        int y = rect.Top + (int)((rect.Bottom - rect.Top) * 0.60);
        SetCursorPos(x, y);
        Thread.Sleep(120);
        MouseEvent(0x0002, 0, 0, 0, 0);
        Thread.Sleep(50);
        MouseEvent(0x0004, 0, 0, 0, 0);
        Thread.Sleep(150);
        return (true, $"已点击时间轴 ({x},{y})");
    }
}
