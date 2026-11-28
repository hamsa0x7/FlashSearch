using System.Collections.Concurrent;
using System.Text.Json;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Local AI Intelligence plugin that searches text inside screenshots, receipts, and diagrams
/// via an injected IOcrTextExtractor (e.g., Windows.Media.Ocr) with persistent caching and cloud-placeholder safety.
/// </summary>
public sealed class OcrImageSearchPlugin : IAiIntelligencePlugin
{
    private const FileAttributes CloudDehydratedMask =
        FileAttributes.Offline |
        (FileAttributes)0x00040000 | // FILE_ATTRIBUTE_RECALL_ON_OPEN
        (FileAttributes)0x00400000;  // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".tif", ".tiff"
    };

    private readonly IOcrTextExtractor _extractor;
    private readonly string _cachePath;
    private readonly ConcurrentDictionary<string, OcrCacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _saveLock = new();
    private bool _cacheLoaded;

    private sealed record OcrCacheEntry(DateTime LastWriteUtc, string Text);

    public OcrImageSearchPlugin(IOcrTextExtractor extractor, string? cachePath = null)
    {
        _extractor = extractor ?? throw new ArgumentNullException(nameof(extractor));
        _cachePath = cachePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FlashSearch", "ocr-cache.json");
    }

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.ai.ocr",
        Name: "Image & Receipt OCR Search",
        Version: "1.0.0",
        Description: "Extracts and searches text inside screenshots, receipts, and diagrams using local Windows OCR.",
        Category: PluginCategory.AiIntelligence);

    public async Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        IReadOnlyList<string> candidateFilePaths,
        CancellationToken cancellationToken = default)
    {
        var term = query.RawQuery.Trim();
        if (term.Length < 2 || candidateFilePaths.Count == 0)
        {
            return Array.Empty<SearchResultItem>();
        }

        EnsureCacheLoaded();

        var imagePaths = candidateFilePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && ImageExtensions.Contains(Path.GetExtension(p)))
            .Take(24)
            .ToArray();

        if (imagePaths.Length == 0)
        {
            return Array.Empty<SearchResultItem>();
        }

        var results = new List<SearchResultItem>();
        var cacheDirty = false;

        foreach (var path in imagePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = await GetOrExtractTextAsync(path, cancellationToken).ConfigureAwait(false);
            if (text is null) continue;

            if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                cacheDirty = true;
                var (before, match, after) = BuildSnippetParts(text, term);
                var info = new FileInfo(path);
                results.Add(new SearchResultItem
                {
                    Name = Path.GetFileName(path),
                    FullPath = path,
                    Extension = Path.GetExtension(path),
                    SizeBytes = info.Exists ? info.Length : 0,
                    FormattedSize = info.Exists ? SearchResultItem.FormatFileSize(info.Length) : string.Empty,
                    LastModified = info.Exists ? info.LastWriteTime : default,
                    Category = FileCategory.Images,
                    BadgeText = "OCR",
                    BadgeBrush = "#6366F1",
                    ContentLineNumber = 1,
                    ContentSnippetBefore = before,
                    ContentMatchText = match,
                    ContentSnippetAfter = after
                });
            }
        }

        if (cacheDirty)
        {
            SaveCacheBestEffort();
        }

        return results;
    }

    public async Task<string?> SummarizeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !ImageExtensions.Contains(Path.GetExtension(filePath)))
        {
            return null;
        }

        EnsureCacheLoaded();
        var text = await GetOrExtractTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        SaveCacheBestEffort();
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(3)
            .Select(line => $"• {line}");
        return string.Join(Environment.NewLine, lines);
    }

    private async Task<string?> GetOrExtractTextAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & CloudDehydratedMask) != 0)
            {
                return null;
            }

            var lastWriteUtc = File.GetLastWriteTimeUtc(path);
            if (_cache.TryGetValue(path, out var cached) && cached.LastWriteUtc == lastWriteUtc)
            {
                return cached.Text;
            }

            var extracted = await _extractor.ExtractTextAsync(path, cancellationToken).ConfigureAwait(false) ?? string.Empty;
            _cache[path] = new OcrCacheEntry(lastWriteUtc, extracted);
            return extracted;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (string Before, string Match, string After) BuildSnippetParts(string text, string term)
    {
        var idx = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return (string.Empty, string.Empty, string.Empty);

        var start = Math.Max(0, idx - 24);
        var before = text[start..idx].Replace('\r', ' ').Replace('\n', ' ');
        if (start > 0) before = "…" + before;
        var match = text.Substring(idx, term.Length);
        var afterStart = idx + term.Length;
        var afterLen = Math.Min(text.Length - afterStart, 40);
        var after = text.Substring(afterStart, afterLen).Replace('\r', ' ').Replace('\n', ' ');
        if (afterStart + afterLen < text.Length) after += "…";
        return (before, match, after);
    }

    private void EnsureCacheLoaded()
    {
        if (_cacheLoaded) return;
        lock (_saveLock)
        {
            if (_cacheLoaded) return;
            _cacheLoaded = true;
            try
            {
                if (File.Exists(_cachePath))
                {
                    var dict = JsonSerializer.Deserialize<Dictionary<string, OcrCacheEntry>>(File.ReadAllText(_cachePath));
                    if (dict is not null)
                    {
                        foreach (var kv in dict)
                        {
                            _cache[kv.Key] = kv.Value;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Ignore corrupted cache
            }
        }
    }

    private void SaveCacheBestEffort()
    {
        lock (_saveLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_cachePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                var json = JsonSerializer.Serialize(_cache.ToDictionary(k => k.Key, v => v.Value));
                File.WriteAllText(_cachePath, json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort
            }
        }
    }
}
