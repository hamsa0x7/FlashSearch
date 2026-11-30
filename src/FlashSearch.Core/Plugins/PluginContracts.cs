using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins;

public enum PluginCategory
{
    SearchProvider,
    BentoAction,
    StashHandler,
    AiIntelligence
}

public sealed record PluginDescriptor(
    string Id,
    string Name,
    string Version,
    string Description,
    PluginCategory Category,
    bool IsBuiltIn = true,
    string? WasmManifestPath = null,
    string? WasmExportId = null);

public sealed record PluginActionResult(
    bool Success,
    string Message,
    IReadOnlyList<string>? OutputPaths = null,
    string? ClipboardText = null);

public interface IFlashSearchPlugin
{
    PluginDescriptor Descriptor { get; }
}

/// <summary>
/// Provides inline search results (e.g., calculator, unit converter, bookmarks, workspaces)
/// merged with filesystem results under a bounded latency budget.
/// </summary>
public interface ISearchProviderPlugin : IFlashSearchPlugin
{
    TimeSpan TimeoutBudget => TimeSpan.FromMilliseconds(25);

    Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Executes a dropzone / Bento card action on one or more files.
/// </summary>
public interface IBentoActionPlugin : IFlashSearchPlugin
{
    string ActionLabel { get; }

    Task<PluginActionResult> ExecuteAsync(
        IReadOnlyList<string> filePaths,
        string? destinationPath = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Executes a batch action on items collected in the Stash Tray.
/// </summary>
public interface IStashActionPlugin : IFlashSearchPlugin
{
    string ActionLabel { get; }

    Task<PluginActionResult> ExecuteAsync(
        IReadOnlyList<string> filePaths,
        string? destinationPath = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Provides local AI &amp; content-intelligence capabilities (OCR image search, document summaries)
/// gated by the user's AI toggle beside the search bar.
/// </summary>
public interface IAiIntelligencePlugin : IFlashSearchPlugin
{
    Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        IReadOnlyList<string> candidateFilePaths,
        CancellationToken cancellationToken = default);

    Task<string?> SummarizeAsync(
        string filePath,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Abstraction for local OCR text extraction so Core remains decoupled from WinRT/App TFMs.
/// </summary>
public interface IOcrTextExtractor
{
    Task<string?> ExtractTextAsync(string imagePath, CancellationToken cancellationToken = default);
}
