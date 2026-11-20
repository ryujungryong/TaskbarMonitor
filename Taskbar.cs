using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;

namespace TaskbarMonitor;

/// <summary>
/// Live geometry of the primary shell taskbar (<c>Shell_TrayWnd</c>), in DIPs.
/// <see cref="Occupied"/> holds the horizontal spans already taken by the
/// taskbar's real child windows - the Start button, the task list, the
/// notification area, and any other taskbar widget living there - so the
/// overlay can fill an actual free gap instead of guessing a position.
/// </summary>
public readonly record struct TaskbarState(
    bool Found,
    bool Visible,
    Rect Rect,
    IReadOnlyList<(double Left, double Right)> Occupied);

/// <summary>Reads the taskbar's real bounds and the spans already in use.</summary>
public static class Taskbar
{
    // Windows 11 pins the widgets/weather button to the far left of the taskbar.
    // It is XAML content inside the composition host, so no child HWND exposes
    // it; reserve an estimate of its footprint when the shell reports it shown.
    private const double WidgetsReserve = 200;

    private const uint GA_PARENT = 1;
    private const uint GW_HWNDPREV = 3;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const int QUNS_PRESENTATION_MODE = 4;
    private const double MinSpan = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private const uint EVENT_OBJECT_REORDER = 0x8004;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    private delegate void WinEventProc(
        IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmod, WinEventProc proc, uint pid, uint tid, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    /// <summary>Never throws: on a shell it cannot query it falls back to a bottom taskbar.</summary>
    public static TaskbarState Probe(IntPtr exclude = default)
    {
        try
        {
            return ProbeCore(exclude);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return Fallback();
        }
    }

    private static TaskbarState ProbeCore(IntPtr exclude)
    {
        var hwnd = FindWindowW("Shell_TrayWnd", null);
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rc))
        {
            return Fallback();
        }

        var scale = Scale(hwnd);
        var rect = new Rect(
            rc.Left / scale,
            rc.Top / scale,
            (rc.Right - rc.Left) / scale,
            (rc.Bottom - rc.Top) / scale);

