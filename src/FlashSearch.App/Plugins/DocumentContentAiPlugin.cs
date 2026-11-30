using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Plugins;
using FlashSearch.Core.Services;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace FlashSearch.App.Plugins;

/// <summary>
/// AI-mode-only document content search plugin supporting .docx, .pdf (WinRT PdfDocument + OCR),
/// and plain text/markdown files with persistent caching and cloud-placeholder safety.
/// </summary>
public sealed class DocumentContentAiPlugin : IAiIntelligencePlugin
{
    private const FileAttributes CloudDehydratedMask =
        FileAttributes.Offline |
        (FileAttributes)0x00040000 | // FILE_ATTRIBUTE_RECALL_ON_OPEN
        (FileAttributes)0x00400000;  // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

    private const int MaxFileBytes = 16 * 1024 * 1024;
    private const int MaxPdfPagesToOcr = 3;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".pdf", ".txt", ".md", ".log", ".csv"
    };

    private readonly string _cachePath;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _saveLock = new();
    private bool _cacheLoaded;

    private sealed record CacheEntry(DateTime LastWriteUtc, string Text);

    public DocumentContentAiPlugin(string? cachePath = null)
    {
        _cachePath = cachePath ?? FlashSearchPaths.GetDataFile("doc-ai-cache.json");
    }

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.ai.doccontent",
        Name: "Docs & PDF AI Content Search",
        Version: "1.0.0",
        Description: "Extracts and searches text inside DOCX, PDF, and document files when AI mode is enabled.",
        Category: PluginCategory.AiIntelligence);

    public async Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        IReadOnlyList<string> candidateFilePaths,
        CancellationToken cancellationToken = default)
    {
        string term = query.RawQuery.Trim();
        if (term.Length < 2 || candidateFilePaths.Count == 0)
        {
            return Array.Empty<SearchResultItem>();
        }

        EnsureCacheLoaded();

        var docPaths = candidateFilePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && SupportedExtensions.Contains(Path.GetExtension(p)))
            .Take(24)
            .ToArray();

        if (docPaths.Length == 0)
        {
            return Array.Empty<SearchResultItem>();
        }

        var results = new List<SearchResultItem>();
        bool dirty = false;

        foreach (string path in docPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? text = await GetOrExtractTextAsync(path, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(text)) continue;

            if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new SearchResultItem
                {
                    Name = Path.GetFileName(path),
                    FullPath = path,
                    Extension = Path.GetExtension(path),
                    Category = FileCategory.Documents,
                    BadgeText = "AI DOC",
                    BadgeBrush = "#38BDF8"
                });
            }
            dirty = true;
        }

        if (dirty) SaveCache();
        return results;
    }

    public Task<string?> SummarizeAsync(string filePath, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    private async Task<string?> GetOrExtractTextAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var attrs = File.GetAttributes(path);
            if ((attrs & CloudDehydratedMask) != 0) return null;

            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes) return null;

            DateTime mtime = info.LastWriteTimeUtc;
            if (_cache.TryGetValue(path, out var cached) && cached.LastWriteUtc == mtime)
            {
                return cached.Text;
            }

            string ext = info.Extension.ToLowerInvariant();
            string? extracted = ext switch
            {
                ".docx" => await ExtractDocxTextAsync(path, cancellationToken).ConfigureAwait(false),
                ".pdf" => await ExtractPdfOcrTextAsync(path, cancellationToken).ConfigureAwait(false),
                _ => await ExtractPlainTextAsync(path).ConfigureAwait(false)
            };

            if (!string.IsNullOrWhiteSpace(extracted))
            {
                _cache[path] = new CacheEntry(mtime, extracted);
            }
            return extracted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<string?> ExtractPlainTextAsync(string path)
    {
        var (bytes, _) = await FileActionUtilities.ReadPreviewBytesAsync(path, 256 * 1024).ConfigureAwait(false);
        return bytes.Length == 0 ? null : Encoding.UTF8.GetString(bytes);
    }

    private static async Task<string?> ExtractDocxTextAsync(string path, CancellationToken cancellationToken)
    {
        var (bytes, _) = await FileActionUtilities.ReadPreviewBytesAsync(path, MaxFileBytes).ConfigureAwait(false);
        using var ms = new MemoryStream(bytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = zip.GetEntry("word/document.xml");
        if (entry is null || entry.Length > MaxFileBytes) return null;

        await using var entryStream = entry.Open();
        var xmlSettings = new System.Xml.XmlReaderSettings
        {
            Async = true,
            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxFileBytes,
            MaxCharactersFromEntities = 1024
        };
        using var xmlReader = System.Xml.XmlReader.Create(entryStream, xmlSettings);
        var doc = await XDocument.LoadAsync(xmlReader, LoadOptions.None, cancellationToken).ConfigureAwait(false);
        var sb = new StringBuilder();
        foreach (var textNode in doc.Descendants().Where(e => e.Name.LocalName == "t"))
        {
            if (!string.IsNullOrEmpty(textNode.Value))
            {
                sb.Append(textNode.Value).Append(' ');
            }
        }
        return sb.ToString();
    }

    private static async Task<string?> ExtractPdfOcrTextAsync(string path, CancellationToken cancellationToken)
    {
        var ocrEngine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (ocrEngine is null) return null;

        var (bytes, _) = await FileActionUtilities.ReadPreviewBytesAsync(path, MaxFileBytes).ConfigureAwait(false);
        using var memStream = new InMemoryRandomAccessStream();
        await memStream.WriteAsync(bytes.AsBuffer());
        memStream.Seek(0);

        var pdf = await PdfDocument.LoadFromStreamAsync(memStream);
        uint pages = Math.Min(pdf.PageCount, MaxPdfPagesToOcr);
        var sb = new StringBuilder();

        for (uint i = 0; i < pages; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var page = pdf.GetPage(i);
            using var pageStream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(pageStream);
            pageStream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(pageStream);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var ocrResult = await ocrEngine.RecognizeAsync(bitmap);
            if (!string.IsNullOrWhiteSpace(ocrResult.Text))
            {
                sb.AppendLine(ocrResult.Text);
            }
        }

        return sb.ToString();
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
                if (!File.Exists(_cachePath)) return;
                var loaded = JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(File.ReadAllText(_cachePath));
                if (loaded is null) return;
                foreach (var kv in loaded) _cache[kv.Key] = kv.Value;
            }
            catch { }
        }
    }

    private void SaveCache()
    {
        lock (_saveLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_cachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_cachePath, JsonSerializer.Serialize(_cache));
            }
            catch { }
        }
    }
}
