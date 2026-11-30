using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace FlashSearch.Core.Services;

/// <summary>
/// Native Windows Shell and focus helpers ported from TDS (AttachThreadInput, PIDL Explorer selection,
/// ShellExecuteEx Properties, and SHOpenWithDialog).
/// </summary>
public static class NativeShellActions
{
    public static void ForceForegroundWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;

        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SwRestore);
        }
        else
        {
            ShowWindow(hwnd, SwShow);
        }

        _ = SetForegroundWindow(hwnd);
    }

    public static bool OpenFolderAndSelectFile(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;

        IntPtr pidl = ILCreateFromPathW(fullPath);
        if (pidl != IntPtr.Zero)
        {
            try
            {
                int hr = SHOpenFolderAndSelectItems(pidl, 0, null, 0);
                if (hr == 0) return true;
            }
            finally
            {
                ILFree(pidl);
            }
        }

        if (File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            Process.Start("explorer.exe", $"/select,\"{fullPath}\"");
            return true;
        }

        return false;
    }

    public static bool ShowFileProperties(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;

        var info = new ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            fMask = SeeMaskInvokeIdList,
            lpVerb = "properties",
            lpFile = fullPath,
            nShow = SwShow
        };

        return ShellExecuteEx(ref info);
    }

    public static bool ShowOpenWithDialog(string fullPath, IntPtr parentHwnd = default)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;

        var info = new OpenAsInfo
        {
            pcszFile = fullPath,
            pcszClass = null,
            oaifInFlags = OaifAllowRegistration | OaifExec
        };

        return SHOpenWithDialog(parentHwnd, ref info) == 0;
    }

    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const uint SeeMaskInvokeIdList = 0x0000000C;
    private const int OaifAllowRegistration = 0x00000001;
    private const int OaifExec = 0x00000004;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr[]? apidl, uint dwFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteEx(ref ShellExecuteInfo lpExecInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHOpenWithDialog(IntPtr hwndParent, ref OpenAsInfo poainfo);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    public static bool RecycleFile(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;

        var op = new ShFileOpStruct
        {
            wFunc = FoDelete,
            pFrom = fullPath + "\0\0",
            fFlags = FofAllowUndo | FofNoConfirmation | FofSilent
        };
        return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct lpFileOp);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        public string pcszFile;
        public string? pcszClass;
        public int oaifInFlags;
    }
}
