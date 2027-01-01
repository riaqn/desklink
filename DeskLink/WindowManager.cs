using System.Runtime.InteropServices;
using System.Text;
using DeskLink.Api;

namespace DeskLink;

internal static class WindowManager
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private delegate bool EnumProc(nint hwnd, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, nint data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flag);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int count);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] internal static extern bool LockSetForegroundWindow(uint code);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after,
        int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] internal static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] internal static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(
        nint window, uint attribute, out int value, int size);

    internal static bool SameThreadAt(Point point, nint window)
    {
        var target = GetWindowThreadProcessId(WindowFromPoint(point), out _);
        return target != 0 && target == GetWindowThreadProcessId(window, out _);
    }

    private static bool Available(nint window, out uint pid)
    {
        GetWindowThreadProcessId(window, out pid);
        return pid != 0 && pid != Environment.ProcessId && IsWindowVisible(window)
            && GetAncestor(window, 2) == window
            && (DwmGetWindowAttribute(window, 14, out var cloaked, sizeof(int)) != 0 || cloaked == 0);
    }

    internal static nint Require(long? id)
    {
        var window = id is long h ? (nint)h : GetForegroundWindow();
        if (window == 0 || !Available(window, out _)) throw ApiError.Missing("Window is unavailable.");
        return window;
    }

    internal static object List(CancellationToken cancel)
    {
        var foreground = GetForegroundWindow();
        var windows = new List<object>();
        EnumWindows((window, _) =>
        {
            if (cancel.IsCancellationRequested) return false;
            if (Available(window, out var pid) && GetWindowRect(window, out var r))
            {
                var title = new StringBuilder(1024);
                GetWindowText(window, title, title.Capacity);
                windows.Add(new
                {
                    window = (long)window, pid, title = title.ToString(), focused = foreground == window,
                    minimized = IsIconic(window), maximized = IsZoomed(window),
                    bounds = new { x = r.Left, y = r.Top, width = r.Right - r.Left, height = r.Bottom - r.Top }
                });
            }
            return true;
        }, 0);
        return new { windows };
    }

    internal static object Displays()
    {
        var hasCursor = GetCursorPos(out var cursor);
        var displays = Screen.AllScreens.Select((s, i) => new
        {
            display = i, name = s.DeviceName, primary = s.Primary,
            x = s.Bounds.X, y = s.Bounds.Y, width = s.Bounds.Width, height = s.Bounds.Height
        }).ToArray();
        return new { displays, cursor = hasCursor ? new { x = cursor.X, y = cursor.Y } : null };
    }

    internal static object Apply(WindowAction action, CancellationToken cancel)
    {
        var h = Require(action.Window);
        cancel.ThrowIfCancellationRequested();
        bool ok;
        switch (action.Action)
        {
            case "focus":
                if (IsIconic(h))
                {
                    cancel.ThrowIfCancellationRequested();
                    ShowWindowAsync(h, 9);
                }
                cancel.ThrowIfCancellationRequested();
                ok = SetForegroundWindow(h);
                break;
            case "restore": ok = ShowWindowAsync(h, 9); break;
            case "maximize": ok = ShowWindowAsync(h, 3); break;
            case "minimize": ok = ShowWindowAsync(h, 6); break;
            case "move":
                if (action.X is not int x || action.Y is not int y ||
                    action.Width is not int width || width is < 1 or > 32768 ||
                    action.Height is not int height || height is < 1 or > 32768 ||
                    x is < -65536 or > 65536 || y is < -65536 or > 65536)
                    throw ApiError.Bad("Supply x, y, width and height for move.");
                const uint noZOrder = 4, noActivate = 16, asyncPosition = 0x4000;
                ok = SetWindowPos(h, 0, x, y, width, height, noZOrder | noActivate | asyncPosition);
                break;
            default: throw ApiError.Bad("Use focus, restore, maximize, minimize or move.");
        }
        if (!ok) throw ApiError.Conflict("Windows declined the window action.");
        return new { ok };
    }
}
