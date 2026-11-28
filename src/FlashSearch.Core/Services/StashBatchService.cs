using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Services;

public enum StashItemStatus
{
    Ready,
    Missing,
    CloudOnly,
    AccessDenied,
    ReparsePoint
}

public sealed record StashPreflightEntry(
    string Name,
    string FullPath,
    long SizeBytes,
    StashItemStatus Status,
    bool HasDuplicateName);

public sealed record StashPreflightReport(
    int TotalItems,
    int ReadyCount,
    int MissingCount,
    int CloudOnlyCount,
    int AccessDeniedCount,
    int DuplicateNameCount,
    long TotalBytes,
    IReadOnlyList<StashPreflightEntry> Entries)
{
    public string Summary =>
        $"Preflight: {ReadyCount}/{TotalItems} ready ({SearchResultItem.FormatFileSize(TotalBytes)})" +
        (DuplicateNameCount > 0 ? $" · {DuplicateNameCount} duplicate name(s)" : string.Empty) +
        (CloudOnlyCount > 0 ? $" · {CloudOnlyCount} cloud-only" : string.Empty) +
        (MissingCount > 0 ? $" · {MissingCount} missing" : string.Empty) +
        (AccessDeniedCount > 0 ? $" · {AccessDeniedCount} denied" : string.Empty);
}

public sealed record StashHistorySnapshot(
    string Id,
    DateTime SavedUtc,
    string Label,
    IReadOnlyList<StashedItem> Items);

/// <summary>
/// Provides batch preflight validation, JSON/CSV manifest export, and restorable stash history.
/// </summary>
public static class StashBatchService
{
    private const FileAttributes CloudDehydratedMask =
        FileAttributes.Offline |
        (FileAttributes)0x00040000 | // FILE_ATTRIBUTE_RECALL_ON_OPEN
        (FileAttributes)0x00400000;  // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

    public static StashPreflightReport RunPreflight(
        IEnumerable<StashedItem> items,
        AclSecurityChecker? aclChecker = null)
    {
        aclChecker ??= new AclSecurityChecker();
        var itemList = items.ToList();
        var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in itemList)
        {
            nameCounts[item.Name] = nameCounts.GetValueOrDefault(item.Name) + 1;
        }

        int ready = 0, missing = 0, cloudOnly = 0, denied = 0, duplicates = 0;
        long totalBytes = 0;
        var entries = new List<StashPreflightEntry>(itemList.Count);

        foreach (var item in itemList)
        {
            bool hasDup = nameCounts.GetValueOrDefault(item.Name) > 1;
            if (hasDup) duplicates++;

            StashItemStatus status;
            long size = item.SizeBytes;

            if (string.IsNullOrWhiteSpace(item.FullPath) ||
                (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath)))
            {
                status = StashItemStatus.Missing;
                missing++;
            }
            else if (!aclChecker.CanCurrentUserAccess(item.FullPath))
            {
                status = StashItemStatus.AccessDenied;
                denied++;
            }
            else
            {
                try
                {
                    var attrs = File.GetAttributes(item.FullPath);
                    if ((attrs & CloudDehydratedMask) != 0)
                    {
                        status = StashItemStatus.CloudOnly;
                        cloudOnly++;
                    }
                    else if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        status = StashItemStatus.ReparsePoint;
                        ready++;
                    }
                    else
                    {
                        status = StashItemStatus.Ready;
                        if ((attrs & FileAttributes.Directory) == 0 && size == 0)
                        {
                            size = new FileInfo(item.FullPath).Length;
                        }
                        totalBytes += size;
                        ready++;
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
                {
                    status = StashItemStatus.AccessDenied;
                    denied++;
                }
                catch (IOException)
                {
                    status = StashItemStatus.Missing;
                    missing++;
                }
            }

            entries.Add(new StashPreflightEntry(item.Name, item.FullPath, size, status, hasDup));
        }

        return new StashPreflightReport(
            itemList.Count,
            ready,
            missing,
            cloudOnly,
            denied,
            duplicates,
            totalBytes,
            entries);
    }

    public static void ExportManifest(
        string filePath,
        IEnumerable<StashedItem> items,
        AclSecurityChecker? aclChecker = null)
    {
        var list = items.ToList();
        var preflight = RunPreflight(list, aclChecker);
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (filePath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new StringBuilder();
            sb.AppendLine("Name,FullPath,SizeBytes,Status,DuplicateName");
            foreach (var entry in preflight.Entries)
            {
                sb.AppendLine(
                    $"\"{EscapeCsv(entry.Name)}\",\"{EscapeCsv(entry.FullPath)}\",{entry.SizeBytes},{entry.Status},{entry.HasDuplicateName}");
            }
            File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
            return;
        }

        var payload = new
        {
            ExportedUtc = DateTime.UtcNow,
            preflight.Summary,
            preflight.TotalItems,
            preflight.ReadyCount,
            preflight.MissingCount,
            preflight.CloudOnlyCount,
            preflight.AccessDeniedCount,
            preflight.DuplicateNameCount,
            preflight.TotalBytes,
            Items = preflight.Entries
        };

        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(filePath, json, Encoding.UTF8);
    }

    private static string EscapeCsv(string value) => value.Replace("\"", "\"\"");
}

/// <summary>
/// Persists restorable Stash Tray snapshots under LocalAppData.
/// </summary>
public sealed class StashHistoryStore
{
    private const int MaxEntries = 20;
    private readonly string _historyPath;

    public StashHistoryStore(string? historyPath = null)
    {
        _historyPath = historyPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FlashSearch",
            "stash-history.json");
    }

    public IReadOnlyList<StashHistorySnapshot> LoadAll()
    {
        try
        {
            if (!File.Exists(_historyPath)) return Array.Empty<StashHistorySnapshot>();
            string json = File.ReadAllText(_historyPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<StashHistorySnapshot>>(json) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return Array.Empty<StashHistorySnapshot>();
        }
    }

    public StashHistorySnapshot? SaveSnapshot(IEnumerable<StashedItem> items, string? label = null)
    {
        var list = items.Select(i => new StashedItem
        {
            Name = i.Name,
            FullPath = i.FullPath,
            Extension = i.Extension,
            SizeBytes = i.SizeBytes,
            FormattedSize = i.FormattedSize,
            AddedAt = i.AddedAt
        }).ToList();

        if (list.Count == 0) return null;

        var snapshot = new StashHistorySnapshot(
            Guid.NewGuid().ToString("N")[..8],
            DateTime.UtcNow,
            label ?? $"{list.Count} item{(list.Count == 1 ? string.Empty : "s")}",
            list);

        var all = LoadAll().ToList();
        all.Insert(0, snapshot);
        if (all.Count > MaxEntries)
        {
            all.RemoveRange(MaxEntries, all.Count - MaxEntries);
        }

        try
        {
            var dir = Path.GetDirectoryName(_historyPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_historyPath, json, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-fatal if history disk write fails
        }

        return snapshot;
    }

    public StashHistorySnapshot? GetLatest()
    {
        var all = LoadAll();
        return all.Count > 0 ? all[0] : null;
    }
}
