using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Plugins;

public enum PluginEventType
{
    QuerySubmitted,
    FileChanged,
    StashDropped,
    ScheduledTrigger
}

public record PluginEvent(
    PluginEventType Type,
    string Payload,
    IReadOnlyList<string>? Files = null,
    DateTime TimestampUtc = default)
{
    public DateTime TimestampUtc { get; init; } = TimestampUtc == default ? DateTime.UtcNow : TimestampUtc;
}

/// <summary>
/// Asynchronous plugin event bus supporting bounded queuing, backpressure, cancellation,
/// and per-subscriber fault isolation.
/// </summary>
public sealed class PluginEventBus : IAsyncDisposable, IDisposable
{
    private readonly Channel<PluginEvent> _channel;
    private readonly ConcurrentBag<Func<PluginEvent, CancellationToken, Task>> _handlers = new();
    private readonly ConcurrentBag<IDisposable> _scheduledRegistrations = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _processingTask;
    private bool _disposed;

    public PluginEventBus(int boundedCapacity = 1024)
    {
        var options = new BoundedChannelOptions(boundedCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        };
        _channel = Channel.CreateBounded<PluginEvent>(options);
        _processingTask = Task.Run(ProcessEventsAsync);
    }

    public void Subscribe(Func<PluginEvent, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handlers.Add(handler);
    }

    public async ValueTask PublishAsync(PluginEvent ev, CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        await _channel.Writer.WriteAsync(ev, cancellationToken).ConfigureAwait(false);
    }

    public bool TryPublish(PluginEvent ev)
    {
        if (_disposed) return false;
        return _channel.Writer.TryWrite(ev);
    }

    public static bool MatchesFilePattern(string filePath, string globPattern)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(globPattern))
        {
            return false;
        }

        var fileName = System.IO.Path.GetFileName(filePath);
        return System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(globPattern, fileName, ignoreCase: true);
    }

    public IDisposable RegisterScheduledTrigger(string jobName, TimeSpan interval, CancellationToken externalToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), "Interval must be positive.");
        }

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, externalToken);
        var timer = new PeriodicTimer(interval);
        var runner = Task.Run(async () =>
        {
            try
            {
                while (await timer.WaitForNextTickAsync(linkedCts.Token).ConfigureAwait(false))
                {
                    TryPublish(new PluginEvent(PluginEventType.ScheduledTrigger, jobName));
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
            finally
            {
                timer.Dispose();
            }
        }, CancellationToken.None);

        var registration = new ScheduledTriggerRegistration(linkedCts, runner);
        _scheduledRegistrations.Add(registration);
        return registration;
    }

    private sealed class ScheduledTriggerRegistration : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task _runner;

        public ScheduledTriggerRegistration(CancellationTokenSource cts, Task runner)
        {
            _cts = cts;
            _runner = runner;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Evaluates query text for quick calculation or trigger patterns (e.g. "= 2 + 2 * 10", "45 * 12").
    /// </summary>
    public static SearchResultItem? TryEvaluateCalculatorTrigger(string rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery)) return null;

        string query = rawQuery.Trim();
        bool isExplicitCalc = query.StartsWith('=');
        if (isExplicitCalc)
        {
            query = query[1..].Trim();
        }

        if (query.Length < 3) return null;

        // Check if query looks like arithmetic
        bool hasMathChar = false;
        foreach (char c in query)
        {
            if (c is '+' or '-' or '*' or '/' or '%' or '^')
            {
                hasMathChar = true;
            }
            else if (!char.IsDigit(c) && !char.IsWhiteSpace(c) && c != '.' && c != '(' && c != ')')
            {
                if (!isExplicitCalc) return null;
            }
        }

        if (!hasMathChar && !isExplicitCalc) return null;

        try
        {
            var dataTable = new DataTable();
            var computed = dataTable.Compute(query, null);
            if (computed != null && computed != DBNull.Value)
            {
                string resultStr = computed.ToString() ?? string.Empty;
                return new SearchResultItem
                {
                    Name = $"{resultStr} ({query})",
                    FullPath = $"Calculator: {query} = {resultStr}",
                    Category = FileCategory.Other,
                    BadgeText = "CALC",
                    BadgeBrush = "#6366F1"
                };
            }
        }
        catch
        {
            // Invalid math syntax
        }

        return null;
    }

    private async Task ProcessEventsAsync()
    {
        var token = _cts.Token;
        try
        {
            while (await _channel.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var ev))
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var handler in _handlers)
                    {
                        try
                        {
                            await handler(ev, token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Enforce fault isolation: one subscriber failure never disrupts others
                            System.Diagnostics.Trace.TraceWarning($"PluginEventBus handler faulted on event {ev.Type}: {ex.Message}");
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _channel.Writer.TryComplete();
            _cts.Cancel();
            _cts.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _channel.Writer.TryComplete();
            _cts.Cancel();
            try
            {
                await _processingTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore task cancellation
            }
            _cts.Dispose();
        }
    }
}
