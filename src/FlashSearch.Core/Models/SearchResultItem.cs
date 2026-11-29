using System;
using System.Globalization;

namespace FlashSearch.Core.Models;

public enum FileCategory
{
    All,
    Documents,
    Images,
    Code,
    Archives,
    Folders,
    Cloud,
    Other,
    Apps,
    Duplicates
}

public class SearchResultItem
{
    private string _fullPath = string.Empty;
    private Func<string>? _fullPathResolver;
    private string? _directoryPath;
    private string? _formattedSize;

    public string Name { get; set; } = string.Empty;
    public string FullPath
    {
        get
        {
            if (_fullPath.Length == 0 && _fullPathResolver is { } resolver)
            {
                _fullPath = resolver();
                _fullPathResolver = null;
            }
            return _fullPath;
        }
        set
        {
            _fullPath = value ?? string.Empty;
            _fullPathResolver = null;
        }
    }
    internal Func<string>? FullPathResolver
    {
        init => _fullPathResolver = value;
    }
    public string DirectoryPath
    {
        get => _directoryPath ??= IsDirectory
            ? Directory.GetParent(FullPath)?.FullName ?? FullPath
            : Path.GetDirectoryName(FullPath) ?? string.Empty;
        set => _directoryPath = value;
    }
    public string Extension { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string FormattedSize
    {
        get => _formattedSize ?? (IsDirectory || IsCloudOnly || MetadataDeferred ? string.Empty : FormatFileSize(SizeBytes));
        set => _formattedSize = value;
    }
    public DateTime LastModified { get; set; }
    public string FormattedDate => IsCloudOnly
        ? "Cloud only"
        : MetadataDeferred
            ? "Loading details"
            : LastModified == DateTime.MinValue
                ? string.Empty
                : $"Modified {LastModified.ToString("MM'/'dd'/'yyyy", CultureInfo.InvariantCulture)}";
    public bool IsDirectory { get; set; }
    public bool IsCloudOnly { get; set; }
    public bool MetadataDeferred { get; set; }
    public FileCategory Category { get; set; } = FileCategory.All;

    public string BadgeText { get; set; } = string.Empty;
    public string BadgeBrush { get; set; } = "#3B82F6";

    public int ContentLineNumber { get; set; }
    public int ContentColumnNumber { get; set; }
    public int ContentOccurrenceCount { get; set; }
    public IReadOnlyList<Services.ContentMatchOccurrence>? ContentOccurrences { get; set; }
    public string ContentSnippetBefore { get; set; } = string.Empty;
    public string ContentMatchText { get; set; } = string.Empty;
    public string ContentSnippetAfter { get; set; } = string.Empty;
    public bool HasContentMatch => ContentLineNumber > 0 && !string.IsNullOrEmpty(ContentMatchText);
    public string ContentLineLabel => ContentLineNumber > 0
        ? (ContentOccurrenceCount > 1
            ? $"L{ContentLineNumber}:C{Math.Max(1, ContentColumnNumber)} ({ContentOccurrenceCount} hits): "
            : $"L{ContentLineNumber}: ")
        : string.Empty;

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
    }
}
