using System;
using System.IO;
using System.Runtime.InteropServices;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;
using Xunit;

namespace FlashSearch.Tests;

public class SearchArenaTests : IDisposable
{
    private readonly SearchArena _arena = new(100, 1024);

    public void Dispose()
    {
        _arena.Dispose();
    }

    [Fact]
    public void SearchRecord_ShouldBeExactly16Bytes()
    {
        // Assert
        Assert.Equal(16, Marshal.SizeOf<SearchRecord>());
    }

    [Fact]
    public void AddRecord_ShouldStoreAndReconstructParentPointers()
    {
        // Arrange: C:\ (root) -> Work (dir) -> Report.pdf (file)
        uint rootId = _arena.AddRecord(SearchRecord.RootParentId, "C:", true, false, false, false, FileCategory.Folders, 0);
        uint workId = _arena.AddRecord(rootId, "Work", true, false, false, false, FileCategory.Folders, 0);
        uint reportId = _arena.AddRecord(workId, "Report.pdf", false, false, false, false, FileCategory.Documents, 1024);

        // Act
        string rootPath = _arena.GetFullPath(rootId);
        string workPath = _arena.GetFullPath(workId);
        string reportPath = _arena.GetFullPath(reportId);

        // Assert
        Assert.Equal("C:", rootPath);
        Assert.Equal(@"C:\Work", workPath);
        Assert.Equal(@"C:\Work\Report.pdf", reportPath);
    }

    [Fact]
    public void Query_ShouldMatchSubstringCaseInsensitively()
    {
        // Arrange
        uint rootId = _arena.AddRecord(SearchRecord.RootParentId, "C:", true, false, false, false, FileCategory.Folders, 0);
        _arena.AddRecord(rootId, "Q3_Financial_Report.pdf", false, false, false, false, FileCategory.Documents, 2048);
        _arena.AddRecord(rootId, "Budget_2026.xlsx", false, false, false, false, FileCategory.Documents, 4096);
        _arena.AddRecord(rootId, "vacation_photo.png", false, false, false, false, FileCategory.Images, 8192);

        // Act
        var reportResults = _arena.Query("financial");
        var budgetResults = _arena.Query("budget");

        // Assert
        Assert.Single(reportResults);
        Assert.Equal("Q3_Financial_Report.pdf", reportResults[0].Name);
        Assert.Equal(@"C:\Q3_Financial_Report.pdf", reportResults[0].FullPath);
        Assert.Equal(FileCategory.Documents, reportResults[0].Category);

        Assert.Single(budgetResults);
        Assert.Equal("Budget_2026.xlsx", budgetResults[0].Name);
    }

    [Fact]
    public void Query_ShouldMatchSeparateWordsAcrossPunctuation()
    {
        _arena.AddRecord(SearchRecord.RootParentId, "report-document-00000042.txt",
            false, false, false, false, FileCategory.Documents, 0);

        Assert.Single(_arena.Query("report 00000042"));
        Assert.Empty(_arena.Query("report 00000043"));
    }

    [Fact]
    public void Query_ShouldSkipUnrelatedBlocksAndFindAppendedUnicodeNames()
    {
        for (int i = 0; i < 4_200; i++)
            _arena.AddRecord(SearchRecord.RootParentId, $"unrelated-{i}.txt",
                false, false, false, false, FileCategory.Documents, 0);

        _arena.AddRecord(SearchRecord.RootParentId, "Résumé-needle.txt",
            false, false, false, false, FileCategory.Documents, 0);
        Assert.Equal("Résumé-needle.txt", Assert.Single(_arena.Query("resume needle")).Name);
        Assert.Empty(_arena.Query("resume absent"));
    }

    [Fact]
    public void Query_ShouldFilterByCategory()
    {
        // Arrange
        uint rootId = _arena.AddRecord(SearchRecord.RootParentId, "D:", true, false, false, false, FileCategory.Folders, 0);
        _arena.AddRecord(rootId, "CodeFile.cs", false, false, false, false, FileCategory.Code, 500);
        _arena.AddRecord(rootId, "CodeDoc.pdf", false, false, false, false, FileCategory.Documents, 1200);

        // Act
        var codeOnly = _arena.Query("Code", FileCategory.Code);
        var docsOnly = _arena.Query("Code", FileCategory.Documents);

        // Assert
        Assert.Single(codeOnly);
        Assert.Equal("CodeFile.cs", codeOnly[0].Name);

        Assert.Single(docsOnly);
        Assert.Equal("CodeDoc.pdf", docsOnly[0].Name);
    }

