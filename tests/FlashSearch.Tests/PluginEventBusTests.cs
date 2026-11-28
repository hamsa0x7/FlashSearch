using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Plugins;
using Xunit;

namespace FlashSearch.Tests;

public class PluginEventBusTests
{
    [Fact]
    public async Task PublishAndSubscribe_ShouldDeliverEvent()
    {
        // Arrange
        using var bus = new PluginEventBus(64);
        var tcs = new TaskCompletionSource<PluginEvent>();

        bus.Subscribe((ev, _) =>
        {
            tcs.TrySetResult(ev);
            return Task.CompletedTask;
        });

        // Act
        var published = new PluginEvent(PluginEventType.QuerySubmitted, "test query");
        await bus.PublishAsync(published);

        // Assert
        var received = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(PluginEventType.QuerySubmitted, received.Type);
        Assert.Equal("test query", received.Payload);
    }

    [Fact]
    public async Task FaultyHandler_ShouldNotDisruptOtherHandlers()
    {
        // Arrange
        using var bus = new PluginEventBus(64);
        var tcs = new TaskCompletionSource<string>();

        // Faulty handler that throws
        bus.Subscribe((_, _) => throw new InvalidOperationException("Subscriber exploded"));

        // Healthy handler
        bus.Subscribe((ev, _) =>
        {
            tcs.TrySetResult(ev.Payload);
            return Task.CompletedTask;
        });

        // Act
        await bus.PublishAsync(new PluginEvent(PluginEventType.FileChanged, "C:\\test.txt"));

        // Assert: Healthy handler still receives event
        var payload = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("C:\\test.txt", payload);
    }

    [Theory]
    [InlineData("= 2 + 2", "4 (2 + 2)")]
    [InlineData("10 * 5", "50 (10 * 5)")]
    [InlineData("100 / 4", "25 (100 / 4)")]
    [InlineData("= (5 + 5) * 3", "30 ((5 + 5) * 3)")]
    public void TryEvaluateCalculatorTrigger_ValidMath_ReturnsComputedResult(string query, string expectedName)
    {
        // Act
        var result = PluginEventBus.TryEvaluateCalculatorTrigger(query);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(expectedName, result!.Name);
        Assert.Equal("CALC", result.BadgeText);
    }

    [Theory]
    [InlineData("regular search text")]
    [InlineData("report 2026")]
    [InlineData("")]
    public void TryEvaluateCalculatorTrigger_NormalText_ReturnsNull(string query)
    {
        // Act & Assert
        Assert.Null(PluginEventBus.TryEvaluateCalculatorTrigger(query));
    }
}