        var visible = IsWindowVisible(hwnd) && OnScreen(hwnd, rc) && !ShellReportsFullscreen();
        return new TaskbarState(true, visible, rect, Occupied(hwnd, rect, scale, exclude));
    }

    private static IReadOnlyList<(double Left, double Right)> Occupied(IntPtr taskbar, Rect rect, double scale, IntPtr exclude)
    {
        var spans = new List<(double Left, double Right)>();
        var maxWidth = rect.Width * 0.95;

        EnumProc callback = (child, _) =>
        {
            if (child != IntPtr.Zero && child != exclude
                && GetAncestor(child, GA_PARENT) == taskbar
                && IsWindowVisible(child)
                && GetWindowRect(child, out var r))
            {
                var left = r.Left / scale;
                var right = r.Right / scale;
                var width = right - left;
                var height = (r.Bottom - r.Top) / scale;

                // Skip zero-size helpers and the full-width XAML host that covers the whole taskbar.
                if (width >= MinSpan && height >= MinSpan && width <= maxWidth)
                {
                    var clampedLeft = Math.Max(left, rect.Left);
                    var clampedRight = Math.Min(right, rect.Right);
                    if (clampedRight - clampedLeft >= MinSpan)
                    {
                        spans.Add((clampedLeft, clampedRight));
                    }
                }
            }

            return true;
        };

        EnumChildWindows(taskbar, callback, IntPtr.Zero);

        if (WidgetsShown() && rect.Width > WidgetsReserve)
        {
            spans.Add((rect.Left, rect.Left + WidgetsReserve));
        }

        return spans;
    }

    private static double Scale(IntPtr hwnd)
    {
        var dpi = GetDpiForWindow(hwnd);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    /// <summary>False while an auto-hidden taskbar is slid off-screen or a fullscreen app owns the shell.</summary>
    private static bool OnScreen(IntPtr hwnd, RECT rc)
    {
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref info))
        {
            return true;
        }

        var horizontal = rc.Right - rc.Left >= rc.Bottom - rc.Top;
        var thickness = horizontal ? rc.Bottom - rc.Top : rc.Right - rc.Left;
        var extent = horizontal
            ? Math.Min(rc.Bottom, info.rcMonitor.Bottom) - Math.Max(rc.Top, info.rcMonitor.Top)
            : Math.Min(rc.Right, info.rcMonitor.Right) - Math.Max(rc.Left, info.rcMonitor.Left);

        return extent >= Math.Max(4, thickness * 0.5);
    }

    private static bool ShellReportsFullscreen()
    {
        try
        {
            return SHQueryUserNotificationState(out var state) == 0
                && state is QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool WidgetsShown()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return key?.GetValue("TaskbarDa") is int value && value != 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Keeps the overlay above the shell taskbar. Explorer re-raises
    /// <c>Shell_TrayWnd</c> above other topmost windows (tray overflow, taskbar
    /// clicks), and because the strip lives inside the opaque taskbar band, that
    /// alone makes it invisible with no other symptom. Re-asserted only when it
    /// actually happened, so an open Start menu or flyout keeps covering the strip.
    /// </summary>
    public static void KeepAboveTaskbar(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsBuriedByTaskbar(hwnd))
        {
            return;
        }

        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>True when the shell taskbar sits above <paramref name="hwnd"/> in z-order.</summary>
    public static bool IsBuriedByTaskbar(IntPtr hwnd)
    {
        var taskbar = FindWindowW("Shell_TrayWnd", null);
        if (hwnd == IntPtr.Zero || taskbar == IntPtr.Zero)
        {
            return false;
        }

        for (var above = GetWindow(hwnd, GW_HWNDPREV); above != IntPtr.Zero; above = GetWindow(above, GW_HWNDPREV))
        {
            if (above == taskbar)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Re-asserts the overlay's topmost z-order as soon as a top-level window is
    /// reordered, instead of leaving it until the next one-second metric poll.
    /// Explorer raises <c>Shell_TrayWnd</c> above this overlay on every taskbar
    /// click (and on tray overflow), which pushes the strip behind the opaque
    /// taskbar band; a poll-sized delay shows as a blink, because the strip comes
    /// back up to a second later. Top-level reorders are reported against the
    /// desktop window, so the callback ignores everything else.
    /// </summary>
    public sealed class TopmostGuard : IDisposable
    {
        private readonly IntPtr _hwnd;
        private readonly WinEventProc _callback; // the hook holds a raw pointer: a collected delegate crashes the process
        private IntPtr _hook;

        public TopmostGuard(IntPtr overlayHwnd)
        {
            _hwnd = overlayHwnd;
            _callback = OnReorder;
            _hook = SetWinEventHook(
                EVENT_OBJECT_REORDER, EVENT_OBJECT_REORDER, IntPtr.Zero, _callback, 0, 0, WINEVENT_OUTOFCONTEXT);
        }

        private void OnReorder(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            try
            {
                // A hidden overlay (slid-away taskbar, fullscreen app) must stay down.
                if (_hwnd != IntPtr.Zero && hwnd == GetDesktopWindow() && IsWindowVisible(_hwnd))
                {
                    KeepAboveTaskbar(_hwnd);
                }
            }
            catch (Exception)
            {
                // Nothing may escape a WinEvent callback into the hook.
            }
        }

        public void Dispose()
        {
            if (_hook != IntPtr.Zero)
            {
                UnhookWinEvent(_hook);
                _hook = IntPtr.Zero;
            }

            GC.KeepAlive(_callback);
        }
    }

    private static TaskbarState Fallback()
    {
        var work = SystemParameters.WorkArea;
        var width = SystemParameters.PrimaryScreenWidth;
        var height = SystemParameters.PrimaryScreenHeight;
        var thickness = Math.Max(0, height - work.Bottom);
        if (thickness < 24)
        {
            thickness = 48;
        }

        return new TaskbarState(
            false,
            true,
            new Rect(0, height - thickness, width, thickness),
            Array.Empty<(double, double)>());
    }
}
