using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Live Alt+Tab window switcher search provider ported from Switcheroo.
/// Activated with <c>switch:</c>, <c>window:</c>, or <c>win:</c> (supports <c>proc.title</c> and <c>.title</c> scoping).
/// </summary>
public sealed class WindowSwitcherSearchProvider : ISearchProviderPlugin
{
    public const string WindowUriPrefix = "window://";

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.window-switcher",
        Name: "Window Switcher",
        Version: "1.0.0",
        Description: "Search and switch to open desktop and UWP windows via switch: or window:.",
        Category: PluginCategory.SearchProvider);

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!TryExtractWindowFilter(query.RawQuery, out string filterText))
        {
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        }

        return Task.Run<IReadOnlyList<SearchResultItem>>(() =>
        {
            var windows = GetAltTabWindows(cancellationToken);
            if (windows.Count == 0)
            {
                return Array.Empty<SearchResultItem>();
            }

            string? processFilter = null;
            string titleFilter = filterText;
            int dotIdx = filterText.IndexOf('.');
            if (dotIdx >= 0)
            {
                processFilter = filterText[..dotIdx].Trim();
                titleFilter = filterText[(dotIdx + 1)..].Trim();
                if (processFilter.Length == 0)
                {
                    // ".title" scopes to the active external window's process (skipping FlashSearch itself).
                    IntPtr fg = GetForegroundWindow();
                    if (fg != IntPtr.Zero)
                    {
                        GetWindowThreadProcessId(fg, out uint fgPid);
                        if (fgPid != (uint)Environment.ProcessId)
                        {
                            processFilter = GetProcessNameForWindow(fg);
                        }
                    }

                    if (string.IsNullOrEmpty(processFilter))
                    {
                        processFilter = windows[0].ProcessName;
                    }
                }
            }

            var results = new List<SearchResultItem>(Math.Min(windows.Count, 24));
            foreach (var win in windows)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (processFilter is not null)
                {
                    if (!win.ProcessName.Contains(processFilter, StringComparison.OrdinalIgnoreCase) &&
                        !MatchesAcronym(win.ProcessName, processFilter))
                    {
                        continue;
                    }
                    if (titleFilter.Length > 0 &&
                        !win.Title.Contains(titleFilter, StringComparison.OrdinalIgnoreCase) &&
                        !MatchesAcronym(win.Title, titleFilter))
                    {
                        continue;
                    }
                }
                else if (titleFilter.Length > 0 &&
                         !win.Title.Contains(titleFilter, StringComparison.OrdinalIgnoreCase) &&
                         !win.ProcessName.Contains(titleFilter, StringComparison.OrdinalIgnoreCase) &&
                         !MatchesAcronym(win.Title, titleFilter) &&
                         !MatchesAcronym(win.ProcessName, titleFilter))
                {
                    continue;
                }

                results.Add(new SearchResultItem
                {
                    Name = win.Title,
                    FullPath = $"{WindowUriPrefix}0x{win.Hwnd.ToInt64():X}",
                    DirectoryPath = win.ProcessName,
                    Extension = ".exe",
                    Category = FileCategory.Other,
                    BadgeText = "WIN",
                    BadgeBrush = "#0EA5E9"
                });

                if (results.Count >= 24)
                {
                    break;
                }
            }

            return results;
        }, cancellationToken);
    }

    /// <summary>
    /// Acronym / CamelCase matcher (e.g. "vsc" -> "Visual Studio Code"), inspired by Switcheroo's SignificantCharactersMatcher.
    /// </summary>
    internal static bool MatchesAcronym(string text, string query)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query) || query.Length > text.Length)
        {
            return false;
        }

        int qi = 0;
        char prev = '\0';
        for (int i = 0; i < text.Length && qi < query.Length; i++)
        {
            char c = text[i];
            bool isSignificant = i == 0 ||
                                 !char.IsLetterOrDigit(prev) ||
                                 (char.IsLower(prev) && char.IsUpper(c));
            if (isSignificant && char.ToUpperInvariant(c) == char.ToUpperInvariant(query[qi]))
            {
                qi++;
            }
            prev = c;
        }

        return qi == query.Length;
    }

    public static bool TryExtractWindowFilter(string rawQuery, out string filterText)
    {
        filterText = string.Empty;
        if (string.IsNullOrWhiteSpace(rawQuery)) return false;

        string trimmed = rawQuery.TrimStart();
        ReadOnlySpan<string> prefixes = ["switch:", "window:", "win:"];
        foreach (string prefix in prefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                filterText = trimmed[prefix.Length..].Trim();
                return true;
            }
        }
        return false;
    }

    public static bool TrySwitchToWindowUri(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) ||
            !fullPath.StartsWith(WindowUriPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string hex = fullPath[WindowUriPrefix.Length..];
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            hex = hex[2..];
        }

        if (!long.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out long rawHandle))
        {
            return false;
        }

        IntPtr hwnd = new IntPtr(rawHandle);
        if (!IsWindow(hwnd))
        {
            return false;
        }

        IntPtr target = GetLastActiveVisiblePopup(hwnd);
        if (target == IntPtr.Zero) target = hwnd;
        SwitchToThisWindow(target, true);
        return true;
    }

    internal sealed record AltTabWindowInfo(IntPtr Hwnd, string Title, string ProcessName);

    internal static List<AltTabWindowInfo> GetAltTabWindows(CancellationToken cancellationToken = default)
    {
        var list = new List<AltTabWindowInfo>();
        IntPtr foreground = GetForegroundWindow();
        uint currentPid = (uint)Environment.ProcessId;

        EnumWindows((hwnd, _) =>
        {
            if (cancellationToken.IsCancellationRequested) return false;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == currentPid) return true;
            if (!IsAltTabWindow(hwnd)) return true;

            string title = GetWindowTitleText(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            string processName = GetEffectiveProcessName(hwnd, pid);
            list.Add(new AltTabWindowInfo(hwnd, title, processName));
            return true;
        }, IntPtr.Zero);

        cancellationToken.ThrowIfCancellationRequested();

        // Demote the currently active foreground window to the end so the previous window is pre-selected
        if (foreground != IntPtr.Zero && list.Count > 1)
        {
            int fgIdx = list.FindIndex(w => w.Hwnd == foreground);
            if (fgIdx >= 0 && fgIdx < list.Count - 1)
            {
                var fgItem = list[fgIdx];
                list.RemoveAt(fgIdx);
                list.Add(fgItem);
            }
        }

        return list;
    }

    private static bool IsAltTabWindow(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd)) return false;
        if (GetWindowTextLength(hwnd) <= 0) return false;

        long exStyle = GetWindowLongPtrCompat(hwnd, GwlExStyle).ToInt64();
        long style = GetWindowLongPtrCompat(hwnd, GwlStyle).ToInt64();

        if ((exStyle & WsExAppWindow) != 0) return true;
        if ((exStyle & WsExToolWindow) != 0 || (style & WsExToolWindow) != 0) return false;
        if ((exStyle & WsExNoActivate) != 0) return false;

        IntPtr owner = GetWindow(hwnd, GwOwner);
        if (owner != IntPtr.Zero && IsWindowVisible(owner)) return false;

        if (GetProp(hwnd, "ITaskList_Deleted") != IntPtr.Zero) return false;

        string className = GetWindowClassName(hwnd);
        if (className == "Windows.UI.Core.CoreWindow") return false;
        if (className == "ApplicationFrameWindow" && !HasAppropriateApplicationViewCloakType(hwnd)) return false;

        return true;
    }

    private static bool HasAppropriateApplicationViewCloakType(IntPtr hwnd)
    {
        bool appropriate = false;
        EnumPropsEx(hwnd, (_, lpszString, data, _) =>
        {
            string? propName = Marshal.PtrToStringAnsi(lpszString);
            if (propName == "ApplicationViewCloakType")
            {
                appropriate = data.ToInt64() != 1;
                return 0;
            }
            return 1;
        }, IntPtr.Zero);
        return appropriate;
    }

    private static IntPtr GetLastActiveVisiblePopup(IntPtr hwnd)
    {
        IntPtr hwndWalk = GetAncestor(hwnd, GaRootOwner);
        IntPtr hwndTry = IntPtr.Zero;
        while (hwndWalk != hwndTry)
        {
            hwndTry = hwndWalk;
            hwndWalk = GetLastActivePopup(hwndTry);
            if (IsWindowVisible(hwndWalk))
            {
                return hwndWalk;
            }
        }
        return IsWindowVisible(hwndWalk) ? hwndWalk : hwnd;
    }

    private static string GetEffectiveProcessName(IntPtr hwnd, uint pid)
    {
        string className = GetWindowClassName(hwnd);
        if (className == "ApplicationFrameWindow")
        {
            string? childProc = null;
            EnumChildWindows(hwnd, (childHwnd, _) =>
            {
                GetWindowThreadProcessId(childHwnd, out uint childPid);
                if (childPid != 0 && childPid != pid)
                {
                    childProc = GetProcessNameById(childPid);
                    if (!string.IsNullOrEmpty(childProc))
                    {
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);

            if (!string.IsNullOrEmpty(childProc)) return childProc;
        }

        return GetProcessNameById(pid);
    }

    private static string GetProcessNameForWindow(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid != 0 ? GetEffectiveProcessName(hwnd, pid) : string.Empty;
    }

    private static string GetProcessNameById(uint pid)
    {
        IntPtr hProcess = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProcess == IntPtr.Zero) return string.Empty;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (QueryFullProcessImageName(hProcess, 0, sb, ref size))
            {
                return Path.GetFileNameWithoutExtension(sb.ToString());
            }
        }
        finally
        {
            CloseHandle(hProcess);
        }
        return string.Empty;
    }

    private static string GetWindowTitleText(IntPtr hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        _ = GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
    private const long WsExNoActivate = 0x08000000L;
    private const uint GwOwner = 4;
    private const uint GaRootOwner = 3;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    private delegate int PropEnumProcEx(IntPtr hwnd, IntPtr lpszString, IntPtr hData, IntPtr dwData);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hwndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool fAltTab);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetProp(IntPtr hWnd, string lpString);

    [DllImport("user32.dll")]
    private static extern int EnumPropsEx(IntPtr hWnd, PropEnumProcEx lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    private static IntPtr GetWindowLongPtrCompat(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
