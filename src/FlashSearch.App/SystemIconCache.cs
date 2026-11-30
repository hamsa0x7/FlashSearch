using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FlashSearch.App;

/// <summary>
/// Thread-safe SHGetFileInfoW system icon cache with frozen ImageSource instances
/// and deterministic DestroyIcon cleanup (adapted from MIT Windows shell icon patterns).
/// </summary>
public static class SystemIconCache
{
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiSmallIcon = 0x000000001;
    private const uint ShgfiUseFileAttributes = 0x000000010;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileAttributeDirectory = 0x00000010;

    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        ref ShFileInfo psfi,
        uint cbFileInfo,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static ImageSource? GetIconForItem(string path, bool isDirectory)
    {
        string key = isDirectory
            ? "__DIR__"
            : Path.GetExtension(path);

        if (string.IsNullOrEmpty(key))
        {
            key = "__FILE__";
        }

        // Executables and shortcuts can have unique embedded icons per path
        if (!isDirectory && (key.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                             key.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                             key.Equals(".ico", StringComparison.OrdinalIgnoreCase)))
        {
            key = path;
        }

        return Cache.GetOrAdd(key, _ => ExtractIcon(path, isDirectory));
    }

    private static ImageSource? ExtractIcon(string path, bool isDirectory)
    {
        var shfi = new ShFileInfo();
        uint attrs = isDirectory ? FileAttributeDirectory : FileAttributeNormal;
        uint flags = ShgfiIcon | ShgfiSmallIcon | ShgfiUseFileAttributes;

        string target = isDirectory
            ? "folder"
            : string.IsNullOrEmpty(Path.GetExtension(path)) ? "file" : path;

        IntPtr result = SHGetFileInfoW(target, attrs, ref shfi, (uint)Marshal.SizeOf<ShFileInfo>(), flags);
        if (result == IntPtr.Zero || shfi.hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(
                shfi.hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            _ = DestroyIcon(shfi.hIcon);
        }
    }
}
