using System;
using System.IO;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;
using Xunit;

namespace FlashSearch.Tests;

public class StashBatchTests
{
    [Fact]
    public void StashBatchService_ShouldDetectReadyMissingCloudOnlyAndDuplicateNames()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "flashsearch-stash-test-" + Guid.NewGuid().ToString("N"));
        string dirA = Path.Combine(tempRoot, "A");
        string dirB = Path.Combine(tempRoot, "B");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        string readyA = Path.Combine(dirA, "report.pdf");
        string readyB = Path.Combine(dirB, "report.pdf");
        string cloudFile = Path.Combine(dirA, "cloud.docx");
        string missingFile = Path.Combine(dirA, "deleted.txt");

        File.WriteAllText(readyA, "hello");
        File.WriteAllText(readyB, "world!");
        File.WriteAllText(cloudFile, "offline");
        File.SetAttributes(cloudFile, File.GetAttributes(cloudFile) | FileAttributes.Offline);

        try
        {
            var items = new[]
            {
                new StashedItem { Name = "report.pdf", FullPath = readyA, SizeBytes = 5 },
                new StashedItem { Name = "report.pdf", FullPath = readyB, SizeBytes = 6 },
                new StashedItem { Name = "cloud.docx", FullPath = cloudFile, SizeBytes = 7 },
                new StashedItem { Name = "deleted.txt", FullPath = missingFile, SizeBytes = 10 },
            };

            var report = StashBatchService.RunPreflight(items);
            Assert.Equal(4, report.TotalItems);
            Assert.Equal(2, report.ReadyCount);
            Assert.Equal(1, report.CloudOnlyCount);
            Assert.Equal(1, report.MissingCount);
            Assert.Equal(2, report.DuplicateNameCount);
            Assert.Equal(11, report.TotalBytes);

            string jsonPath = Path.Combine(tempRoot, "manifest.json");
            string csvPath = Path.Combine(tempRoot, "manifest.csv");
            StashBatchService.ExportManifest(jsonPath, items);
            StashBatchService.ExportManifest(csvPath, items);

            Assert.Contains("report.pdf", File.ReadAllText(jsonPath));
            Assert.Contains("CloudOnly", File.ReadAllText(csvPath));
        }
        finally
        {
            if (File.Exists(cloudFile))
            {
                File.SetAttributes(cloudFile, FileAttributes.Normal);
            }
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void StashHistoryStore_ShouldSaveAndRestoreLatestSnapshot()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "flashsearch-history-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string historyPath = Path.Combine(tempDir, "stash-history.json");

        try
        {
            var store = new StashHistoryStore(historyPath);
            var items = new[]
            {
                new StashedItem { Name = "a.txt", FullPath = @"C:\Temp\a.txt", SizeBytes = 123, FormattedSize = "123 B" },
                new StashedItem { Name = "b.txt", FullPath = @"C:\Temp\b.txt", SizeBytes = 456, FormattedSize = "456 B" },
            };

            var saved = store.SaveSnapshot(items, "Test batch");
            Assert.NotNull(saved);

            var latest = store.GetLatest();
            Assert.NotNull(latest);
            Assert.Equal(2, latest.Items.Count);
            Assert.Equal("a.txt", latest.Items[0].Name);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
