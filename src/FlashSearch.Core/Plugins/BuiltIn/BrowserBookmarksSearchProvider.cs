using System.Text.Json;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Searches local Chromium-based browser bookmarks (Chrome, Edge, Brave) with a short in-memory cache.
/// </summary>
public sealed class BrowserBookmarksSearchProvider : ISearchProviderPlugin
{
    private readonly IReadOnlyList<string>? _customBookmarkFiles;
    private readonly object _cacheLock = new();
    private List<(string Browser, string Title, string Url)> _cachedBookmarks = new();
    private DateTime _cacheExpiresUtc = DateTime.MinValue;

    public BrowserBookmarksSearchProvider(IReadOnlyList<string>? customBookmarkFiles = null)
    {
        _customBookmarkFiles = customBookmarkFiles;
    }

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.bookmarks",
        Name: "Browser Bookmarks",
        Version: "1.0.0",
        Description: "Searches local Chrome, Edge, and Brave bookmarks inline.",
        Category: PluginCategory.SearchProvider);

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        var term = query.RawQuery.Trim();
        if (term.Length < 2)
        {
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        }

        var bookmarks = GetBookmarksCached();
        var matches = new List<SearchResultItem>(8);
        foreach (var (browser, title, url) in bookmarks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                url.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(new SearchResultItem
                {
                    Name = $"{title} ({browser})",
                    FullPath = url,
                    Category = FileCategory.Other,
                    BadgeText = "URL",
                    BadgeBrush = "#3B82F6"
                });

                if (matches.Count >= 6)
                {
                    break;
                }
            }
        }

        return Task.FromResult<IReadOnlyList<SearchResultItem>>(matches);
    }

    private List<(string Browser, string Title, string Url)> GetBookmarksCached()
    {
        lock (_cacheLock)
        {
            if (DateTime.UtcNow < _cacheExpiresUtc)
            {
                return _cachedBookmarks;
            }

            var list = new List<(string, string, string)>();
            foreach (var (browser, path) in DiscoverBookmarkFiles())
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.TryGetProperty("roots", out var roots))
                    {
                        foreach (var rootProp in roots.EnumerateObject())
                        {
                            CollectBookmarks(browser, rootProp.Value, list);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    // Skip unreadable or locked bookmark files
                }
            }

            _cachedBookmarks = list;
            _cacheExpiresUtc = DateTime.UtcNow.AddSeconds(60);
            return _cachedBookmarks;
        }
    }

    private IEnumerable<(string Browser, string Path)> DiscoverBookmarkFiles()
    {
        if (_customBookmarkFiles is not null)
        {
            foreach (var file in _customBookmarkFiles)
            {
                yield return ("Bookmark", file);
            }
            yield break;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        (string Browser, string UserDataDir)[] roots =
        [
            ("Edge", Path.Combine(localAppData, "Microsoft", "Edge", "User Data")),
            ("Chrome", Path.Combine(localAppData, "Google", "Chrome", "User Data")),
            ("Brave", Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"))
        ];

        foreach (var (browser, userDataDir) in roots)
        {
            if (!Directory.Exists(userDataDir)) continue;

            string defaultBookmarks = Path.Combine(userDataDir, "Default", "Bookmarks");
            if (File.Exists(defaultBookmarks))
            {
                yield return (browser, defaultBookmarks);
            }

            IEnumerable<string> profileDirs;
            try
            {
                profileDirs = Directory.EnumerateDirectories(userDataDir, "Profile *");
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (string profileDir in profileDirs)
            {
                string profileBookmarks = Path.Combine(profileDir, "Bookmarks");
                if (File.Exists(profileBookmarks))
                {
                    yield return (browser, profileBookmarks);
                }
            }
        }
    }

    private static void CollectBookmarks(string browser, JsonElement node, List<(string, string, string)> results)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (node.TryGetProperty("type", out var typeProp) &&
            string.Equals(typeProp.GetString(), "url", StringComparison.OrdinalIgnoreCase))
        {
            var title = node.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? string.Empty : string.Empty;
            var url = node.TryGetProperty("url", out var urlProp) ? urlProp.GetString() ?? string.Empty : string.Empty;
            if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(url))
            {
                results.Add((browser, title, url));
            }
            return;
        }

        if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
            {
                CollectBookmarks(browser, child, results);
            }
        }
    }
}
