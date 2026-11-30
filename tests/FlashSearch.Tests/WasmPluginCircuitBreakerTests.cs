using System;
using FlashSearch.Core.Plugins;
using Xunit;

namespace FlashSearch.Tests;

public class WasmPluginCircuitBreakerTests
{
    [Fact]
    public void NewPlugin_ShouldNotBeQuarantined()
    {
        // Arrange
        var circuitBreaker = new WasmPluginCircuitBreaker();

        // Assert
        Assert.False(circuitBreaker.IsQuarantined("test-plugin"));
    }

    [Fact]
    public void UnderThresholdFailures_ShouldNotQuarantine()
    {
        // Arrange
        var circuitBreaker = new WasmPluginCircuitBreaker();

        // Act
        int f1 = circuitBreaker.RecordFailure("test-plugin");
        int f2 = circuitBreaker.RecordFailure("test-plugin");

        // Assert
        Assert.Equal(1, f1);
        Assert.Equal(2, f2);
        Assert.False(circuitBreaker.IsQuarantined("test-plugin"));
    }

    [Fact]
    public void ThreeFailures_ShouldQuarantinePlugin()
    {
        // Arrange
        var circuitBreaker = new WasmPluginCircuitBreaker();

        // Act
        circuitBreaker.RecordFailure("test-plugin");
        circuitBreaker.RecordFailure("test-plugin");
        int f3 = circuitBreaker.RecordFailure("test-plugin");

        // Assert
        Assert.Equal(3, f3);
        Assert.True(circuitBreaker.IsQuarantined("test-plugin"));
    }

    [Fact]
    public void Reset_ShouldClearQuarantine()
    {
        // Arrange
        var circuitBreaker = new WasmPluginCircuitBreaker();
        circuitBreaker.RecordFailure("test-plugin");
        circuitBreaker.RecordFailure("test-plugin");
        circuitBreaker.RecordFailure("test-plugin");
        Assert.True(circuitBreaker.IsQuarantined("test-plugin"));

        // Act
        circuitBreaker.Reset("test-plugin");

        // Assert
        Assert.False(circuitBreaker.IsQuarantined("test-plugin"));
    }
}
