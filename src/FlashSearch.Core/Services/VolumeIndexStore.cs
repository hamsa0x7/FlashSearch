using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FlashSearch.Core.Services;

internal sealed class VolumeArenaState : IDisposable
{
    public VolumeArenaState(string volumeRoot, string volumeKey, string snapshotPath)
    {
        VolumeRoot = volumeRoot;
        VolumeKey = volumeKey;
        SnapshotPath = snapshotPath;
    }

    public string VolumeRoot { get; }
    public string VolumeKey { get; }
    public string SnapshotPath { get; }
    public SearchArena Arena { get; } = new();
    public Dictionary<string, uint> DirToRecordId { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IndexedPathLookup IndexedPaths { get; set; } = new();
    public bool SnapshotLookupsPending { get; set; }
    public volatile bool CheckSnapshotMatches;
    public SearchArena? StagingArena { get; set; }
    public Dictionary<string, uint>? StagingDirToRecordId { get; set; }
    public IndexedPathLookup? StagingIndexedPaths { get; set; }

    public void EnsureLookups()
    {
        if (!SnapshotLookupsPending)
        {
            return;
        }

        Arena.PopulateLookups(DirToRecordId, IndexedPaths);
        SnapshotLookupsPending = false;
    }

    public void CommitStaging()
    {
        if (StagingArena is null)
        {
            return;
        }

        Arena.SwapFrom(StagingArena);
        DirToRecordId.Clear();
        if (StagingDirToRecordId is not null)
        {
            foreach (var kv in StagingDirToRecordId)
            {
                DirToRecordId[kv.Key] = kv.Value;
            }
        }

        if (StagingIndexedPaths is not null)
        {
            IndexedPaths = StagingIndexedPaths;
        }

        SnapshotLookupsPending = false;
        CheckSnapshotMatches = false;

        StagingArena.Dispose();
        StagingArena = null;
        StagingDirToRecordId = null;
        StagingIndexedPaths = null;
    }

    public void DiscardStaging()
    {
        StagingArena?.Dispose();
        StagingArena = null;
        StagingDirToRecordId = null;
        StagingIndexedPaths = null;
    }

    public void Dispose()
    {
        DiscardStaging();
        Arena.Dispose();
    }
}

internal static class VolumeIdentity
{
    private const int MaxVolumeNameLength = 64;

    public static string NormalizeVolumeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
        {
            return full;
        }

        if (!root.EndsWith(Path.DirectorySeparatorChar))
        {
            root += Path.DirectorySeparatorChar;
        }

        return root;
    }

    public static bool IsVolumeConnected(string volumeRoot)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(volumeRoot))
            {
                return false;
            }

            if (volumeRoot.Length >= 2 && volumeRoot[1] == ':' && !volumeRoot.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var drive = new DriveInfo(volumeRoot);
                return drive.IsReady;
            }

            return Directory.Exists(volumeRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static string GetVolumeKey(string volumeRoot)
    {
        var normalized = NormalizeVolumeRoot(volumeRoot);
        if (OperatingSystem.IsWindows() && !normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var volumeName = new StringBuilder(MaxVolumeNameLength);
            if (GetVolumeNameForVolumeMountPoint(normalized, volumeName, MaxVolumeNameLength))
            {
                var guidPart = volumeName.ToString().Trim();
                var openBrace = guidPart.IndexOf('{');
                var closeBrace = guidPart.IndexOf('}');
                if (openBrace >= 0 && closeBrace > openBrace)
                {
                    return $"vol-{guidPart[(openBrace + 1)..closeBrace]}";
                }
            }

            if (GetVolumeInformation(normalized, null, 0, out var serial, out _, out _, null, 0) && serial != 0)
            {
                return $"ser-{serial:X8}";
            }
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ToUpperInvariant()));
        return $"path-{Convert.ToHexString(hash[..8]).ToLowerInvariant()}";
    }

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(
        string lpszVolumeMountPoint,
        StringBuilder lpszVolumeName,
        int cchBufferLength);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        int nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer,
        int nFileSystemNameSize);
}
