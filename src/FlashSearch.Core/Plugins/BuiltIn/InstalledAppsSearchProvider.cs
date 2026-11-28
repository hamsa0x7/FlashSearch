using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Discovers installed Win32 and UWP/Store apps from <c>shell:AppsFolder</c> (inspired by omni-search apps.rs).
/// </summary>
public sealed class InstalledAppsSearchProvider : ISearchProviderPlugin
{
    public const string AppUriPrefix = "shell-app://";
    private readonly object _cacheLock = new();
    private List<(string Name, string AppId)> _cachedApps = new();
    private DateTime _cacheExpiresUtc = DateTime.MinValue;

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.installed-apps",
        Name: "Installed Apps (Store & Desktop)",
        Version: "1.0.0",
        Description: "Finds installed desktop, UWP, and Microsoft Store apps via shell:AppsFolder.",
        Category: PluginCategory.SearchProvider);

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        var term = query.RawQuery.Trim();
        if (term.Length < 2 || term.Contains(':'))
        {
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        }

        return Task.Run<IReadOnlyList<SearchResultItem>>(() =>
        {
            var apps = GetAppsCached();
            var matches = new List<SearchResultItem>(6);
            foreach (var (name, appId) in apps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (name.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(new SearchResultItem
                    {
                        Name = name,
                        FullPath = AppUriPrefix + appId,
                        DirectoryPath = "Installed Application",
                        Extension = ".exe",
                        Category = FileCategory.Other,
                        BadgeText = "APP",
                        BadgeBrush = "#0EA5E9"
                    });

                    if (matches.Count >= 5) break;
                }
            }
            return matches;
        }, cancellationToken);
    }

    public static bool TryLaunchAppUri(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath) ||
            !fullPath.StartsWith(AppUriPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string appId = fullPath[AppUriPrefix.Length..];
        if (string.IsNullOrWhiteSpace(appId)) return false;

        Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{appId}")
        {
            UseShellExecute = true
        });
        return true;
    }

    private List<(string Name, string AppId)> GetAppsCached()
    {
        lock (_cacheLock)
        {
            if (DateTime.UtcNow < _cacheExpiresUtc) return _cachedApps;

            var list = new List<(string, string)>();
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType is not null)
                {
                    dynamic shell = Activator.CreateInstance(shellType)!;
                    dynamic folder = shell.NameSpace("shell:AppsFolder");
                    if (folder is not null)
                    {
                        foreach (dynamic item in folder.Items())
                        {
                            string? name = item.Name as string;
                            string? path = item.Path as string;
                            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path))
                            {
                                list.Add((name, path));
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.TraceInformation($"shell:AppsFolder enumeration skipped: {ex.Message}");
            }

            _cachedApps = list;
            _cacheExpiresUtc = DateTime.UtcNow.AddMinutes(5);
            return _cachedApps;
        }
    }
}
