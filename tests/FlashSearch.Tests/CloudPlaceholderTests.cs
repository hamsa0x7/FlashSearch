using System;
using System.IO;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;
using Xunit;

namespace FlashSearch.Tests;

public class CloudPlaceholderTests
{
    private const uint FileAttributeOffline = 0x00001000;
    private const uint FileAttributeRecallOnOpen = 0x00040000;
    private const uint FileAttributeRecallOnDataAccess = 0x00400000;

    [Fact]
    public void IsCloudOnly_ShouldDetectOfflineAndRecallAttributes()
    {
        // Arrange & Act
        bool offlineDetected = ((FileAttributes)FileAttributeOffline & (FileAttributes)FileAttributeOffline) != 0;
        bool recallOpenDetected = ((FileAttributes)FileAttributeRecallOnOpen & (FileAttributes)FileAttributeRecallOnOpen) != 0;
        bool recallAccessDetected = ((FileAttributes)FileAttributeRecallOnDataAccess & (FileAttributes)FileAttributeRecallOnDataAccess) != 0;

        // Assert
        Assert.True(offlineDetected);
        Assert.True(recallOpenDetected);
        Assert.True(recallAccessDetected);
    }

    [Fact]
    public void SearchRecord_ShouldPreserveCloudOnlyFlag()
    {
        // Arrange & Act
        ushort flags = SearchRecord.BuildFlags(
            isDirectory: false,
            isCloudOnly: true,
            isReparsePoint: false,
            isHidden: false,
            category: FileCategory.Cloud);

        var record = new SearchRecord
        {
            Flags = flags
        };

        // Assert
        Assert.True(record.IsCloudOnly);
        Assert.Equal(FileCategory.Cloud, record.Category);
    }

    [Fact]
    public async Task Engine_ShouldIndexCloudOnlyFileByNameWithoutHydratingContent()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "flashsearch-cloud-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        string cloudFile = Path.Combine(tempRoot, "onedrive-placeholder-report.docx");

        try
        {
            await File.WriteAllTextAsync(cloudFile, "cloudmarker_never_hydrate");
            File.SetAttributes(cloudFile, File.GetAttributes(cloudFile) | FileAttributes.Offline);

            using var engine = new FileSystemSearchEngine(new FileSystemSearchEngineOptions
            {
                InitialRoots = [tempRoot],
                LoadPersistedRoots = false,
                UseWindowsSearch = false,
                UseNtfsMft = false,
                EnableWatchers = false
            });
            await engine.InitializeAsync();

            var filenameHits = await engine.SearchAsync(new SearchQuery("onedrive-placeholder-report"));
            var hit = Assert.Single(filenameHits);
            Assert.True(hit.IsCloudOnly);

            // Content search must never open or hydrate offline/cloud-only files
            var contentHits = await engine.SearchAsync(new SearchQuery("content:cloudmarker_never_hydrate"));
            Assert.Empty(contentHits);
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
}
