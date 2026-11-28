using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Searches Markdown / Obsidian notes in configured note directories by title or top heading.
/// </summary>
public sealed class NotesSearchProvider : ISearchProviderPlugin
{
    private readonly IReadOnlyList<string>? _customNoteRoots;
    private readonly object _cacheLock = new();
    private List<(string Title, string Path)> _cachedNotes = new();
    private DateTime _cacheExpiresUtc = DateTime.MinValue;

    public NotesSearchProvider(IReadOnlyList<string>? customNoteRoots = null)
    {
        _customNoteRoots = customNoteRoots;
    }

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.notes",
        Name: "Obsidian & Markdown Notes",
        Version: "1.0.0",
        Description: "Searches Markdown and Obsidian vault notes by filename and top heading.",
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

        var notes = GetNotesCached();
        var matches = new List<SearchResultItem>(6);
        foreach (var (title, path) in notes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (title.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(new SearchResultItem
                {
                    Name = title,
                    FullPath = path,
                    Extension = ".md",
                    Category = FileCategory.Documents,
                    BadgeText = "NOTE",
                    BadgeBrush = "#A855F7"
                });

                if (matches.Count >= 5)
                {
                    break;
                }
            }
        }

        return Task.FromResult<IReadOnlyList<SearchResultItem>>(matches);
    }

    private List<(string Title, string Path)> GetNotesCached()
    {
        lock (_cacheLock)
        {
            if (DateTime.UtcNow < _cacheExpiresUtc)
            {
                return _cachedNotes;
            }

            var list = new List<(string, string)>();
            var roots = _customNoteRoots ?? new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Obsidian"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Notes")
            };

            foreach (var root in roots.Where(Directory.Exists))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories).Take(500))
                    {
                        var title = Path.GetFileNameWithoutExtension(file);
                        list.Add((title, file));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip inaccessible folders
                }
            }

            _cachedNotes = list;
            _cacheExpiresUtc = DateTime.UtcNow.AddSeconds(60);
            return _cachedNotes;
        }
    }
}
