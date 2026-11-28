using System.Text.Json;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Discovers recent VS Code workspaces and local Git repositories for quick jumping.
/// </summary>
public sealed class DevWorkspaceSearchProvider : ISearchProviderPlugin
{
    private readonly string? _customStorageJsonPath;
    private readonly object _cacheLock = new();
    private List<(string Name, string Path, string Kind)> _cachedWorkspaces = new();
    private DateTime _cacheExpiresUtc = DateTime.MinValue;

    public DevWorkspaceSearchProvider(string? customStorageJsonPath = null)
    {
        _customStorageJsonPath = customStorageJsonPath;
    }

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.dev-workspaces",
        Name: "Developer Workspaces",
        Version: "1.0.0",
        Description: "Surfaces recent VS Code folders and local Git repositories.",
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

        var workspaces = GetWorkspacesCached();
        var matches = new List<SearchResultItem>(6);
        foreach (var (name, path, kind) in workspaces)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                path.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(new SearchResultItem
                {
                    Name = $"{name} ({kind})",
                    FullPath = path,
                    Category = FileCategory.Folders,
                    IsDirectory = true,
                    BadgeText = kind,
                    BadgeBrush = "#8B5CF6"
                });

                if (matches.Count >= 5)
                {
                    break;
                }
            }
        }

        return Task.FromResult<IReadOnlyList<SearchResultItem>>(matches);
    }

    private List<(string Name, string Path, string Kind)> GetWorkspacesCached()
    {
        lock (_cacheLock)
        {
            if (DateTime.UtcNow < _cacheExpiresUtc)
            {
                return _cachedWorkspaces;
            }

            var list = new List<(string, string, string)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var storagePath = _customStorageJsonPath ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Code", "User", "globalStorage", "storage.json");

            if (File.Exists(storagePath))
            {
                try
                {
                    using var stream = new FileStream(storagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.TryGetProperty("profileAssociations", out var profiles) &&
                        profiles.TryGetProperty("workspaces", out var workspacesObj) &&
                        workspacesObj.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var entry in workspacesObj.EnumerateObject())
                        {
                            if (Uri.TryCreate(entry.Name, UriKind.Absolute, out var uri) && uri.IsFile)
                            {
                                var localPath = uri.LocalPath;
                                if (Directory.Exists(localPath) && seen.Add(localPath))
                                {
                                    var isGit = Directory.Exists(Path.Combine(localPath, ".git"));
                                    list.Add((Path.GetFileName(localPath), localPath, isGit ? "GIT" : "CODE"));
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    // Ignore unreadable VS Code storage
                }
            }

            _cachedWorkspaces = list;
            _cacheExpiresUtc = DateTime.UtcNow.AddSeconds(60);
            return _cachedWorkspaces;
        }
    }
}