    [Fact]
    public void Query_ShouldMatchAccentedNamesWithAsciiQuery()
    {
        // Arrange
        uint rootId = _arena.AddRecord(SearchRecord.RootParentId, "C:", true, false, false, false, FileCategory.Folders, 0);
        _arena.AddRecord(rootId, "résumé_2026.docx", false, false, false, false, FileCategory.Documents, 1024);

        // Act: Searching with plain ASCII "resume" matches "résumé"
        var results = _arena.Query("resume");

        // Assert
        Assert.Single(results);
        Assert.Equal("résumé_2026.docx", results[0].Name);
    }

    [Fact]
    public void Clear_ShouldResetCountAndAllowReindexing()
    {
        // Arrange
        _arena.AddRecord(SearchRecord.RootParentId, "Test.txt", false, false, false, false, FileCategory.Documents, 100);
        Assert.Equal(1, _arena.Count);

        // Act
        _arena.Clear();

        // Assert
        Assert.Equal(0, _arena.Count);
        var results = _arena.Query("Test");
        Assert.Empty(results);
    }

    [Fact]
    public void GetFullPath_ShouldReconstructDeepDriveHierarchy()
    {
        uint eId = _arena.AddRecord(SearchRecord.RootParentId, "E:", true, false, false, false, FileCategory.Folders, 0);
        uint dataId = _arena.AddRecord(eId, "Data", true, false, false, false, FileCategory.Folders, 0);
        uint usersId = _arena.AddRecord(dataId, "Users", true, false, false, false, FileCategory.Folders, 0);
        uint jojoId = _arena.AddRecord(usersId, "JoJo", true, false, false, false, FileCategory.Folders, 0);
        uint desktopId = _arena.AddRecord(jojoId, "Desktop", true, false, false, false, FileCategory.Folders, 0);
        uint profileId = _arena.AddRecord(desktopId, "Profile", true, false, false, false, FileCategory.Folders, 0);

        string fullPath = _arena.GetFullPath(profileId);
        Assert.Equal(@"E:\Data\Users\JoJo\Desktop\Profile", fullPath);

        var results = _arena.Query("Profile", FileCategory.Folders);
        Assert.Single(results);
        Assert.Equal("Profile", results[0].Name);
        Assert.Equal(@"E:\Data\Users\JoJo\Desktop\Profile", results[0].FullPath);
        Assert.True(results[0].IsDirectory);
        Assert.Equal(FileCategory.Folders, results[0].Category);
    }

    [Fact]
    public void Snapshot_SaveAndLoad_ShouldPreserveRecordsAndHierarchy()
    {
        uint driveId = _arena.AddRecord(SearchRecord.RootParentId, "C:", true, false, false, false, FileCategory.Folders, 0);
        uint docsId = _arena.AddRecord(driveId, "Docs", true, false, false, false, FileCategory.Folders, 0);
        _arena.AddRecord(docsId, "Notes.txt", false, false, false, false, FileCategory.Documents, 512);

        string tempSnapshot = Path.Combine(Path.GetTempPath(), $"flashsearch-snap-{Guid.NewGuid():N}.bin");
        try
        {
            Assert.True(_arena.TrySaveSnapshot(tempSnapshot));

            using var restored = new SearchArena();
            Assert.True(restored.TryLoadSnapshot(tempSnapshot));
            Assert.Equal(_arena.Count, restored.Count);

            var results = restored.Query("Notes");
            Assert.Single(results);
            Assert.Equal(@"C:\Docs\Notes.txt", results[0].FullPath);
        }
        finally
        {
            if (File.Exists(tempSnapshot)) File.Delete(tempSnapshot);
        }
    }

    [Fact]
    public void LegacySnapshot_ShouldLoadAndUpgradeWithoutFilesystemEnumeration()
    {
        var snapshot = Path.Combine(Path.GetTempPath(), $"flashsearch-legacy-{Guid.NewGuid():N}.bin");
        try
        {
            _arena.AddRecord(SearchRecord.RootParentId, "legacy-report.txt",
                false, false, false, false, FileCategory.Documents, 0);
            Assert.True(_arena.TrySaveSnapshot(snapshot));
            using (var stream = File.Open(snapshot, FileMode.Open, FileAccess.ReadWrite))
            using (var writer = new BinaryWriter(stream))
            {
                stream.SetLength(16 + Marshal.SizeOf<SearchRecord>() + "legacy-report.txt".Length);
                stream.Position = sizeof(uint);
                writer.Write(1);
            }

            using var restored = new SearchArena();
            Assert.True(restored.TryLoadSnapshot(snapshot));
            Assert.Single(restored.Query("legacy report"));
            Assert.True(restored.TrySaveSnapshot(snapshot));
            Assert.True(new FileInfo(snapshot).Length > 16 + Marshal.SizeOf<SearchRecord>() + "legacy-report.txt".Length);
        }
        finally
        {
            if (File.Exists(snapshot)) File.Delete(snapshot);
        }
    }

