using System;
using System.IO;
using FlashSearch.Core.Plugins;
using Xunit;

namespace FlashSearch.Tests;

public class PluginStateStoreTests : IDisposable
{
    private readonly string _tempFile;

    public PluginStateStoreTests()
    {
        _tempFile = Path.Combine(Path.GetTempPath(), $"plugin-state-test-{Guid.NewGuid():N}.json");
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(_tempFile)) File.Delete(_tempFile);
        }
        catch { }
    }

    [Fact]
    public void NewPlugin_ShouldBeEnabledByDefault()
    {
        // Arrange
        var store = new PluginStateStore(_tempFile);

        // Assert
        Assert.True(store.IsPluginEnabled("my-plugin"));
        Assert.False(store.IsQuarantined("my-plugin"));
    }

    [Fact]
    public void DisableAndQuarantine_ShouldPersistAcrossReload()
    {
        // Arrange
        var store1 = new PluginStateStore(_tempFile);

        // Act
        store1.SetPluginEnabled("my-plugin", false);
        store1.SetQuarantined("bad-plugin", true);

        // Assert on reloaded instance
        var store2 = new PluginStateStore(_tempFile);
        Assert.False(store2.IsPluginEnabled("my-plugin"));
        Assert.True(store2.IsQuarantined("bad-plugin"));
        Assert.True(store2.IsPluginEnabled("other-plugin"));
    }

    [Fact]
    public void ResetQuarantine_ShouldClearState()
    {
        // Arrange
        var store = new PluginStateStore(_tempFile);
        store.SetQuarantined("bad-plugin", true);
        Assert.True(store.IsQuarantined("bad-plugin"));

        // Act
        store.SetQuarantined("bad-plugin", false);

        // Assert
        Assert.False(store.IsQuarantined("bad-plugin"));
    }
}
