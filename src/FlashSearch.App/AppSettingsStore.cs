using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace FlashSearch.App;

public sealed class CustomContextMenuItem
{
    public string Label { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Arguments { get; set; } = "\"{path}\"";
}

public sealed class AppUserSettings
{
    public bool UseNativeShellContextMenu { get; set; }
    public bool IsAiFeaturesEnabled { get; set; }
    public bool PersistStashAcrossRestarts { get; set; } = true;
    public bool AlwaysOnTop { get; set; }
    public bool SlideOverPreviewInActionPane { get; set; } = true;
    public string Theme { get; set; } = "Midnight Slate";
    public uint HotKeyModifiers { get; set; } = 0x0003; // ModControl (2) | ModAlt (1)
    public uint HotKeyVirtualKey { get; set; } = 0x20; // VK_SPACE
    public string HotKeyDisplay { get; set; } = "Ctrl+Alt+Space";
    public List<string> ActionCardOrder { get; set; } = new();
    public Dictionary<string, double> ActionCardHeights { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<CustomContextMenuItem> CustomContextMenuItems { get; set; } = new();
}

internal static class AppSettingsStore
{
    private static readonly string SettingsPath = FlashSearch.Core.Services.FlashSearchPaths.GetDataFile("app-settings.json");

    private static AppUserSettings? _current;

    public static AppUserSettings Current => _current ??= Load();

    public static AppUserSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppUserSettings>(File.ReadAllText(SettingsPath));
                if (loaded is not null)
                {
                    loaded.CustomContextMenuItems ??= new List<CustomContextMenuItem>();
                    loaded.ActionCardOrder ??= new List<string>();
                    loaded.ActionCardHeights ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    _current = loaded;
                    return loaded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed to load app settings: {ex.Message}");
        }

        _current = new AppUserSettings();
        return _current;
    }

    public static bool Save(AppUserSettings settings)
    {
        _current = settings;
        try
        {
            var dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = SettingsPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tempPath, SettingsPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning($"Failed to save app settings: {ex.Message}");
            return false;
        }
    }
}
