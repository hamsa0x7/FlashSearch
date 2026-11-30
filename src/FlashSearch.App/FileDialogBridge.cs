using System;
using System.Runtime.InteropServices;
using System.Text;

namespace FlashSearch.App;

/// <summary>
/// Listary-style Windows File Open/Save dialog (#32770 / Common Item Dialog) bridge.
/// Captures the active File Dialog before FlashSearch takes focus and allows jumping directly
/// to a selected file or folder inside that dialog.
/// </summary>
internal static class FileDialogBridge
{
    private const int WmSetText = 0x000C;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int VkReturn = 0x0D;
    private const int SwRestore = 9;

    private static IntPtr _lastFileDialogHwnd;

    public static bool HasActiveFileDialog =>
        _lastFileDialogHwnd != IntPtr.Zero && IsWindow(_lastFileDialogHwnd) && IsFileDialogWindow(_lastFileDialogHwnd);

    /// <summary>
    /// Checks the current foreground window and remembers it if it is a Windows File Open/Save dialog (#32770).
    /// Call right before FlashSearch brings itself to the foreground.
    /// </summary>
    public static void CaptureActiveFileDialog(IntPtr selfHwnd)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == selfHwnd)
        {
            return;
        }

        if (IsFileDialogWindow(fg))
        {
            _lastFileDialogHwnd = fg;
        }
        else
        {
            _lastFileDialogHwnd = IntPtr.Zero;
        }
    }

    public static void Clear() => _lastFileDialogHwnd = IntPtr.Zero;

    /// <summary>
    /// Navigates the captured File Open/Save dialog to the target file or folder path.
    /// </summary>
    public static bool TryNavigateActiveDialog(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || !HasActiveFileDialog)
        {
            return false;
        }

        IntPtr dialog = _lastFileDialogHwnd;
        IntPtr editHwnd = FindFileNameEditControl(dialog);
        if (editHwnd == IntPtr.Zero)
        {
            return false;
        }

        if (IsIconic(dialog))
        {
            ShowWindow(dialog, SwRestore);
        }

        _ = SetForegroundWindow(dialog);
        if (SendMessageTimeoutW(editHwnd, WmSetText, IntPtr.Zero, targetPath, SmtoAbortIfHung, 500, out _) == IntPtr.Zero)
        {
            return false;
        }
        _ = PostMessageW(editHwnd, WmKeyDown, new IntPtr(VkReturn), IntPtr.Zero);
        _ = PostMessageW(editHwnd, WmKeyUp, new IntPtr(VkReturn), IntPtr.Zero);
        return true;
    }

    private static bool IsFileDialogWindow(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        if (GetClassNameW(hwnd, sb, sb.Capacity) <= 0)
        {
            return false;
        }

        if (!string.Equals(sb.ToString(), "#32770", StringComparison.Ordinal))
        {
            return false;
        }

        // Verify it contains a filename ComboBoxEx32 -> ComboBox -> Edit (standard Open/Save dialog)
        return FindFileNameEditControl(hwnd) != IntPtr.Zero;
    }

    private static IntPtr FindFileNameEditControl(IntPtr dialogHwnd)
    {
        // Common Item Dialog (Vista+): #32770 -> ComboBoxEx32 -> ComboBox -> Edit
        IntPtr comboEx = FindWindowExW(dialogHwnd, IntPtr.Zero, "ComboBoxEx32", null);
        if (comboEx != IntPtr.Zero)
        {
            IntPtr combo = FindWindowExW(comboEx, IntPtr.Zero, "ComboBox", null);
            if (combo != IntPtr.Zero)
            {
                IntPtr edit = FindWindowExW(combo, IntPtr.Zero, "Edit", null);
                if (edit != IntPtr.Zero) return edit;
            }

            IntPtr directEdit = FindWindowExW(comboEx, IntPtr.Zero, "Edit", null);
            if (directEdit != IntPtr.Zero) return directEdit;
        }

        // Legacy GetOpenFileName dialog: #32770 -> Edit (control ID 0x047C / 1148)
        return GetDlgItem(dialogHwnd, 0x047C);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

    private const uint SmtoAbortIfHung = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd,
        int msg,
        IntPtr wParam,
        string lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
}
