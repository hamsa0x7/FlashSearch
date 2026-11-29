using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;

namespace FlashSearch.App;

internal static class NativeShellContextMenu
{
    private static readonly Guid ShellFolderId = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid ContextMenuId = new("000214E4-0000-0000-C000-000000000046");
    private const uint MenuCommandFirst = 1;
    private const uint MenuCommandLast = 0x7FFF;
    private const uint MenuFlags = 0x00000000;
    private const uint CmfExtendedVerbs = 0x00000100;
    private const uint TrackRightButton = 0x0002;
    private const uint TrackReturnCommand = 0x0100;
    private const int WmInitMenuPopup = 0x0117;
    private const int WmDrawItem = 0x002B;
    private const int WmMeasureItem = 0x002C;
    private const int WmMenuChar = 0x0120;
    private static readonly TimeSpan ShellComCallTimeoutBudget = TimeSpan.FromSeconds(3);

    public static bool TryShow(IntPtr owner, string path, bool extendedVerbs = false)
        => TryShow(owner, new[] { path }, extendedVerbs);

    public static bool TryShow(IntPtr owner, IReadOnlyList<string> paths, bool extendedVerbs = false)
    {
        if (paths.Count == 0)
        {
            return false;
        }

        var itemIdLists = new List<IntPtr>();
        var parentFolders = new List<IShellFolder>();
        var childIdLists = new List<IntPtr>();
        IntPtr menu = IntPtr.Zero;
        IContextMenu? contextMenu = null;
        HwndSource? source = null;
        HwndSourceHook? hook = null;
        try
        {
            var parentIdentity = IntPtr.Zero;
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (SHParseDisplayName(path, IntPtr.Zero, out var pidl, 0, out _) < 0 || pidl == IntPtr.Zero)
                {
                    if (childIdLists.Count == 0) return false;
                    continue;
                }

                var shellFolderId = ShellFolderId;
                if (SHBindToParent(pidl, ref shellFolderId, out var pf, out var childPidl) < 0 ||
                    pf is null || childPidl == IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(pidl);
                    if (childIdLists.Count == 0) return false;
                    continue;
                }

                if (parentIdentity == IntPtr.Zero)
                {
                    parentIdentity = Marshal.GetIUnknownForObject(pf);
                }
                else
                {
                    var currentIdentity = Marshal.GetIUnknownForObject(pf);
                    var sameParent = currentIdentity == parentIdentity;
                    Marshal.Release(currentIdentity);
                    if (!sameParent)
                    {
                        ReleaseComObject(pf);
                        Marshal.FreeCoTaskMem(pidl);
                        continue;
                    }
                }

                itemIdLists.Add(pidl);
                parentFolders.Add(pf);
                childIdLists.Add(childPidl);
            }

            if (parentIdentity != IntPtr.Zero)
            {
                Marshal.Release(parentIdentity);
            }

            if (parentFolders.Count == 0 || childIdLists.Count == 0)
            {
                return false;
            }

            var contextMenuId = ContextMenuId;
            if (parentFolders[0].GetUIObjectOf(owner, (uint)childIdLists.Count, childIdLists.ToArray(), ref contextMenuId, IntPtr.Zero, out contextMenu) < 0 || contextMenu is null)
            {
                return false;
            }

            menu = CreatePopupMenu();
            if (menu == IntPtr.Zero)
            {
                return false;
            }

            uint queryFlags = MenuFlags | (extendedVerbs ? CmfExtendedVerbs : 0u);
            int queryResult;
            using (new ShellComCallTimeout(ShellComCallTimeoutBudget))
            {
                queryResult = contextMenu.QueryContextMenu(menu, 0, MenuCommandFirst, MenuCommandLast, queryFlags);
            }

            if (queryResult < 0)
            {
                return false;
            }

            source = HwndSource.FromHwnd(owner);
            if (source is not null)
            {
                hook = (IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (message is WmInitMenuPopup or WmDrawItem or WmMeasureItem or WmMenuChar)
                    {
                        using var callTimeout = new ShellComCallTimeout(ShellComCallTimeoutBudget);
                        if (contextMenu is IContextMenu3 extendedMenu && extendedMenu.HandleMenuMsg2((uint)message, wParam, lParam, out var result) == 0)
                        {
                            handled = true;
                            return result;
                        }

                        if (contextMenu is IContextMenu2 menu2 && menu2.HandleMenuMsg((uint)message, wParam, lParam) == 0)
                        {
                            handled = true;
                        }
                    }

                    return IntPtr.Zero;
                };
                source.AddHook(hook);
            }

            _ = SetForegroundWindow(owner);
            _ = GetCursorPos(out var cursor);
            var selectedCommand = TrackPopupMenuEx(menu, TrackRightButton | TrackReturnCommand,
                cursor.X, cursor.Y, owner, IntPtr.Zero);
            if (selectedCommand >= MenuCommandFirst)
            {
                var invokeInfo = new ContextMenuInvokeInfo
                {
                    Size = (uint)Marshal.SizeOf<ContextMenuInvokeInfo>(),
                    Window = owner,
                    Verb = new IntPtr(selectedCommand - MenuCommandFirst),
                    ShowCommand = 1
                };
                _ = contextMenu.InvokeCommand(ref invokeInfo);
            }

            return true;
        }
        catch (Exception exception) when (exception is InvalidCastException or ArgumentException or ExternalException)
        {
            return false;
        }
        finally
        {
            if (source is not null && hook is not null)
            {
                source.RemoveHook(hook);
            }

            if (menu != IntPtr.Zero) _ = DestroyMenu(menu);
            foreach (var pidl in itemIdLists)
            {
                if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
            }
            ReleaseComObject(contextMenu);
            foreach (var pf in parentFolders)
            {
                ReleaseComObject(pf);
            }
        }
    }

    public static bool TryInvokeVerb(IntPtr owner, string path, string canonicalVerb)
        => TryInvokeVerb(owner, new[] { path }, canonicalVerb);

    public static bool TryInvokeVerb(IntPtr owner, IReadOnlyList<string> paths, string canonicalVerb)
    {
        var itemIdLists = new List<IntPtr>();
        var parentFolders = new List<IShellFolder>();
        var childIdLists = new List<IntPtr>();
        IntPtr menu = IntPtr.Zero;
        IContextMenu? contextMenu = null;
        try
        {
            if (paths.Count == 0)
            {
                return false;
            }

            var parentIdentity = IntPtr.Zero;
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var itemIdList = IntPtr.Zero;
                if (SHParseDisplayName(path, IntPtr.Zero, out itemIdList, 0, out _) < 0 || itemIdList == IntPtr.Zero)
                {
                    return false;
                }

                itemIdLists.Add(itemIdList);
                var shellFolderId = ShellFolderId;
                if (SHBindToParent(itemIdList, ref shellFolderId, out var parentFolder, out var childIdList) < 0 ||
                    parentFolder is null || childIdList == IntPtr.Zero)
                {
                    return false;
                }

                parentFolders.Add(parentFolder);
                childIdLists.Add(childIdList);
                var identity = Marshal.GetIUnknownForObject(parentFolder);
                try
                {
                    if (parentIdentity == IntPtr.Zero) parentIdentity = identity;
                    else if (parentIdentity != identity) return false;
                }
                finally
                {
                    Marshal.Release(identity);
                }
            }

            var commonParent = parentFolders[0];
            var contextMenuId = ContextMenuId;
            if (commonParent.GetUIObjectOf(owner, (uint)childIdLists.Count, childIdLists.ToArray(),
                    ref contextMenuId, IntPtr.Zero, out contextMenu) < 0 || contextMenu is null)
            {
                return false;
            }

            menu = CreatePopupMenu();
            if (menu == IntPtr.Zero)
            {
                return false;
            }

            int queryResult;
            using (new ShellComCallTimeout(ShellComCallTimeoutBudget))
            {
                queryResult = contextMenu.QueryContextMenu(menu, 0, MenuCommandFirst, MenuCommandLast, MenuFlags);
            }

            if (queryResult < 0)
            {
                return false;
            }

            var commandCount = unchecked((uint)queryResult & 0xFFFF);
            for (uint command = 0; command < commandCount; command++)
            {
                if (command > 5000)
                {
                    break;
                }

                var verb = new StringBuilder(260);
                int commandStringResult;
                using (new ShellComCallTimeout(ShellComCallTimeoutBudget))
                {
                    commandStringResult = contextMenu.GetCommandString(new UIntPtr(command), 4, IntPtr.Zero, verb, (uint)verb.Capacity);
                }

                if (commandStringResult != 0 ||
                    !string.Equals(verb.ToString(), canonicalVerb, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var invokeInfo = new ContextMenuInvokeInfo
                {
                    Size = (uint)Marshal.SizeOf<ContextMenuInvokeInfo>(),
                    Window = owner,
                    Verb = new IntPtr(command),
                    ShowCommand = 1
                };
                return contextMenu.InvokeCommand(ref invokeInfo) >= 0;
            }

            return false;
        }
        catch (Exception exception) when (exception is InvalidCastException or ArgumentException or ExternalException)
        {
            return false;
        }
        finally
        {
            if (menu != IntPtr.Zero) _ = DestroyMenu(menu);
            foreach (var itemIdList in itemIdLists)
            {
                if (itemIdList != IntPtr.Zero) Marshal.FreeCoTaskMem(itemIdList);
            }
            ReleaseComObject(contextMenu);
            foreach (var parentFolder in parentFolders) ReleaseComObject(parentFolder);
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            _ = Marshal.ReleaseComObject(value);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ContextMenuInvokeInfo
    {
        public uint Size;
        public uint Mask;
        public IntPtr Window;
        public IntPtr Verb;
        public IntPtr Parameters;
        public IntPtr Directory;
        public int ShowCommand;
        public uint HotKey;
        public IntPtr Icon;
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr owner, IntPtr bindContext, [MarshalAs(UnmanagedType.LPWStr)] string displayName, ref uint eaten, out IntPtr itemIdList, ref uint attributes);
        [PreserveSig] int EnumObjects(IntPtr owner, uint flags, out IntPtr enumerator);
        [PreserveSig] int BindToObject(IntPtr itemIdList, IntPtr bindContext, ref Guid interfaceId, out IntPtr value);
        [PreserveSig] int BindToStorage(IntPtr itemIdList, IntPtr bindContext, ref Guid interfaceId, out IntPtr value);
        [PreserveSig] int CompareIDs(IntPtr parameter, IntPtr first, IntPtr second);
        [PreserveSig] int CreateViewObject(IntPtr owner, ref Guid interfaceId, out IntPtr value);
        [PreserveSig] int GetAttributesOf(uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] itemIdLists, ref uint attributes);
        [PreserveSig] int GetUIObjectOf(IntPtr owner, uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] itemIdLists, ref Guid interfaceId, IntPtr reserved, out IContextMenu contextMenu);
        [PreserveSig] int GetDisplayNameOf(IntPtr itemIdList, uint flags, IntPtr name);
        [PreserveSig] int SetNameOf(IntPtr owner, IntPtr itemIdList, [MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, out IntPtr renamedItemIdList);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint indexMenu, uint idCommandFirst, uint idCommandLast, uint flags);
        [PreserveSig] int InvokeCommand(ref ContextMenuInvokeInfo commandInfo);
        [PreserveSig] int GetCommandString(UIntPtr commandOffset, uint type, IntPtr reserved, StringBuilder name, uint maxCount);
    }

    [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint indexMenu, uint idCommandFirst, uint idCommandLast, uint flags);
        [PreserveSig] int InvokeCommand(ref ContextMenuInvokeInfo commandInfo);
        [PreserveSig] int GetCommandString(UIntPtr commandOffset, uint type, IntPtr reserved, StringBuilder name, uint maxCount);
        [PreserveSig] int HandleMenuMsg(uint message, IntPtr wParam, IntPtr lParam);
    }

    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint indexMenu, uint idCommandFirst, uint idCommandLast, uint flags);
        [PreserveSig] int InvokeCommand(ref ContextMenuInvokeInfo commandInfo);
        [PreserveSig] int GetCommandString(UIntPtr commandOffset, uint type, IntPtr reserved, StringBuilder name, uint maxCount);
        [PreserveSig] int HandleMenuMsg(uint message, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int HandleMenuMsg2(uint message, IntPtr wParam, IntPtr lParam, out IntPtr result);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHParseDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr bindContext,
        out IntPtr itemIdList, uint attributesIn, out uint attributesOut);

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHBindToParent(IntPtr itemIdList, ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IShellFolder parent, out IntPtr childIdList);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
}
