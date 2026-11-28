using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FlashSearch.Core.Services;

public sealed class QuickPaneItem
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public string? Alias { get; set; }
    public string GroupName { get; set; } = "Pinned";
    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? Name : Alias;
    public string IconGlyph => IsDirectory ? "\uE8B7" : "\uE8A5";
}

/// <summary>
/// Persists QuickPane pinned folders and files under %LocalAppData%\FlashSearch\quick-pane.json.
/// </summary>
public sealed class QuickPaneStore
{
    private const FileAttributes CloudDehydratedMask =
        FileAttributes.Offline |
        (FileAttributes)0x00040000 | // FILE_ATTRIBUTE_RECALL_ON_OPEN
        (FileAttributes)0x00400000;  // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

    private readonly string _filePath;
    private readonly object _lock = new();
    private List<QuickPaneItem> _items = new();

    public QuickPaneStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FlashSearch",
            "quick-pane.json");
        Load();
    }

    public IReadOnlyList<QuickPaneItem> GetItems()
    {
        lock (_lock)
        {
            return _items.ToArray();
        }
    }

    public bool Contains(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        lock (_lock)
        {
            return _items.Any(i => string.Equals(i.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    public QuickPaneItem? Pin(string fullPath, bool? isDirectoryOverride = null, string? alias = null, string? groupName = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return null;

        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath.Trim()));
        bool isDirectory = isDirectoryOverride ?? Directory.Exists(normalized);
        if (!isDirectory && !File.Exists(normalized))
        {
            return null;
        }

        // Inspect attributes safely without hydrating cloud-only files.
        try
        {
            var attrs = File.GetAttributes(normalized);
            if ((attrs & CloudDehydratedMask) != 0)
            {
                // Allowed to pin metadata, never open content stream.
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"QuickPane attribute check failed for {normalized}: {ex.Message}");
        }

        lock (_lock)
        {
            var existing = _items.FirstOrDefault(i => string.Equals(
                Path.TrimEndingDirectorySeparator(i.FullPath), normalized, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return existing;
            }

            var name = Path.GetFileName(normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name))
            {
                name = normalized;
            }

            var item = new QuickPaneItem
            {
                Name = name,
                FullPath = normalized,
                IsDirectory = isDirectory,
                Alias = alias,
                GroupName = string.IsNullOrWhiteSpace(groupName) ? ResolveAutoGroup(normalized, isDirectory) : groupName
            };
            _items.Add(item);
            Save();
            return item;
        }
    }

    public static string ResolveAutoGroup(string fullPath, bool isDirectory)
    {
        if (isDirectory) return "Folders";
        var ext = Path.GetExtension(fullPath);
        if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase))
        {
            return "Apps";
        }
        return "Files";
    }

    public bool Unpin(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        lock (_lock)
        {
            int removed = _items.RemoveAll(i => string.Equals(i.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                Save();
                return true;
            }
            return false;
        }
    }

    public void Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    var json = File.ReadAllText(_filePath);
                    _items = JsonSerializer.Deserialize<List<QuickPaneItem>>(json) ?? new List<QuickPaneItem>();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Failed to load QuickPane items from {_filePath}: {ex.Message}");
                _items = new List<QuickPaneItem>();
            }
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var json = JsonSerializer.Serialize(_items, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_filePath, json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Failed to save QuickPane items to {_filePath}: {ex.Message}");
            }
        }
    }
}
