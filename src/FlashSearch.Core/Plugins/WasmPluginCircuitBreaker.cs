using System.Collections.Concurrent;

namespace FlashSearch.Core.Plugins;

public sealed class WasmPluginCircuitBreaker
{
    public const int FailureThreshold = 3;
    public static readonly TimeSpan FailureWindow = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, PluginFailureState> _states = new(StringComparer.Ordinal);

    public bool IsQuarantined(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        return _states.TryGetValue(pluginId, out var state) && state.IsQuarantined;
    }

    public int RecordFailure(string pluginId, DateTimeOffset? occurredAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        var state = _states.GetOrAdd(pluginId, static _ => new PluginFailureState());
        lock (state.Sync)
        {
            if (state.IsQuarantined)
            {
                return state.Failures.Count;
            }

            var timestamp = occurredAt ?? DateTimeOffset.UtcNow;
            var cutoff = timestamp - FailureWindow;
            while (state.Failures.TryPeek(out var oldest) && oldest < cutoff)
            {
                state.Failures.Dequeue();
            }

            state.Failures.Enqueue(timestamp);
            if (state.Failures.Count >= FailureThreshold)
            {
                state.IsQuarantined = true;
            }

            return state.Failures.Count;
        }
    }

    public void Reset(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        _states.TryRemove(pluginId, out _);
    }

    private sealed class PluginFailureState
    {
        public object Sync { get; } = new();
        public Queue<DateTimeOffset> Failures { get; } = new();
        public bool IsQuarantined { get; set; }
    }
}
