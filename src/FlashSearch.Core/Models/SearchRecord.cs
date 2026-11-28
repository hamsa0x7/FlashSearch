using System;
using System.Runtime.InteropServices;

namespace FlashSearch.Core.Models;

/// <summary>
/// High-density, unmanaged 16-byte search record representing an indexed file or directory.
/// Uses a parent-pointer model (storing ParentId instead of full path string) to achieve
/// sub-45MB memory footprint per 1,000,000 indexed files.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SearchRecord
{
    public uint ParentId;     // Index to parent directory record (uint.MaxValue for volume root)
    public uint NameOffset;   // Byte offset in unmanaged UTF-8 Name Heap
    public ushort NameLen;    // Length of filename in UTF-8 bytes
    public ushort Flags;      // Bit flags (directory, cloud, category, large size)
    public uint SizeCompact;  // Compact size in bytes (or KB if FlagLargeSize set)

    public const uint RootParentId = uint.MaxValue;

    public const ushort FlagDirectory = 0x0001;
    public const ushort FlagCloudOnly = 0x0002;
    public const ushort FlagReparsePoint = 0x0004;
    public const ushort FlagHidden = 0x0008;
    public const ushort FlagLargeSize = 0x0010;
    public const ushort FlagHasDiacritics = 0x0020;
    public const ushort FlagCategoryMask = 0x01C0; // 3 bits for FileCategory
    public const int FlagCategoryShift = 6;
    public const ushort FlagRemoved = 0x0200;

    public readonly bool IsDirectory => (Flags & FlagDirectory) != 0;
    public readonly bool IsCloudOnly => (Flags & FlagCloudOnly) != 0;
    public readonly bool IsReparsePoint => (Flags & FlagReparsePoint) != 0;
    public readonly bool IsHidden => (Flags & FlagHidden) != 0;
    public readonly bool HasDiacritics => (Flags & FlagHasDiacritics) != 0;
    public readonly bool IsRemoved => (Flags & FlagRemoved) != 0;
    
    public readonly FileCategory Category => (FileCategory)((Flags & FlagCategoryMask) >> FlagCategoryShift);

    public readonly long GetSizeBytes()
    {
        if (IsDirectory) return 0;
        if ((Flags & FlagLargeSize) != 0)
        {
            return (long)SizeCompact * 1024L;
        }
        return SizeCompact;
    }

    public static ushort BuildFlags(
        bool isDirectory,
        bool isCloudOnly,
        bool isReparsePoint,
        bool isHidden,
        FileCategory category,
        bool hasDiacritics = false,
        bool isLargeSize = false)
    {
        ushort flags = 0;
        if (isDirectory) flags |= FlagDirectory;
        if (isCloudOnly) flags |= FlagCloudOnly;
        if (isReparsePoint) flags |= FlagReparsePoint;
        if (isHidden) flags |= FlagHidden;
        if (hasDiacritics) flags |= FlagHasDiacritics;
        if (isLargeSize) flags |= FlagLargeSize;
        flags |= (ushort)(((int)category & 0x07) << FlagCategoryShift);
        return flags;
    }
}
