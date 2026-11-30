using System;
using System.Runtime.InteropServices;
using System.Windows;

namespace FlashSearch.App;

/// <summary>
/// Windows 11 taskbar-anchoring and Explorer-restart helper adapted from EverythingToolbar
/// (TaskbarWindowHost / TaskbarLayoutProbe patterns).
/// </summary>
internal static class TaskbarAnchorHelper
{
    private const uint MonitorDefaultToNearest = 0x00000002;
    private static readonly int TaskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

    public static bool IsTaskbarCreatedMessage(int msg) => TaskbarCreatedMessage != 0 && msg == TaskbarCreatedMessage;

    /// <summary>
    /// Computes a clean taskbar-anchored position (DIPs) above the Windows taskbar
    /// on the monitor containing the cursor or the taskbar itself.
    /// </summary>
    public static bool TryComputeTaskbarAnchoredBounds(
        double windowWidthDip,
        double windowHeightDip,
        out double leftDip,
        out double topDip)
    {
        leftDip = 0;
        topDip = 0;

        IntPtr taskbarHwnd = FindWindowW("Shell_TrayWnd", null);
        if (taskbarHwnd == IntPtr.Zero || !GetWindowRect(taskbarHwnd, out var tbRect))
        {
            return false;
        }

        IntPtr monitor = MonitorFromWindow(taskbarHwnd, MonitorDefaultToNearest);
        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref monitorInfo))
        {
            return false;
        }

        uint dpi = GetDpiForWindow(taskbarHwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        double workLeft = monitorInfo.WorkArea.Left / scale;
        double workTop = monitorInfo.WorkArea.Top / scale;
        double workRight = monitorInfo.WorkArea.Right / scale;
        double workBottom = monitorInfo.WorkArea.Bottom / scale;

        double monLeft = monitorInfo.MonitorArea.Left / scale;
        double monBottom = monitorInfo.MonitorArea.Bottom / scale;

        // Center horizontally on the work area (Windows 11 centered taskbar alignment)
        leftDip = workLeft + Math.Max(0, (workRight - workLeft - windowWidthDip) / 2.0);

        const double margin = 10.0;
        if (workBottom < monBottom)
        {
            // Bottom taskbar (most common)
            topDip = Math.Max(workTop + margin, workBottom - windowHeightDip - margin);
        }
        else if (monitorInfo.WorkArea.Top > monitorInfo.MonitorArea.Top)
        {
            // Top taskbar
            topDip = workTop + margin;
        }
        else if (monitorInfo.WorkArea.Left > monitorInfo.MonitorArea.Left)
        {
            // Left taskbar
            leftDip = workLeft + margin;
            topDip = workTop + Math.Max(0, (workBottom - workTop - windowHeightDip) / 2.0);
        }
        else
        {
            // Right taskbar or auto-hide
            topDip = Math.Max(workTop + margin, workBottom - windowHeightDip - margin);
        }

        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect MonitorArea;
        public Rect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
