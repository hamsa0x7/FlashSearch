using System.Text;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Local AI Intelligence plugin that extracts a fast 3-bullet key-line summary for text/code/markdown documents.
/// </summary>
public sealed class DocumentSummaryPlugin : IAiIntelligencePlugin
{
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".json", ".csv", ".xml", ".yaml", ".yml", ".cs", ".py", ".ts", ".js"
    };

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.ai.summarizer",
        Name: "Document Quick Summarizer",
        Version: "1.0.0",
        Description: "Generates a fast local 3-bullet summary of text, markdown, and code files.",
        Category: PluginCategory.AiIntelligence);

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        IReadOnlyList<string> candidateFilePaths,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());

    public async Task<string?> SummarizeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) ||
            !File.Exists(filePath) ||
            !TextExtensions.Contains(Path.GetExtension(filePath)))
        {
            return null;
        }

        try
        {
            var (bytes, _) = await FileActionUtilities.ReadPreviewBytesAsync(filePath, 32 * 1024).ConfigureAwait(false);
            var text = Encoding.UTF8.GetString(bytes);
            var bullets = text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.Length >= 8 && !line.StartsWith("//", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .Select(line => $"• {(line.Length > 100 ? line[..100] + "…" : line)}")
                .ToArray();

            return bullets.Length == 0 ? null : string.Join(Environment.NewLine, bullets);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