    [Fact]
    public async Task ContentSearch_ShouldMatchTextInsideFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"flashsearch-content-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string matchFile = Path.Combine(tempDir, "contract.txt");
            string otherFile = Path.Combine(tempDir, "readme.txt");
            await File.WriteAllTextAsync(matchFile, "Renewal clause: quarterly_sentinel_token_2026.");
            await File.WriteAllTextAsync(otherFile, "Unrelated notes.");

            using var engine = new FileSystemSearchEngine(new FileSystemSearchEngineOptions
            {
                InitialRoots = new[] { tempDir },
                LoadPersistedRoots = false,
                UseWindowsSearch = false,
                UseNtfsMft = false,
                EnableWatchers = false,
                EnableIndexSnapshot = false
            });

            await engine.InitializeAsync();
            var hits = await engine.SearchAsync(new SearchQuery("content:quarterly_sentinel_token_2026"));

            Assert.Single(hits);
            Assert.Equal(matchFile, hits[0].FullPath);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SnapshotPruning_ShouldRemoveDeletedFilesOnReindex()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"flashsearch-prune-{Guid.NewGuid():N}");
        string snapFile = Path.Combine(Path.GetTempPath(), $"flashsearch-prune-{Guid.NewGuid():N}.bin");
        Directory.CreateDirectory(tempDir);
        try
        {
            string keepFile = Path.Combine(tempDir, "keep_alpha.txt");
            string ghostFile = Path.Combine(tempDir, "ghost_alpha.txt");
            await File.WriteAllTextAsync(keepFile, "keep");
            await File.WriteAllTextAsync(ghostFile, "ghost");

            using (var engine1 = new FileSystemSearchEngine(new FileSystemSearchEngineOptions
            {
                InitialRoots = new[] { tempDir },
                LoadPersistedRoots = false,
                UseWindowsSearch = false,
                UseNtfsMft = false,
                EnableWatchers = false,
                EnableIndexSnapshot = true,
                RescanOnSnapshotLoad = true,
                SnapshotPath = snapFile
            }))
            {
                await engine1.InitializeAsync();
                var initial = await engine1.SearchAsync(new SearchQuery("alpha"));
                Assert.Equal(2, initial.Count);
            }

            File.Delete(ghostFile);

            using (var engine2 = new FileSystemSearchEngine(new FileSystemSearchEngineOptions
            {
                InitialRoots = new[] { tempDir },
                LoadPersistedRoots = false,
                UseWindowsSearch = false,
                UseNtfsMft = false,
                EnableWatchers = false,
                EnableIndexSnapshot = true,
                RescanOnSnapshotLoad = true,
                SnapshotPath = snapFile
            }))
            {
                await engine2.InitializeAsync();
                var pruned = await engine2.SearchAsync(new SearchQuery("alpha"));
                Assert.Single(pruned);
                Assert.Equal(keepFile, pruned[0].FullPath);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            if (File.Exists(snapFile)) File.Delete(snapFile);
        }
    }

    [Fact]
    public async Task WarmStart_ShouldReuseSnapshotAndApplyLiveRename()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"flashsearch-warm-{Guid.NewGuid():N}");
        var root = Directory.CreateDirectory(Path.Combine(temp, "files")).FullName;
        var original = Path.Combine(root, "original-name.txt");
        var renamed = Path.Combine(root, "renamed-file.txt");
        var offlineRemoved = Path.Combine(root, "offline-removed.txt");
        var originalFolder = Path.Combine(root, "original-folder");
        var renamedFolder = Path.Combine(root, "renamed-folder");
        var options = new FileSystemSearchEngineOptions
        {
            InitialRoots = [root],
            LoadPersistedRoots = false,
            UseWindowsSearch = false,
            UseNtfsMft = false,
            EnableWatchers = false,
            SnapshotPath = Path.Combine(temp, "index.bin")
        };

        try
        {
            await File.WriteAllTextAsync(original, "test");
            await File.WriteAllTextAsync(offlineRemoved, "test");
            Directory.CreateDirectory(originalFolder);
            await File.WriteAllTextAsync(Path.Combine(originalFolder, "nested-document.txt"), "test");
            using (var cold = new FileSystemSearchEngine(options))
            {
                await cold.InitializeAsync();
            }

            await File.WriteAllTextAsync(Path.Combine(root, "offline-addition.txt"), "test");
            File.Delete(offlineRemoved);
            using (var warm = new FileSystemSearchEngine(options with { EnableWatchers = true, EnableOfflineCatchUp = false }))
            {
                await warm.InitializeAsync();
                Assert.Single(await warm.SearchAsync(new SearchQuery("original name")));
                Assert.Empty(await warm.SearchAsync(new SearchQuery("offline addition")));
                Assert.Empty(await warm.SearchAsync(new SearchQuery("offline removed")));

                var indexChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                warm.IndexChanged += () => indexChanged.TrySetResult();
                File.Move(original, renamed);
                await indexChanged.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Empty(await warm.SearchAsync(new SearchQuery("original name")));
                Assert.Equal(renamed, Assert.Single(await warm.SearchAsync(new SearchQuery("renamed file"))).FullPath);

                indexChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Directory.Move(originalFolder, renamedFolder);
                await indexChanged.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(Path.Combine(renamedFolder, "nested-document.txt"),
                    Assert.Single(await warm.SearchAsync(new SearchQuery("nested document"))).FullPath);
            }

            using var reopened = new FileSystemSearchEngine(options);
            await reopened.InitializeAsync();
            Assert.Empty(await reopened.SearchAsync(new SearchQuery("original name")));
            Assert.Single(await reopened.SearchAsync(new SearchQuery("renamed file")));
            await reopened.ReindexAsync();
            Assert.Single(await reopened.SearchAsync(new SearchQuery("offline addition")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task WarmStart_ShouldCatchUpOfflineCreateRenameDeleteWithoutFullCrawl()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"flashsearch-catchup-{Guid.NewGuid():N}");
        var root = Directory.CreateDirectory(Path.Combine(temp, "files")).FullName;
        var toKeep = Path.Combine(root, "keep-existing.txt");
        var toRename = Path.Combine(root, "before-rename.txt");
        var renamed = Path.Combine(root, "after-rename.txt");
        var toDelete = Path.Combine(root, "to-delete.txt");
        var toCreate = Path.Combine(root, "offline-created.txt");
        var options = new FileSystemSearchEngineOptions
        {
            InitialRoots = [root],
            LoadPersistedRoots = false,
            UseWindowsSearch = false,
            UseNtfsMft = false,
            EnableWatchers = true,
            EnableOfflineCatchUp = true,
            SnapshotPath = Path.Combine(temp, "index.bin")
        };

        try
        {
            await File.WriteAllTextAsync(toKeep, "keep");
            await File.WriteAllTextAsync(toRename, "rename");
            await File.WriteAllTextAsync(toDelete, "delete");

            using (var cold = new FileSystemSearchEngine(options))
            {
                await cold.InitializeAsync();
            }

            File.WriteAllText(toCreate, "created");
            File.Move(toRename, renamed);
            File.Delete(toDelete);

            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var states = new System.Collections.Concurrent.ConcurrentQueue<IndexStateKind>();
            using var warm = new FileSystemSearchEngine(options);
            warm.ProgressChanged += progress =>
            {
                states.Enqueue(progress.State);
                if (progress.State == IndexStateKind.Ready && progress.IsComplete)
                {
                    readyTcs.TrySetResult();
                }
            };

            await warm.InitializeAsync();
            // Immediately usable from saved snapshot before catch-up finishes.
            Assert.Single(await warm.SearchAsync(new SearchQuery("keep existing")));
            Assert.Contains(IndexStateKind.LoadedSnapshot, states);

            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains(IndexStateKind.CatchingUp, states);
            Assert.Single(await warm.SearchAsync(new SearchQuery("offline created")));
            Assert.Single(await warm.SearchAsync(new SearchQuery("after rename")));
            Assert.Empty(await warm.SearchAsync(new SearchQuery("before rename")));
            Assert.Empty(await warm.SearchAsync(new SearchQuery("to delete")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task InterruptedStartup_ShouldResumePendingFoldersFromCheckpoint()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"flashsearch-checkpoint-{Guid.NewGuid():N}");
        var root = Directory.CreateDirectory(Path.Combine(temp, "root")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
        var snapshot = Path.Combine(temp, "index.bin");
        var options = new FileSystemSearchEngineOptions
        {
            InitialRoots = [root],
            SnapshotPath = snapshot,
            LoadPersistedRoots = false,
            UseWindowsSearch = false,
            UseNtfsMft = false,
            EnableWatchers = false,
            EnableStartupCheckpoints = true
        };
        try
        {
            File.WriteAllText(Path.Combine(root, "root-file.txt"), "root");
            for (int i = 0; i < 1_050; i++)
                File.WriteAllText(Path.Combine(child, $"child-{i:D4}.txt"), "child");

            using (var canceled = new CancellationTokenSource())
            using (var engine = new FileSystemSearchEngine(options))
            {
                engine.ProgressChanged += progress =>
                {
                    if (progress.FilesIndexed >= 1_024) canceled.Cancel();
                };
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.InitializeAsync(canceled.Token));
            }
            Assert.True(File.Exists(snapshot + ".pending.json"));
            File.WriteAllText(Path.Combine(root, "offline-addition.txt"), "new");

            using var reopened = new FileSystemSearchEngine(options);
            await reopened.InitializeAsync();
            Assert.Single(await reopened.SearchAsync(new SearchQuery("root file")));
            Assert.Single(await reopened.SearchAsync(new SearchQuery("child 1049")));
            Assert.Empty(await reopened.SearchAsync(new SearchQuery("offline addition")));
            Assert.True(File.Exists(snapshot));
            Assert.False(File.Exists(snapshot + ".pending.json"));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task RecordLaunch_ShouldBoostFrequentlyOpenedItem()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"flashsearch-freq-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string fileA = Path.Combine(tempDir, "budget_a.txt");
            string fileB = Path.Combine(tempDir, "budget_b.txt");
            await File.WriteAllTextAsync(fileA, "a");
            await File.WriteAllTextAsync(fileB, "b");

            using var engine = new FileSystemSearchEngine(new FileSystemSearchEngineOptions
            {
                InitialRoots = new[] { tempDir },
                LoadPersistedRoots = false,
                UseWindowsSearch = false,
                UseNtfsMft = false,
                EnableWatchers = false,
                EnableIndexSnapshot = false
            });

            await engine.InitializeAsync();
            engine.RecordLaunch(fileB);
            engine.RecordLaunch(fileB);

            var hits = await engine.SearchAsync(new SearchQuery("budget"));
            Assert.Equal(2, hits.Count);
            Assert.Equal(fileB, hits[0].FullPath);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PerVolumeIndex_ShouldPersistPerVolumeAndExcludeDisconnectedVolumes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"flashsearch-pervol-{Guid.NewGuid():N}");
        string indexDir = Path.Combine(Path.GetTempPath(), $"flashsearch-pervol-idx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string sampleFile = Path.Combine(tempDir, "portable_volume_item.txt");
            await File.WriteAllTextAsync(sampleFile, "hello volume");

            string volumeRoot = Path.GetPathRoot(tempDir)!;
            string? unmountedDrive = Enumerable.Range('Q', 10)
                .Select(c => $"{(char)c}:\\")
                .FirstOrDefault(d => !Directory.Exists(d));
            var roots = unmountedDrive is null
                ? new[] { tempDir }
                : new[] { tempDir, Path.Combine(unmountedDrive, "missing-folder") };

            using var engine = new FileSystemSearchEngine(new FileSystemSearchEngineOptions
            {
                InitialRoots = roots,
                LoadPersistedRoots = false,
                UseWindowsSearch = false,
                UseNtfsMft = false,
                EnableWatchers = false,
                EnableIndexSnapshot = true,
                EnableOfflineCatchUp = false,
                IndexDirectory = indexDir
            });

            await engine.InitializeAsync();
            var initialHits = await engine.SearchAsync(new SearchQuery("portable volume item"));
            Assert.Single(initialHits);
            Assert.Equal(sampleFile, initialHits[0].FullPath);

            var volumeBins = Directory.GetFiles(indexDir, "*.bin");
            Assert.Single(volumeBins);

            // Disconnecting the volume removes it from active memory/search while keeping its .bin on disk
            engine.HandleVolumeDisconnected(volumeRoot);
            Assert.Empty(await engine.SearchAsync(new SearchQuery("portable volume item")));
            Assert.True(File.Exists(volumeBins[0]));

            // Reconnecting the volume reloads its .bin and restores search results
            await engine.HandleVolumeConnectedAsync(volumeRoot);
            var restoredHits = await engine.SearchAsync(new SearchQuery("portable volume item"));
            Assert.Single(restoredHits);
            Assert.Equal(sampleFile, restoredHits[0].FullPath);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            if (Directory.Exists(indexDir)) Directory.Delete(indexDir, recursive: true);
        }
    }
}
