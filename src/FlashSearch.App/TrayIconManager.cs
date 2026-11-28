using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FlashSearch.App;

/// <summary>
/// Manages the Windows System Tray icon and context menu for background persistence.
/// </summary>
internal sealed class TrayIconManager : IDisposable
{
    private const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegistryValueName = "FlashSearch";

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _startupMenuItem;
    private readonly Icon? _ownedIcon;
    private bool _disposed;

    public TrayIconManager(Action onShowRequested, Action onQuitRequested)
    {
        ArgumentNullException.ThrowIfNull(onShowRequested);
        ArgumentNullException.ThrowIfNull(onQuitRequested);

        _menu = new ContextMenuStrip();
        _menu.Items.Add("Show FlashSearch (Ctrl+Alt+Space)", null, (_, _) => onShowRequested());
        _startupMenuItem = new ToolStripMenuItem("Start with Windows")
        {
            CheckOnClick = true,
            Checked = IsStartupEnabled()
        };
        _startupMenuItem.Click += (_, _) => SetStartupEnabled(_startupMenuItem.Checked);
        _menu.Items.Add(_startupMenuItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Quit FlashSearch", null, (_, _) => onQuitRequested());

        _ownedIcon = TryLoadAppIcon();
        _notifyIcon = new NotifyIcon
        {
            Text = "FlashSearch — Press Ctrl+Alt+Space",
            Icon = _ownedIcon ?? SystemIcons.Application,
            ContextMenuStrip = _menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                onShowRequested();
            }
        };
        _notifyIcon.DoubleClick += (_, _) => onShowRequested();
    }

    private static Icon? TryLoadAppIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/FlashSearch.ico", UriKind.Absolute));
            if (streamInfo?.Stream is not null)
            {
                using var stream = streamInfo.Stream;
                return new Icon(stream);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not load tray icon resource: {ex.Message}");
        }

        return null;
    }

    private static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: false);
            return key?.GetValue(AppRegistryValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private void SetStartupEnabled(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath);
            if (key is null) return;

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppRegistryValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(AppRegistryValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            _startupMenuItem.Checked = IsStartupEnabled();
            System.Diagnostics.Trace.TraceWarning($"Could not update Windows startup registration: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _ownedIcon?.Dispose();
    }
}
