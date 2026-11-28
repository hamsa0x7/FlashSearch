using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Plugins;
using FlashSearch.Core.Services;
using Xunit;

namespace FlashSearch.Tests;

public sealed class NewFeaturesTests : IDisposable
{
    private readonly string _tempDir;

    public NewFeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"FlashSearchTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void QuickPaneStore_PinAndUnpin_ShouldPersistAcrossReloads()
    {
        var storePath = Path.Combine(_tempDir, "quick-pane.json");
        var folderToPin = Path.Combine(_tempDir, "Invoices");
        Directory.CreateDirectory(folderToPin);

        var store = new QuickPaneStore(storePath);
        var pinned = store.Pin(folderToPin);
        Assert.NotNull(pinned);
        Assert.True(pinned!.IsDirectory);
        Assert.True(store.Contains(folderToPin));

        var reloaded = new QuickPaneStore(storePath);
        Assert.Contains(reloaded.GetItems(), i => i.FullPath == Path.GetFullPath(folderToPin));

        Assert.True(reloaded.Unpin(folderToPin));
        Assert.Empty(reloaded.GetItems());
    }

    [Fact]
    public void QuickPaneStore_ShouldPersistFilesAndFoldersWithoutDuplicateSlashedFolderPaths()
    {
        var storePath = Path.Combine(_tempDir, "quick-pane.json");
        var folder = Directory.CreateDirectory(Path.Combine(_tempDir, "Pinned")).FullName;
        var file = Path.Combine(folder, "notes.txt");
        File.WriteAllText(file, "test");

        var store = new QuickPaneStore(storePath);
        Assert.True(store.Pin(folder + Path.DirectorySeparatorChar)!.IsDirectory);
        Assert.False(store.Pin(file)!.IsDirectory);
        Assert.NotNull(store.Pin(folder));
        Assert.Null(store.Pin(Path.Combine(folder, "missing.txt")));

        var items = new QuickPaneStore(storePath).GetItems();
        Assert.Collection(items, item => Assert.Equal(folder, item.FullPath), item => Assert.Equal(file, item.FullPath));
    }

    [Fact]
    public void SimdContentScanner_ShouldMatchCaseInsensitivelyWithoutLocking()
    {
        var filePath = Path.Combine(_tempDir, "notes.txt");
        File.WriteAllText(filePath, "FlashSearch uses MemoryMappedFile and AVX2 SIMD scanning.");

        // Hold an open FileShare.ReadWrite | Delete stream to verify zero-lock scanning works concurrently.
        using (var holder = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.True(SimdContentScanner.ContainsTermMemoryMapped(filePath, "memorymappedfile"));
            Assert.False(SimdContentScanner.ContainsTermMemoryMapped(filePath, "nonexistent_token"));
        }
    }

    [Fact]
    public void ContentScanner_ShouldReadBeyondSmallFileLimitAndRespectSizeCap()
    {
        var filePath = Path.Combine(_tempDir, "large.txt");
        File.WriteAllText(filePath, new string('x', 70_000) + "MixedCaseMarker");

        Assert.True(SimdContentScanner.ContainsTermMemoryMapped(filePath, "mixedcasemarker"));
        Assert.False(SimdContentScanner.ContainsTermMemoryMapped(filePath, "mixedcasemarker", 64 * 1024));
        File.Move(filePath, Path.Combine(_tempDir, "renamed.txt"));
    }

    [Fact]
    public async Task PreviewReader_ShouldBoundReadsAndReleaseTheHandle()
    {
        var path = Path.Combine(_tempDir, "preview.txt");
        await File.WriteAllTextAsync(path, "abcdef");

        var shortPreview = await FileActionUtilities.ReadPreviewBytesAsync(path, 3);
        Assert.Equal("abc", System.Text.Encoding.UTF8.GetString(shortPreview.Bytes));
        Assert.True(shortPreview.Truncated);

        var completePreview = await FileActionUtilities.ReadPreviewBytesAsync(path, 6);
        Assert.Equal(6, completePreview.Bytes.Length);
        Assert.False(completePreview.Truncated);
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void FileActionUtilities_ChecksumAndBulkRename_ShouldWorkSafely()
    {
        var file1 = Path.Combine(_tempDir, "draft_report.txt");
        var file2 = Path.Combine(_tempDir, "draft_summary.txt");
        File.WriteAllText(file1, "hello");
        File.WriteAllText(file2, "world");

        var sha = FileActionUtilities.ComputeChecksum(file1, HashAlgorithmName.SHA256);
        Assert.Equal("2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824", sha);

        var (renamed, errors) = FileActionUtilities.BulkRename(
            [file1, file2],
            findText: "draft_",
            replaceText: "final_",
            prefix: "v1_");

        Assert.Equal(2, renamed);
        Assert.Empty(errors);
        Assert.True(File.Exists(Path.Combine(_tempDir, "v1_final_report.txt")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "v1_final_summary.txt")));
    }

    [Fact]
    public async Task PluginEventBus_ScheduledAndPatternTriggers_ShouldFire()
    {
        Assert.True(PluginEventBus.MatchesFilePattern(@"C:\crash\app.dmp", "*.dmp"));
        Assert.False(PluginEventBus.MatchesFilePattern(@"C:\crash\app.txt", "*.dmp"));

        await using var bus = new PluginEventBus();
        int scheduledHits = 0;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bus.Subscribe((ev, _) =>
        {
            if (ev.Type == PluginEventType.ScheduledTrigger && ev.Payload == "cleanup-job")
            {
                if (Interlocked.Increment(ref scheduledHits) >= 1)
                {
                    tcs.TrySetResult();
                }
            }
            return Task.CompletedTask;
        });

        using var reg = bus.RegisterScheduledTrigger("cleanup-job", TimeSpan.FromMilliseconds(30));
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(1500));
        Assert.Same(tcs.Task, completed);
        Assert.True(scheduledHits >= 1);
    }
}
