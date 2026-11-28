using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Windows Settings deep-link catalog (<c>ms-settings:</c>) ported from PowerToys Run / omni-search.
/// Activated by <c>set:</c> or <c>settings:</c>.
/// </summary>
public sealed class WindowsSettingsSearchProvider : ISearchProviderPlugin
{
    private static readonly (string Title, string Uri, string Keywords)[] Catalog =
    [
        ("Display Settings", "ms-settings:display", "screen resolution monitor scale"),
        ("Sound Settings", "ms-settings:sound", "audio volume mic speaker"),
        ("Notifications", "ms-settings:notifications", "alerts banner focus"),
        ("Power & Battery", "ms-settings:powersleep", "sleep screen timeout"),
        ("Storage", "ms-settings:storagesense", "disk cleanup space"),
        ("Bluetooth & Devices", "ms-settings:bluetooth", "wireless mouse keyboard"),
        ("Network & Internet", "ms-settings:network-status", "wifi ethernet vpn proxy"),
        ("Personalization", "ms-settings:personalization", "theme wallpaper dark colors"),
        ("Installed Apps", "ms-settings:appsfeatures", "uninstall programs"),
        ("Startup Apps", "ms-settings:startupapps", "boot login"),
        ("Windows Update", "ms-settings:windowsupdate", "patch check updates"),
        ("Privacy & Security", "ms-settings:privacy", "permissions defender firewall"),
        ("Accounts & Sign-in", "ms-settings:yourinfo", "user profile password pin"),
        ("Time & Language", "ms-settings:dateandtime", "clock timezone keyboard"),
        ("Environment Variables", "ms-settings:about", "system info specs device")
    ];

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.windows-settings",
        Name: "Windows Settings",
        Version: "1.0.0",
        Description: "Jump directly to Windows Settings pages via set: or settings:.",
        Category: PluginCategory.SearchProvider);

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        string raw = query.RawQuery?.TrimStart() ?? string.Empty;
        string? filter = null;
        if (raw.StartsWith("settings:", StringComparison.OrdinalIgnoreCase))
        {
            filter = raw[9..].Trim();
        }
        else if (raw.StartsWith("set:", StringComparison.OrdinalIgnoreCase))
        {
            filter = raw[4..].Trim();
        }
        else
        {
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        }

        var results = new List<SearchResultItem>();
        foreach (var entry in Catalog)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(filter) ||
                entry.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                entry.Keywords.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new SearchResultItem
                {
                    Name = entry.Title,
                    FullPath = entry.Uri,
                    DirectoryPath = "Windows Settings",
                    Category = FileCategory.Other,
                    BadgeText = "SET",
                    BadgeBrush = "#6366F1"
                });
            }
        }

        return Task.FromResult<IReadOnlyList<SearchResultItem>>(results);
    }
}
