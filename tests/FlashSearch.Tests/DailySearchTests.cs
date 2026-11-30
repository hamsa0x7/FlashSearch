using System;
using System.IO;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;
using Xunit;

namespace FlashSearch.Tests;

public class DailySearchTests
{
    [Fact]
    public void QueryFilterParser_ShouldParseComposableFiltersAndPreserveTerms()
    {
        var parsed = QueryFilterParser.Parse("quarterly ext:pdf,docx in:finance type:docs size:>1kb modified:7d");

        Assert.Equal("quarterly", parsed.CleanQuery);
        Assert.Equal(FileCategory.Documents, parsed.Category);
        Assert.Equal([".pdf", ".docx"], parsed.Extensions);
        Assert.Equal("finance", parsed.PathContains);
        Assert.Equal(1024L, parsed.MinSizeBytes);
        Assert.NotNull(parsed.ModifiedAfterUtc);
    }

    [Fact]
    public async Task Engine_ShouldFilterByComposableFiltersAndReturnHighlightedContentLine()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "flashsearch-daily-test-" + Guid.NewGuid().ToString("N"));
        string srcDir = Path.Combine(tempRoot, "src");
        string docsDir = Path.Combine(tempRoot, "docs");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(docsDir);

        string csFile = Path.Combine(srcDir, "Worker.cs");
        string mdFile = Path.Combine(docsDir, "notes.md");
        await File.WriteAllTextAsync(csFile, "line1\nline2\n// TODO: optimize batching\nline4\n");
        await File.WriteAllTextAsync(mdFile, "line1\n// TODO: update docs\n");

        try
        {
            using var engine = new FileSystemSearchEngine(new FileSystemSearchEngineOptions
            {
                InitialRoots = [tempRoot],
                LoadPersistedRoots = false,
                UseWindowsSearch = false,
                UseNtfsMft = false,
                EnableWatchers = false
            });
            await engine.InitializeAsync();

            // Composable filename filter: ext:cs in:src
            var fileHits = await engine.SearchAsync(new SearchQuery("Worker ext:cs in:src"));
            var worker = Assert.Single(fileHits);
            Assert.Equal("Worker.cs", worker.Name);

            // Composable content search: content:TODO ext:cs
            var contentHits = await engine.SearchAsync(new SearchQuery("content:TODO ext:cs"));
            var hit = Assert.Single(contentHits);
            Assert.Equal("Worker.cs", hit.Name);
            Assert.True(hit.HasContentMatch);
            Assert.Equal(3, hit.ContentLineNumber);
            Assert.Equal("TODO", hit.ContentMatchText);
            Assert.Contains("optimize batching", hit.ContentSnippetAfter);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
