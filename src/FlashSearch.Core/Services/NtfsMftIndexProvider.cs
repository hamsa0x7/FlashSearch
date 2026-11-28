using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace FlashSearch.Core.Services;

/// <summary>
/// Read-only NTFS MFT enumeration adapted from Scicrop's MftReader (Apache-2.0).
/// This provider never creates or resizes a USN journal. It returns null when the existing
/// journal, volume access, or record format is unavailable so callers can use directory scanning.
/// </summary>
public sealed class NtfsMftIndexProvider
{
    private const uint FsctlQueryUsnJournal = 0x000900F4;
    private const uint FsctlEnumUsnData = 0x000900B3;
    private const uint FsctlReadUsnJournal = 0x000900BB;
    private const uint UsnReasonCatchUpMask = 0x00000100 | 0x00000200 | 0x00001000 | 0x00002000 | 0x00008000;
    private const uint UsnReasonFileDelete = 0x00000200;
    private const uint UsnReasonRenameOldName = 0x00001000;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int ErrorHandleEof = 38;
    private const int FileAttributeDirectory = 0x10;
    private const int UsnRecordV2HeaderSize = 60;
    private const int EnumerationBufferSize = 1024 * 1024;

    public static string? GetSupportedVolumeRoot(string root)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root);
            var volumeRoot = Path.GetPathRoot(fullRoot);
            if (volumeRoot is null || volumeRoot.Length != 3 || volumeRoot[1] != ':')
            {
                return null;
            }

            if (!string.Equals(new DriveInfo(volumeRoot).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var current = fullRoot;
            while (!PathsEqual(current, volumeRoot))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return null;
                }

                var parent = Directory.GetParent(current);
                if (parent is null)
                {
                    return null;
                }

                current = parent.FullName;
            }

            return volumeRoot;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           SecurityException or ArgumentException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    public IReadOnlyList<MftIndexedEntry>? TryIndexRoots(IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        if (roots.Count == 0)
        {
            return null;
        }

        var volumeRoot = GetSupportedVolumeRoot(roots[0]);
        if (volumeRoot is null || roots.Any(root => GetSupportedVolumeRoot(root) is not string rootVolume || !PathsEqual(rootVolume, volumeRoot)))
        {
            return null;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return EnumerateRoots(volumeRoot, roots, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           SecurityException or Win32Exception or NotSupportedException or
                                           ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private static IReadOnlyList<MftIndexedEntry> EnumerateRoots(
        string volumeRoot,
        IReadOnlyList<string> roots,
        CancellationToken cancellationToken)
    {
        var normalizedRoots = roots.Select(NormalizePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var volumeName = $"\\\\.\\{volumeRoot[..2]}";
        using var volumeHandle = CreateFileW(
            volumeName,
            GenericRead,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (volumeHandle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        var rootHandle = CreateFileW(
            volumeRoot,
            0,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero);
        using (rootHandle)
        {
            if (rootHandle.IsInvalid || !GetFileInformationByHandle(rootHandle, out var rootInformation))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var rootFileReference = ((ulong)rootInformation.FileIndexHigh << 32) | rootInformation.FileIndexLow;
            var journal = QueryUsnJournal(volumeHandle, cancellationToken);
            var directories = new Dictionary<ulong, MftDirectoryEntry>();
            var pendingFiles = new List<(ulong ParentFrn, string Name, FileAttributes Attributes)>();

            // Single-pass MFT enumeration: collect directories and buffer file records in one pass
            // instead of scanning the entire MFT twice or calling File.GetAttributes per file.
            EnumerateUsnRecords(volumeHandle, journal.NextUsn, cancellationToken, record =>
            {
                if ((record.Attributes & FileAttributeDirectory) != 0)
                {
                    var directory = new MftDirectoryEntry(record.FileReferenceNumber, record.ParentFileReferenceNumber,
                        record.Name, (FileAttributes)record.Attributes);
                    if (!directories.TryAdd(record.FileReferenceNumber, directory) &&
                        directories[record.FileReferenceNumber] != directory)
                    {
                        throw new NotSupportedException("The MFT contained conflicting directory records.");
                    }
                }
                else
                {
                    pendingFiles.Add((record.ParentFileReferenceNumber, record.Name, (FileAttributes)record.Attributes));
                }
            });

            var pathCache = BuildRootPathCache(volumeRoot, normalizedRoots, directories, rootFileReference, cancellationToken);

            var result = new List<MftIndexedEntry>(pendingFiles.Count + directories.Count);
            foreach (var directory in directories.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!pathCache.TryGetValue(directory.FileReferenceNumber, out var directoryPath) ||
                    normalizedRoots.Any(root => PathsEqual(root, directoryPath)) ||
                    !IsInsideAnyRoot(directoryPath, normalizedRoots))
                {
                    continue;
                }

                result.Add(new MftIndexedEntry(directoryPath, true, directory.Attributes));
            }

            foreach (var file in pendingFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!pathCache.TryGetValue(file.ParentFrn, out var parentPath))
                {
                    continue;
                }
                if (directories.TryGetValue(file.ParentFrn, out var parentDirectory) &&
                    (parentDirectory.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var fullPath = Path.Combine(parentPath, file.Name);
                if (IsInsideAnyRoot(fullPath, normalizedRoots))
                {
                    result.Add(new MftIndexedEntry(fullPath, false, file.Attributes));
                }
            }

            return result;
        }
    }

    private static Dictionary<ulong, string> BuildRootPathCache(
        string volumeRoot,
        IReadOnlyList<string> roots,
        IReadOnlyDictionary<ulong, MftDirectoryEntry> directories,
        ulong rootFileReference,
        CancellationToken cancellationToken)
    {
        var childrenByParent = new Dictionary<ulong, List<MftDirectoryEntry>>();
        foreach (var directory in directories.Values)
        {
            if (!childrenByParent.TryGetValue(directory.ParentFileReferenceNumber, out var children))
            {
                children = new List<MftDirectoryEntry>();
                childrenByParent.Add(directory.ParentFileReferenceNumber, children);
            }

            children.Add(directory);
        }

        var rootReferences = new Dictionary<ulong, string>();
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(volumeRoot, root);
            var currentReference = rootFileReference;
            if (relativePath != ".")
            {
                foreach (var segment in relativePath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!childrenByParent.TryGetValue(currentReference, out var children))
                    {
                        throw new NotSupportedException("A configured root was not present in the MFT snapshot.");
                    }

                    var child = children.FirstOrDefault(entry => string.Equals(entry.Name, segment, StringComparison.OrdinalIgnoreCase));
                    if (child is null)
                    {
                        throw new NotSupportedException("A configured root was not present in the MFT snapshot.");
                    }

                    currentReference = child.FileReferenceNumber;
                }
            }

            if (rootReferences.TryGetValue(currentReference, out var previousRoot) && !PathsEqual(previousRoot, root))
            {
                throw new NotSupportedException("Multiple configured roots resolve to conflicting MFT directory paths.");
            }

            rootReferences[currentReference] = root;
        }

        var pathCache = new Dictionary<ulong, string> { [rootFileReference] = volumeRoot };
        var pending = new Stack<(ulong FileReferenceNumber, string FullPath)>();
        foreach (var root in rootReferences)
        {
            if (root.Key == rootFileReference)
            {
                continue;
            }

            pathCache[root.Key] = root.Value;
            pending.Push((root.Key, root.Value));
        }

        if (rootReferences.ContainsKey(rootFileReference))
        {
            pending.Push((rootFileReference, volumeRoot));
        }

        var visited = new HashSet<ulong>();
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (parentReference, parentPath) = pending.Pop();
            if (!visited.Add(parentReference) || !childrenByParent.TryGetValue(parentReference, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                var childPath = Path.Combine(parentPath, child.Name);
                if (pathCache.TryGetValue(child.FileReferenceNumber, out var existingPath) && !PathsEqual(existingPath, childPath))
                {
                    throw new NotSupportedException("The MFT contained conflicting directory paths.");
                }

                pathCache[child.FileReferenceNumber] = childPath;
                if ((child.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    pending.Push((child.FileReferenceNumber, childPath));
                }
            }
        }

        foreach (var root in rootReferences.Values)
        {
            if (!pathCache.Values.Any(path => PathsEqual(path, root)))
            {
                throw new NotSupportedException("A configured root was not present in the MFT path map.");
            }
        }

        return pathCache;
    }

    private static UsnJournalData QueryUsnJournal(SafeFileHandle volumeHandle, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var outputSize = Marshal.SizeOf<UsnJournalData>();
        var outputBuffer = Marshal.AllocHGlobal(outputSize);
        try
        {
            if (!DeviceIoControl(volumeHandle, FsctlQueryUsnJournal, IntPtr.Zero, 0, outputBuffer,
                    (uint)outputSize, out var bytesReturned, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            if (bytesReturned < outputSize)
            {
                throw new IOException("The USN journal query returned an incomplete response.");
            }

            return Marshal.PtrToStructure<UsnJournalData>(outputBuffer);
        }
        finally
        {
            Marshal.FreeHGlobal(outputBuffer);
        }
    }

    private static void EnumerateUsnRecords(
        SafeFileHandle volumeHandle,
        long highUsn,
        CancellationToken cancellationToken,
        Action<UsnRecord> visit)
    {
        var inputBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<MftEnumData>());
        var outputBuffer = Marshal.AllocHGlobal(EnumerationBufferSize);
        try
        {
            ulong startFileReference = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var request = new MftEnumData(startFileReference, 0, highUsn);
                Marshal.StructureToPtr(request, inputBuffer, false);

                if (!DeviceIoControl(volumeHandle, FsctlEnumUsnData, inputBuffer,
                        (uint)Marshal.SizeOf<MftEnumData>(), outputBuffer, EnumerationBufferSize,
                        out var bytesReturned, IntPtr.Zero))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorHandleEof)
                    {
                        return;
                    }

                    throw new Win32Exception(error);
                }

                if (bytesReturned < sizeof(ulong))
                {
                    throw new IOException("The MFT enumeration returned an incomplete response.");
                }

                var nextStartReference = unchecked((ulong)Marshal.ReadInt64(outputBuffer));
                var offset = sizeof(ulong);
                var end = checked((int)bytesReturned);
                var recordCount = 0;
                while (offset < end)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var remaining = end - offset;
                    if (remaining < UsnRecordV2HeaderSize)
                    {
                        throw new IOException("The MFT enumeration contained a truncated USN record.");
                    }

                    var recordPointer = IntPtr.Add(outputBuffer, offset);
                    var recordLength = unchecked((ushort)Marshal.ReadInt16(recordPointer));
                    var majorVersion = unchecked((ushort)Marshal.ReadInt16(recordPointer, 4));
                    var minorVersion = unchecked((ushort)Marshal.ReadInt16(recordPointer, 6));
                    if (recordLength < UsnRecordV2HeaderSize || recordLength > remaining)
                    {
                        throw new IOException("The MFT enumeration contained an invalid USN record length.");
                    }

                    const int UsnRecordV3HeaderSize = 76;
                    if (majorVersion == 4)
                    {
                        // USN_RECORD_V4 tracks file extents without filenames; skip cleanly.
                        offset += recordLength;
                        continue;
                    }
                    bool isV2 = majorVersion == 2 && minorVersion == 0;
                    bool isV3 = majorVersion == 3 && minorVersion == 0;
                    if (!isV2 && !isV3)
                    {
                        throw new NotSupportedException($"USN record version {majorVersion}.{minorVersion} is not supported.");
                    }

                    int minHeaderSize = isV3 ? UsnRecordV3HeaderSize : UsnRecordV2HeaderSize;
                    if (recordLength < minHeaderSize)
                    {
                        throw new IOException("The MFT enumeration contained an invalid USN record length.");
                    }

                    int nameLenOffset = isV3 ? 72 : 56;
                    int nameOffOffset = isV3 ? 74 : 58;
                    int attrOffset = isV3 ? 68 : 52;
                    int parentFrnOffset = isV3 ? 24 : 16;

                    var fileNameLength = unchecked((ushort)Marshal.ReadInt16(recordPointer, nameLenOffset));
                    var fileNameOffset = unchecked((ushort)Marshal.ReadInt16(recordPointer, nameOffOffset));
                    if (fileNameLength == 0 || (fileNameLength & 1) != 0 || fileNameOffset < minHeaderSize ||
                        fileNameOffset + fileNameLength > recordLength)
                    {
                        throw new IOException("The MFT enumeration contained invalid filename bounds.");
                    }

                    var name = Marshal.PtrToStringUni(IntPtr.Add(recordPointer, fileNameOffset), fileNameLength / sizeof(char));
                    if (string.IsNullOrEmpty(name) || name is "." or "..")
                    {
                        throw new IOException("The MFT enumeration contained an invalid filename.");
                    }

                    visit(new UsnRecord(
                        unchecked((ulong)Marshal.ReadInt64(recordPointer, 8)),
                        unchecked((ulong)Marshal.ReadInt64(recordPointer, parentFrnOffset)),
                        unchecked((uint)Marshal.ReadInt32(recordPointer, attrOffset)),
                        name));

                    offset += recordLength;
                    recordCount++;
                }

                if (end == sizeof(ulong))
                {
                    return;
                }

                if (nextStartReference <= startFileReference || recordCount == 0)
                {
                    throw new IOException("MFT enumeration did not advance to the next file reference.");
                }

                startFileReference = nextStartReference;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(outputBuffer);
            Marshal.FreeHGlobal(inputBuffer);
        }
    }

    private static bool TryGetCurrentAttributes(string path, bool expectedDirectory, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return ((attributes & FileAttributes.Directory) != 0) == expectedDirectory;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            attributes = 0;
            return false;
        }
    }

    private static bool IsInsideAnyRoot(string path, IReadOnlyCollection<string> roots)
    {
        foreach (var root in roots)
        {
            if (PathsEqual(path, root) || path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 2 && trimmed[1] == ':' ? fullPath : trimmed;
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        IntPtr inputBuffer,
        uint inputBufferSize,
        IntPtr outputBuffer,
        uint outputBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct UsnJournalData
    {
        public ulong UsnJournalId;
        public long FirstUsn;
        public long NextUsn;
        public long LowestValidUsn;
        public long MaxUsn;
        public ulong MaximumSize;
        public ulong AllocationDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MftEnumData(ulong startFileReferenceNumber, long lowUsn, long highUsn)
    {
        public ulong StartFileReferenceNumber = startFileReferenceNumber;
        public long LowUsn = lowUsn;
        public long HighUsn = highUsn;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReadUsnJournalData
    {
        public long StartUsn;
        public uint ReasonMask;
        public uint ReturnOnlyOnClose;
        public ulong Timeout;
        public ulong BytesToWaitFor;
        public ulong UsnJournalId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    internal sealed record MftDirectoryEntry(ulong FileReferenceNumber, ulong ParentFileReferenceNumber, string Name, FileAttributes Attributes);
    private sealed record UsnRecord(ulong FileReferenceNumber, ulong ParentFileReferenceNumber, uint Attributes, string Name);

    public sealed record MftIndexedEntry(string FullPath, bool IsDirectory, FileAttributes Attributes);
    public sealed record UsnJournalCursor(ulong JournalId, long NextUsn);
    public sealed record UsnDeltaResult(
        UsnJournalCursor NewCursor,
        IReadOnlyList<string> PathsToRefresh,
        IReadOnlyList<string> PathsToRemove);

    public UsnJournalCursor? TryQueryUsnJournalCursor(string volumeRoot, CancellationToken cancellationToken)
    {
        try
        {
            var volumeName = $"\\\\.\\{volumeRoot[..2]}";
            using var volumeHandle = CreateFileW(volumeName, GenericRead, FileShareRead | FileShareWrite,
                IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (volumeHandle.IsInvalid)
            {
                return null;
            }

            var journal = QueryUsnJournal(volumeHandle, cancellationToken);
            return new UsnJournalCursor(journal.UsnJournalId, journal.NextUsn);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    public UsnDeltaResult? TryReadUsnDelta(
        string volumeRoot,
        IReadOnlyList<string> roots,
        UsnJournalCursor savedCursor,
        out string reason,
        CancellationToken cancellationToken)
    {
        reason = string.Empty;
        try
        {
            var volumeName = $"\\\\.\\{volumeRoot[..2]}";
            using var volumeHandle = CreateFileW(volumeName, GenericRead, FileShareRead | FileShareWrite,
                IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (volumeHandle.IsInvalid)
            {
                var err = Marshal.GetLastWin32Error();
                reason = err == 5
                    ? "USN journal access denied without elevation; reconciling folders"
                    : $"Volume handle unavailable (Win32 {err}); reconciling folders";
                return null;
            }

            var journal = QueryUsnJournal(volumeHandle, cancellationToken);
            if (journal.UsnJournalId != savedCursor.JournalId || savedCursor.NextUsn < journal.FirstUsn)
            {
                reason = "USN journal reset or wrapped; reconciling folders";
                return null;
            }

            if (savedCursor.NextUsn >= journal.NextUsn)
            {
                return new UsnDeltaResult(
                    new UsnJournalCursor(journal.UsnJournalId, journal.NextUsn),
                    Array.Empty<string>(),
                    Array.Empty<string>());
            }

            var normalizedRoots = roots.Select(NormalizePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var rootHandle = CreateFileW(volumeRoot, 0, FileShareRead | FileShareWrite,
                IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
            ulong rootFileReference;
            using (rootHandle)
            {
                if (rootHandle.IsInvalid || !GetFileInformationByHandle(rootHandle, out var rootInformation))
                {
                    reason = "Volume root handle unavailable; reconciling folders";
                    return null;
                }
                rootFileReference = ((ulong)rootInformation.FileIndexHigh << 32) | rootInformation.FileIndexLow;
            }

            var directories = new Dictionary<ulong, MftDirectoryEntry>();
            EnumerateUsnRecords(volumeHandle, journal.NextUsn, cancellationToken, record =>
            {
                if ((record.Attributes & FileAttributeDirectory) != 0)
                {
                    directories[record.FileReferenceNumber] = new MftDirectoryEntry(
                        record.FileReferenceNumber, record.ParentFileReferenceNumber, record.Name, (FileAttributes)record.Attributes);
                }
            });

            var pathCache = BuildRootPathCache(volumeRoot, normalizedRoots, directories, rootFileReference, cancellationToken);
            var toRefresh = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var toRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var readData = new ReadUsnJournalData
            {
                StartUsn = savedCursor.NextUsn,
                ReasonMask = UsnReasonCatchUpMask,
                ReturnOnlyOnClose = 0,
                Timeout = 0,
                BytesToWaitFor = 0,
                UsnJournalId = savedCursor.JournalId
            };

            var inputSize = Marshal.SizeOf<ReadUsnJournalData>();
            var inputBuffer = Marshal.AllocHGlobal(inputSize);
            var outputBuffer = Marshal.AllocHGlobal(EnumerationBufferSize);
            long currentUsn = savedCursor.NextUsn;
            try
            {
                while (currentUsn < journal.NextUsn)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readData.StartUsn = currentUsn;
                    Marshal.StructureToPtr(readData, inputBuffer, false);
                    if (!DeviceIoControl(volumeHandle, FsctlReadUsnJournal, inputBuffer, (uint)inputSize,
                            outputBuffer, EnumerationBufferSize, out var bytesReturned, IntPtr.Zero))
                    {
                        var err = Marshal.GetLastWin32Error();
                        if (err == ErrorHandleEof)
                        {
                            break;
                        }
                        throw new Win32Exception(err);
                    }

                    if (bytesReturned <= sizeof(long))
                    {
                        break;
                    }

                    var nextUsn = Marshal.ReadInt64(outputBuffer);
                    var offset = sizeof(long);
                    while (offset + UsnRecordV2HeaderSize <= bytesReturned)
                    {
                        var recordLength = Marshal.ReadInt32(outputBuffer, offset);
                        if (recordLength < UsnRecordV2HeaderSize || offset + recordLength > bytesReturned)
                        {
                            break;
                        }

                        var majorVersion = Marshal.ReadInt16(outputBuffer, offset + 4);
                        if (majorVersion == 2)
                        {
                            var parentFrn = (ulong)Marshal.ReadInt64(outputBuffer, offset + 16);
                            var usnReason = (uint)Marshal.ReadInt32(outputBuffer, offset + 40);
                            var fileNameLength = (ushort)Marshal.ReadInt16(outputBuffer, offset + 56);
                            var fileNameOffset = (ushort)Marshal.ReadInt16(outputBuffer, offset + 58);
                            if (fileNameLength > 0 && (fileNameLength & 1) == 0 &&
                                fileNameOffset >= UsnRecordV2HeaderSize &&
                                fileNameOffset + fileNameLength <= recordLength &&
                                pathCache.TryGetValue(parentFrn, out var parentPath))
                            {
                                var name = Marshal.PtrToStringUni(outputBuffer + offset + fileNameOffset, fileNameLength / 2);
                                if (string.IsNullOrEmpty(name) || name is "." or "..")
                                {
                                    offset += recordLength;
                                    continue;
                                }
                                var fullPath = Path.Combine(parentPath, name);
                                if (IsInsideAnyRoot(fullPath, normalizedRoots))
                                {
                                    if ((usnReason & (UsnReasonFileDelete | UsnReasonRenameOldName)) != 0)
                                    {
                                        toRemove.Add(fullPath);
                                    }
                                    else
                                    {
                                        toRefresh.Add(fullPath);
                                    }
                                }
                            }
                        }

                        offset += recordLength;
                    }

                    if (nextUsn <= currentUsn)
                    {
                        break;
                    }
                    currentUsn = nextUsn;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inputBuffer);
                Marshal.FreeHGlobal(outputBuffer);
            }

            return new UsnDeltaResult(
                new UsnJournalCursor(journal.UsnJournalId, journal.NextUsn),
                toRefresh.ToArray(),
                toRemove.ToArray());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or Win32Exception or NotSupportedException)
        {
            reason = $"USN journal read failed ({ex.Message}); reconciling folders";
            return null;
        }
    }

    /// <summary>
    /// Opens a persistent live USN journal session for a volume, caching its directory FRN map once
    /// so subsequent PollDelta calls run in O(delta records) without MFT re-enumeration.
    /// </summary>
    public LiveUsnVolumeSession? TryOpenLiveUsnSession(
        string volumeRoot,
        IReadOnlyList<string> roots,
        UsnJournalCursor? startCursor = null)
    {
        if (string.IsNullOrWhiteSpace(volumeRoot) || volumeRoot.Length < 2) return null;

        try
        {
            var volumeName = $"\\\\.\\{volumeRoot[..2]}";
            var volumeHandle = CreateFileW(volumeName, GenericRead, FileShareRead | FileShareWrite,
                IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (volumeHandle.IsInvalid)
            {
                volumeHandle.Dispose();
                return null;
            }

            try
            {
                var journal = QueryUsnJournal(volumeHandle, CancellationToken.None);
                var cursor = startCursor is { } saved &&
                             saved.JournalId == journal.UsnJournalId &&
                             saved.NextUsn >= journal.FirstUsn
                    ? saved
                    : new UsnJournalCursor(journal.UsnJournalId, journal.NextUsn);

                var normalizedRoots = roots.Select(NormalizePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var rootHandle = CreateFileW(volumeRoot, 0, FileShareRead | FileShareWrite,
                    IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
                ulong rootFileReference;
                using (rootHandle)
                {
                    if (rootHandle.IsInvalid || !GetFileInformationByHandle(rootHandle, out var rootInfo))
                    {
                        volumeHandle.Dispose();
                        return null;
                    }
                    rootFileReference = ((ulong)rootInfo.FileIndexHigh << 32) | rootInfo.FileIndexLow;
                }

                var directories = new Dictionary<ulong, MftDirectoryEntry>();
                EnumerateUsnRecords(volumeHandle, journal.NextUsn, CancellationToken.None, record =>
                {
                    if ((record.Attributes & FileAttributeDirectory) != 0)
                    {
                        directories[record.FileReferenceNumber] = new MftDirectoryEntry(
                            record.FileReferenceNumber, record.ParentFileReferenceNumber, record.Name, (FileAttributes)record.Attributes);
                    }
                });

                var pathCache = BuildRootPathCache(volumeRoot, normalizedRoots, directories, rootFileReference, CancellationToken.None);
                return new LiveUsnVolumeSession(volumeRoot, volumeHandle, normalizedRoots, directories, pathCache, cursor);
            }
            catch
            {
                volumeHandle.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    public sealed class LiveUsnVolumeSession : IDisposable
    {
        private readonly string _volumeRoot;
        private readonly SafeFileHandle _volumeHandle;
        private readonly string[] _normalizedRoots;
        private readonly Dictionary<ulong, MftDirectoryEntry> _directories;
        private readonly Dictionary<ulong, string> _pathCache;
        private UsnJournalCursor _cursor;
        private bool _disposed;

        internal LiveUsnVolumeSession(
            string volumeRoot,
            SafeFileHandle volumeHandle,
            string[] normalizedRoots,
            Dictionary<ulong, MftDirectoryEntry> directories,
            Dictionary<ulong, string> pathCache,
            UsnJournalCursor cursor)
        {
            _volumeRoot = volumeRoot;
            _volumeHandle = volumeHandle;
            _normalizedRoots = normalizedRoots;
            _directories = directories;
            _pathCache = pathCache;
            _cursor = cursor;
        }

        public string VolumeRoot => _volumeRoot;
        public UsnJournalCursor Cursor => _cursor;

        public UsnDeltaResult? PollDelta(CancellationToken cancellationToken, out bool journalReset)
        {
            journalReset = false;
            if (_disposed || _volumeHandle.IsInvalid) return null;

            var journal = QueryUsnJournal(_volumeHandle, cancellationToken);
            if (journal.UsnJournalId != _cursor.JournalId || _cursor.NextUsn < journal.FirstUsn)
            {
                journalReset = true;
                return null;
            }

            if (_cursor.NextUsn >= journal.NextUsn)
            {
                return new UsnDeltaResult(_cursor, Array.Empty<string>(), Array.Empty<string>());
            }

            var toRefresh = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var toRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var readData = new ReadUsnJournalData
            {
                StartUsn = _cursor.NextUsn,
                ReasonMask = UsnReasonCatchUpMask,
                ReturnOnlyOnClose = 0,
                Timeout = 0,
                BytesToWaitFor = 0,
                UsnJournalId = _cursor.JournalId
            };

            var inputSize = Marshal.SizeOf<ReadUsnJournalData>();
            var inputBuffer = Marshal.AllocHGlobal(inputSize);
            var outputBuffer = Marshal.AllocHGlobal(EnumerationBufferSize);
            long currentUsn = _cursor.NextUsn;
            try
            {
                while (currentUsn < journal.NextUsn)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readData.StartUsn = currentUsn;
                    Marshal.StructureToPtr(readData, inputBuffer, false);
                    if (!DeviceIoControl(_volumeHandle, FsctlReadUsnJournal, inputBuffer, (uint)inputSize,
                            outputBuffer, EnumerationBufferSize, out var bytesReturned, IntPtr.Zero))
                    {
                        var err = Marshal.GetLastWin32Error();
                        if (err == ErrorHandleEof) break;
                        throw new Win32Exception(err);
                    }

                    if (bytesReturned <= sizeof(long)) break;

                    var nextUsn = Marshal.ReadInt64(outputBuffer);
                    var offset = sizeof(long);
                    while (offset + UsnRecordV2HeaderSize <= bytesReturned)
                    {
                        var recordLength = Marshal.ReadInt32(outputBuffer, offset);
                        if (recordLength < UsnRecordV2HeaderSize || offset + recordLength > bytesReturned) break;

                        var majorVersion = Marshal.ReadInt16(outputBuffer, offset + 4);
                        if (majorVersion == 2)
                        {
                            var frn = (ulong)Marshal.ReadInt64(outputBuffer, offset + 8);
                            var parentFrn = (ulong)Marshal.ReadInt64(outputBuffer, offset + 16);
                            var usnReason = (uint)Marshal.ReadInt32(outputBuffer, offset + 40);
                            var fileAttrs = (uint)Marshal.ReadInt32(outputBuffer, offset + 52);
                            var fileNameLength = (ushort)Marshal.ReadInt16(outputBuffer, offset + 56);
                            var fileNameOffset = (ushort)Marshal.ReadInt16(outputBuffer, offset + 58);

                            if (fileNameLength > 0 && (fileNameLength & 1) == 0 &&
                                fileNameOffset >= UsnRecordV2HeaderSize &&
                                fileNameOffset + fileNameLength <= recordLength &&
                                _pathCache.TryGetValue(parentFrn, out var parentPath))
                            {
                                var name = Marshal.PtrToStringUni(outputBuffer + offset + fileNameOffset, fileNameLength / 2);
                                if (!string.IsNullOrEmpty(name) && name is not ("." or ".."))
                                {
                                    var fullPath = Path.Combine(parentPath, name);
                                    if ((fileAttrs & FileAttributeDirectory) != 0)
                                    {
                                        if ((usnReason & (UsnReasonFileDelete | UsnReasonRenameOldName)) != 0)
                                        {
                                            _directories.Remove(frn);
                                            _pathCache.Remove(frn);
                                        }
                                        else
                                        {
                                            _directories[frn] = new MftDirectoryEntry(frn, parentFrn, name, (FileAttributes)fileAttrs);
                                            _pathCache[frn] = fullPath;
                                        }
                                    }

                                    if (IsInsideAnyRoot(fullPath, _normalizedRoots))
                                    {
                                        if ((usnReason & (UsnReasonFileDelete | UsnReasonRenameOldName)) != 0)
                                            toRemove.Add(fullPath);
                                        else
                                            toRefresh.Add(fullPath);
                                    }
                                }
                            }
                        }

                        offset += recordLength;
                    }

                    if (nextUsn <= currentUsn) break;
                    currentUsn = nextUsn;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(inputBuffer);
                Marshal.FreeHGlobal(outputBuffer);
            }

            _cursor = new UsnJournalCursor(journal.UsnJournalId, journal.NextUsn);
            return new UsnDeltaResult(_cursor, toRefresh.ToArray(), toRemove.ToArray());
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _volumeHandle.Dispose();
        }
    }
}
