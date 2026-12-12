using System.Diagnostics;
using System.Runtime.InteropServices;

namespace UltraRes.Services;

/// <summary>
/// Finding game windows and moving them between displays.
/// </summary>
public static class WindowUtil
{
    #region P/Invoke

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private const uint GW_OWNER = 4;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    #endregion

    /// <summary>
    /// Visible, titled, unowned top-level windows belonging to any of the
    /// given processes, in z-order (topmost first).
    /// </summary>
    public static List<IntPtr> FindMainWindows(IReadOnlySet<uint> pids)
    {
        var found = new List<IntPtr>();
        if (pids.Count == 0)
            return found;

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || GetWindow(hWnd, GW_OWNER) != IntPtr.Zero ||
                GetWindowTextLength(hWnd) == 0)
                return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pids.Contains(pid))
                found.Add(hWnd);
            return true;
        }, IntPtr.Zero);

        return found;
    }

    /// <summary>
    /// Main window of a process matching one of the comma-separated trigger exe names.
    /// </summary>
    public static IntPtr FindWindowForTriggers(string? triggers)
    {
        if (string.IsNullOrEmpty(triggers))
            return IntPtr.Zero;

        var triggerNames = triggers.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var pids = new HashSet<uint>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                string procName = proc.ProcessName + ".exe";
                if (triggerNames.Any(t => procName.Equals(t, StringComparison.OrdinalIgnoreCase)))
                    pids.Add((uint)proc.Id);
            }
            catch { }
            finally { proc.Dispose(); }
        }

        var windows = FindMainWindows(pids);
        return windows.Count > 0 ? windows[0] : IntPtr.Zero;
    }

    /// <summary>
    /// Moves a window onto a display if it isn't already there. A window that
    /// covered its whole display (borderless fullscreen) is resized to cover
    /// the new one; otherwise its size is kept. Returns true if it was moved.
    /// </summary>
    public static bool MoveWindowToDisplay(IntPtr hwnd, string deviceName)
    {
        // Physical coordinates regardless of this process's DPI awareness
        var oldContext = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        try
        {
            if (IsIconic(hwnd))
                return false;

            var current = DisplayManager.GetDisplayForWindow(hwnd);
            if (current == null || current.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
                return false;

            var target = DisplayManager.GetDisplayBounds(deviceName);
            var source = DisplayManager.GetDisplayBounds(current);
            if (target == null || source == null || !GetWindowRect(hwnd, out var rect))
                return false;

            var (tx, ty, tw, th) = target.Value;
            var (sx, sy, sw, sh) = source.Value;
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;

            bool coveredDisplay = rect.Left <= sx && rect.Top <= sy && w >= sw && h >= sh;
            if (coveredDisplay)
            {
                w = tw;
                h = th;
            }
            int x = tx + Math.Max(0, (tw - w) / 2);
            int y = ty + Math.Max(0, (th - h) / 2);

            AppLogger.Info("Window", $"Moving 0x{hwnd:X} from {current} to {deviceName} ({w}x{h} at {x},{y})");
            return SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
        }
        finally
        {
            SetThreadDpiAwarenessContext(oldContext);
        }
    }
}
