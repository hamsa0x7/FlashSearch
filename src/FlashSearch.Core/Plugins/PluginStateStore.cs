using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace FlashSearch.Core.Plugins;

/// <summary>
/// Persists plugin enablement and quarantine state across application restarts
/// under %LocalAppData%\FlashSearch\plugins-state.json.
/// </summary>
public sealed class PluginStateStore
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private PluginStateData _data = new();

    public sealed class PluginStateData
    {
        public HashSet<string> DisabledPluginIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> QuarantinedPluginIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public PluginStateStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FlashSearch", "plugins-state.json");
        Load();
    }

    public bool IsPluginEnabled(string pluginId)
    {
        lock (_lock)
        {
            return !_data.DisabledPluginIds.Contains(pluginId);
        }
    }

    public void SetPluginEnabled(string pluginId, bool enabled)
    {
        lock (_lock)
        {
            if (enabled)
            {
                _data.DisabledPluginIds.Remove(pluginId);
            }
            else
            {
                _data.DisabledPluginIds.Add(pluginId);
            }
            Save();
        }
    }

    public bool IsQuarantined(string pluginId)
    {
        lock (_lock)
        {
            return _data.QuarantinedPluginIds.Contains(pluginId);
        }
    }

    public void SetQuarantined(string pluginId, bool quarantined)
    {
        lock (_lock)
        {
            if (quarantined)
            {
                _data.QuarantinedPluginIds.Add(pluginId);
            }
            else
            {
                _data.QuarantinedPluginIds.Remove(pluginId);
            }
            Save();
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
                    _data = JsonSerializer.Deserialize<PluginStateData>(json) ?? new PluginStateData();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Failed to load plugin state from {_filePath}: {ex.Message}");
                _data = new PluginStateData();
            }
        }
    }

    public bool Save()
    {
        lock (_lock)
        {
            try
            {
                var directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var json = JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true });
                var tempPath = _filePath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _filePath, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Failed to save plugin state to {_filePath}: {ex.Message}");
                return false;
            }
        }
    }
}
