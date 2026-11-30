using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins.BuiltIn;

public sealed class CalculatorSearchProvider : ISearchProviderPlugin
{
    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.search.calculator",
        Name: "Inline Calculator",
        Version: "1.0.0",
        Description: "Evaluates arithmetic expressions directly in the search bar (e.g. = 2 + 2 * 10).",
        Category: PluginCategory.SearchProvider);

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        var result = PluginEventBus.TryEvaluateCalculatorTrigger(query.RawQuery);
        IReadOnlyList<SearchResultItem> items = result is null
            ? Array.Empty<SearchResultItem>()
            : [result];
        return Task.FromResult(items);
    }
}
