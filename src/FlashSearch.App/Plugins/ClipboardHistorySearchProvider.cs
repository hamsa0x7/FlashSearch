using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Plugins;
using Windows.ApplicationModel.DataTransfer;

namespace FlashSearch.App.Plugins;

/// <summary>
/// Windows Clipboard History search provider ported from PowerToys CmdPal.Ext.ClipboardHistory.
/// Activated by <c>clip:</c>.
/// </summary>
public sealed class ClipboardHistorySearchProvider : ISearchProviderPlugin
{
    public const string ClipUriPrefix = "clip:";

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.clipboard-history",
        Name: "Clipboard History",
        Version: "1.0.0",
        Description: "Search Windows clipboard history text items via clip:.",
        Category: PluginCategory.SearchProvider);

    public async Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        string raw = query.RawQuery?.TrimStart() ?? string.Empty;
        if (!raw.StartsWith("clip:", StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<SearchResultItem>();
        }

        string filter = raw[5..].Trim();
        var results = new List<SearchResultItem>();

        try
        {
            if (!Clipboard.IsHistoryEnabled())
            {
                return Array.Empty<SearchResultItem>();
            }

            var history = await Clipboard.GetHistoryItemsAsync();
            if (history.Status != ClipboardHistoryItemsResultStatus.Success)
            {
                return Array.Empty<SearchResultItem>();
            }

            foreach (var item in history.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!item.Content.Contains(StandardDataFormats.Text))
                {
                    continue;
                }

                string text = await item.Content.GetTextAsync();
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(filter) &&
                    !text.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string singleLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
                string preview = singleLine.Length > 100 ? singleLine[..100] + "…" : singleLine;
                results.Add(new SearchResultItem
                {
                    Name = preview,
                    FullPath = $"{ClipUriPrefix}{text}",
                    DirectoryPath = $"Clipboard · {item.Timestamp.LocalDateTime:g}",
                    LastModified = item.Timestamp.LocalDateTime,
                    Category = FileCategory.Other,
                    BadgeText = "CLIP",
                    BadgeBrush = "#8B5CF6"
                });

                if (results.Count >= 20) break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Clipboard history may be unavailable in headless or policy-restricted sessions.
        }

        return results;
    }
}
