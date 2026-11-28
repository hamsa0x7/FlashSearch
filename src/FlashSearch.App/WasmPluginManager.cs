using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using FlashSearch.Core.Plugins;

namespace FlashSearch.App;

internal sealed class WasmPluginManager
{
    private readonly WasmPluginCatalog _catalog = new();
    private readonly WasmPluginCircuitBreaker _circuitBreaker = new();
    private readonly PluginStateStore _stateStore;
    private readonly PluginWorkerClient _workerClient;
    private readonly ConcurrentDictionary<string, int> _executionCounts = new(StringComparer.OrdinalIgnoreCase);

    public event Action? StateChanged;

    public WasmPluginManager(PluginWorkerClient? workerClient = null, PluginStateStore? stateStore = null)
    {
        _workerClient = workerClient ?? new PluginWorkerClient();
        _stateStore = stateStore ?? new PluginStateStore();
    }

    public WasmPluginDiscoveryResult Discover() => _catalog.DiscoverDefault();

    public bool IsEnabled(string pluginId) => _stateStore.IsPluginEnabled(pluginId);

    public void SetEnabled(string pluginId, bool enabled)
    {
        _stateStore.SetPluginEnabled(pluginId, enabled);
        StateChanged?.Invoke();
    }

    public int GetExecutionCount(string pluginId) =>
        _executionCounts.TryGetValue(pluginId, out var count) ? count : 0;

    public bool IsQuarantined(string pluginId) =>
        _circuitBreaker.IsQuarantined(pluginId) || _stateStore.IsQuarantined(pluginId);

    public IReadOnlyList<string> GetQuarantinedPluginIds()
    {
        var discovery = _catalog.DiscoverDefault();
        var quarantined = new List<string>();
        foreach (var plugin in discovery.Plugins)
        {
            if (IsQuarantined(plugin.Manifest.Id))
            {
                quarantined.Add(plugin.Manifest.Id);
            }
        }
        return quarantined;
    }

    public void Retry(string pluginId)
    {
        _circuitBreaker.Reset(pluginId);
        _stateStore.SetQuarantined(pluginId, false);
        StateChanged?.Invoke();
    }

    public void RetryAllQuarantined()
    {
        foreach (var id in GetQuarantinedPluginIds())
        {
            _circuitBreaker.Reset(id);
            _stateStore.SetQuarantined(id, false);
        }
        StateChanged?.Invoke();
    }

    public async Task<string> InvokeAsync(
        string pluginId,
        string exportId,
        string inputJson,
        IProgress<PluginWorkerMessage>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(exportId);
        ArgumentNullException.ThrowIfNull(inputJson);
        if (inputJson.Length > WasmPluginRuntime.MaximumInputCharacters)
        {
            throw new InvalidDataException($"Plugin input cannot exceed {WasmPluginRuntime.MaximumInputCharacters:N0} characters.");
        }

        using (JsonDocument.Parse(inputJson)) { }
        if (!IsEnabled(pluginId))
        {
            throw new InvalidOperationException($"Plugin '{pluginId}' is currently disabled.");
        }

        if (IsQuarantined(pluginId))
        {
            throw new WasmPluginQuarantinedException(pluginId);
        }

        var discovered = _catalog.DiscoverDefault();
        var descriptor = discovered.Plugins.FirstOrDefault(plugin =>
            string.Equals(plugin.Manifest.Id, pluginId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Plugin '{pluginId}' is not installed or has an invalid manifest.");
        if (!descriptor.Manifest.Exports.Any(export => string.Equals(export.Id, exportId, StringComparison.Ordinal)))
        {
            throw new ArgumentException($"Plugin '{pluginId}' does not declare export '{exportId}'.", nameof(exportId));
        }

        try
        {
            var result = await _workerClient.RunAsync(new PluginWorkerRequest(
                "wasm-plugin", [], ManifestPath: descriptor.ManifestPath, ExportId: exportId, InputJson: inputJson),
                progress, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("The plugin worker completed without returning plugin output.");
            _executionCounts.AddOrUpdate(pluginId, 1, (_, count) => count + 1);
            StateChanged?.Invoke();
            return result;
        }
        catch (PluginWorkerException exception)
        {
            var failures = _circuitBreaker.RecordFailure(pluginId);
            if (_circuitBreaker.IsQuarantined(pluginId))
            {
                _stateStore.SetQuarantined(pluginId, true);
                StateChanged?.Invoke();
                throw new WasmPluginQuarantinedException(pluginId, failures, exception);
            }

            throw;
        }
    }
}

internal sealed class WasmPluginQuarantinedException : IOException
{
    public WasmPluginQuarantinedException(string pluginId)
        : base($"Plugin '{pluginId}' is quarantined after repeated failures. Reset it to retry.") { }

    public WasmPluginQuarantinedException(string pluginId, int failures, Exception innerException)
        : base($"Plugin '{pluginId}' has been quarantined after {failures} failures within {WasmPluginCircuitBreaker.FailureWindow.TotalSeconds:N0} seconds.", innerException) { }
}
