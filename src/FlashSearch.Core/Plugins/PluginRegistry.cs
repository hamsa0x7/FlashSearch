using System.Collections.Concurrent;
using System.Diagnostics;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins;

/// <summary>
/// Central registry and fault-isolated dispatcher for built-in and Wasm plugins
/// across Search Providers, Bento Actions, Stash Handlers, and AI Intelligence modules.
/// </summary>
public sealed class PluginRegistry
{
    private readonly List<IFlashSearchPlugin> _plugins = new();
    private readonly PluginStateStore _stateStore;
    private readonly ConcurrentDictionary<string, int> _executionCounts = new(StringComparer.OrdinalIgnoreCase);

    public PluginRegistry(PluginStateStore? stateStore = null)
    {
        _stateStore = stateStore ?? new PluginStateStore();
    }

    public IReadOnlyList<IFlashSearchPlugin> AllPlugins => _plugins;

    public void Register(IFlashSearchPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        if (_plugins.Any(p => string.Equals(p.Descriptor.Id, plugin.Descriptor.Id, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        _plugins.Add(plugin);
    }

    public bool IsEnabled(string pluginId) => _stateStore.IsPluginEnabled(pluginId);

    public void SetEnabled(string pluginId, bool enabled) => _stateStore.SetPluginEnabled(pluginId, enabled);

    public int GetExecutionCount(string pluginId) =>
        _executionCounts.TryGetValue(pluginId, out var count) ? count : 0;

    public IReadOnlyList<ISearchProviderPlugin> GetEnabledSearchProviders() =>
        _plugins.OfType<ISearchProviderPlugin>()
            .Where(p => IsEnabled(p.Descriptor.Id))
            .ToArray();

    public IReadOnlyList<IBentoActionPlugin> GetEnabledBentoActions() =>
        _plugins.OfType<IBentoActionPlugin>()
            .Where(p => IsEnabled(p.Descriptor.Id))
            .ToArray();

    public IReadOnlyList<IStashActionPlugin> GetEnabledStashActions() =>
        _plugins.OfType<IStashActionPlugin>()
            .Where(p => IsEnabled(p.Descriptor.Id))
            .ToArray();

    public IReadOnlyList<IAiIntelligencePlugin> GetEnabledAiPlugins() =>
        _plugins.OfType<IAiIntelligencePlugin>()
            .Where(p => IsEnabled(p.Descriptor.Id))
            .ToArray();

    public T? FindById<T>(string pluginId) where T : class, IFlashSearchPlugin =>
        _plugins.OfType<T>().FirstOrDefault(p =>
            string.Equals(p.Descriptor.Id, pluginId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Runs all enabled search providers concurrently, enforcing each provider's timeout budget
    /// and isolating exceptions so core filesystem search is never delayed or crashed.
    /// </summary>
    public async Task<IReadOnlyList<SearchResultItem>> QuerySearchProvidersAsync(
        SearchQuery query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query.RawQuery))
        {
            return Array.Empty<SearchResultItem>();
        }

        var providers = GetEnabledSearchProviders();
        if (providers.Count == 0)
        {
            return Array.Empty<SearchResultItem>();
        }

        var tasks = providers.Select(provider => RunSearchProviderSafeAsync(provider, query, cancellationToken));
        var batches = await Task.WhenAll(tasks).ConfigureAwait(false);
        return batches.SelectMany(b => b).ToArray();
    }

    /// <summary>
    /// Runs all enabled AI intelligence plugins when the user's AI toggle is enabled.
    /// </summary>
    public async Task<IReadOnlyList<SearchResultItem>> QueryAiPluginsAsync(
        SearchQuery query,
        IReadOnlyList<string> candidateFilePaths,
        bool aiEnabled,
        CancellationToken cancellationToken = default)
    {
        if (!aiEnabled || string.IsNullOrWhiteSpace(query.RawQuery))
        {
            return Array.Empty<SearchResultItem>();
        }

        var aiPlugins = GetEnabledAiPlugins();
        if (aiPlugins.Count == 0)
        {
            return Array.Empty<SearchResultItem>();
        }

        var results = new List<SearchResultItem>();
        foreach (var plugin in aiPlugins)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var items = await plugin.SearchAsync(query, candidateFilePaths, cancellationToken).ConfigureAwait(false);
                if (items.Count > 0)
                {
                    _executionCounts.AddOrUpdate(plugin.Descriptor.Id, 1, (_, c) => c + 1);
                    results.AddRange(items);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"AI plugin '{plugin.Descriptor.Id}' failed: {ex.Message}");
            }
        }

        return results;
    }

    public async Task<string?> SummarizeWithAiAsync(
        string filePath,
        bool aiEnabled,
        CancellationToken cancellationToken = default)
    {
        if (!aiEnabled || string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        foreach (var plugin in GetEnabledAiPlugins())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var summary = await plugin.SummarizeAsync(filePath, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    _executionCounts.AddOrUpdate(plugin.Descriptor.Id, 1, (_, c) => c + 1);
                    return summary;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"AI summarize plugin '{plugin.Descriptor.Id}' failed: {ex.Message}");
            }
        }

        return null;
    }

    public void RecordExecution(string pluginId)
    {
        if (!string.IsNullOrWhiteSpace(pluginId))
        {
            _executionCounts.AddOrUpdate(pluginId, 1, (_, c) => c + 1);
        }
    }

    private async Task<IReadOnlyList<SearchResultItem>> RunSearchProviderSafeAsync(
        ISearchProviderPlugin provider,
        SearchQuery query,
        CancellationToken cancellationToken)
    {
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(provider.TimeoutBudget);
        try
        {
            var items = await provider.SearchAsync(query, budgetCts.Token).ConfigureAwait(false);
            if (items.Count > 0)
            {
                _executionCounts.AddOrUpdate(provider.Descriptor.Id, 1, (_, c) => c + 1);
            }
            return items;
        }
        catch (OperationCanceledException)
        {
            return Array.Empty<SearchResultItem>();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Search provider '{provider.Descriptor.Id}' failed: {ex.Message}");
            return Array.Empty<SearchResultItem>();
        }
    }
}
