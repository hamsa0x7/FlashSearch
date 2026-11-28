using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using FlashSearch.Core.Models;

namespace FlashSearch.App;

public sealed class StashSnapshotData
{
    public List<StashedItem> Stash1 { get; set; } = new();
    public List<StashedItem> Stash2 { get; set; } = new();
    public bool IsSecondStashVisible { get; set; }
}

internal static class StashStore
{
    private static readonly string StashPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FlashSearch", "stash.json");

    public static StashSnapshotData Load()
    {
        try
        {
            if (File.Exists(StashPath))
            {
                var loaded = JsonSerializer.Deserialize<StashSnapshotData>(File.ReadAllText(StashPath));
                if (loaded is not null)
                {
                    loaded.Stash1 ??= new List<StashedItem>();
                    loaded.Stash2 ??= new List<StashedItem>();
                    return loaded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed to load stash store: {ex.Message}");
        }

        return new StashSnapshotData();
    }

    public static bool Save(StashSnapshotData data)
    {
        try
        {
            var dir = Path.GetDirectoryName(StashPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = StashPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tempPath, StashPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed to save stash store: {ex.Message}");
            return false;
        }
    }

    public static void ClearPersisted()
    {
        try
        {
            if (File.Exists(StashPath))
            {
                File.Delete(StashPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed to clear stash store: {ex.Message}");
        }
    }
}
