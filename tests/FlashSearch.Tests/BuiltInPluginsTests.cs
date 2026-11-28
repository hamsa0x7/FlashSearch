using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Plugins;
using FlashSearch.Core.Plugins.BuiltIn;
using ICSharpCode.SharpZipLib.Zip;
using Xunit;

namespace FlashSearch.Tests;

public sealed class BuiltInPluginsTests : IDisposable
{
    private readonly string _tempDir;

    public BuiltInPluginsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"FlashSearch_PluginTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("256 mb to gib", "GIB")]
    [InlineData("72 f to c", "°C")]
    [InlineData("10 km to mi", "MI")]
    [InlineData("100 usd to eur", "EUR")]
    [InlineData("3pm est to ist", "IST")]
    public async Task UnitConverterSearchProvider_ConvertsSupportedQueries(string rawQuery, string expectedToken)
    {
        var provider = new UnitConverterSearchProvider();
        var results = await provider.SearchAsync(new SearchQuery(rawQuery));

        Assert.Single(results);
        Assert.Contains(expectedToken, results[0].Name, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BrowserBookmarksSearchProvider_ParsesChromiumBookmarks()
    {
        var bookmarksPath = Path.Combine(_tempDir, "Bookmarks");
        File.WriteAllText(bookmarksPath, """
        {
          "roots": {
            "bookmark_bar": {
              "type": "folder",
              "children": [
                { "type": "url", "name": "FlashSearch Docs", "url": "https://example.com/flashsearch" },
                { "type": "url", "name": "Weather", "url": "https://weather.example.com" }
              ]
            }
          }
        }
        """);

        var provider = new BrowserBookmarksSearchProvider([bookmarksPath]);
        var results = await provider.SearchAsync(new SearchQuery("flashsearch"));

        Assert.Single(results);
        Assert.Equal("https://example.com/flashsearch", results[0].FullPath);
        Assert.Equal("URL", results[0].BadgeText);
    }

    [Fact]
    public async Task NotesSearchProvider_FindsMarkdownNotes()
    {
        var notesDir = Path.Combine(_tempDir, "Notes");
        Directory.CreateDirectory(notesDir);
        File.WriteAllText(Path.Combine(notesDir, "Architecture-Notes.md"), "# Architecture");
        File.WriteAllText(Path.Combine(notesDir, "Shopping.md"), "# Milk");

        var provider = new NotesSearchProvider([notesDir]);
        var results = await provider.SearchAsync(new SearchQuery("arch"));

        Assert.Single(results);
        Assert.Equal("Architecture-Notes", results[0].Name);
        Assert.Equal("NOTE", results[0].BadgeText);
    }

    [Fact]
    public async Task StashAndBentoPlugins_FlattenCopyHashAndUnarchiveWork()
    {
        var subA = Path.Combine(_tempDir, "A");
        var subB = Path.Combine(_tempDir, "B");
        var dest = Path.Combine(_tempDir, "Collected");
        Directory.CreateDirectory(subA);
        Directory.CreateDirectory(subB);

        var file1 = Path.Combine(subA, "report.txt");
        var file2 = Path.Combine(subB, "report.txt");
        File.WriteAllText(file1, "alpha");
        File.WriteAllText(file2, "beta");

        var flatten = new BatchFlattenStashPlugin();
        var flattenResult = await flatten.ExecuteAsync([file1, file2], dest);
        Assert.True(flattenResult.Success);
        Assert.Equal(2, flattenResult.OutputPaths?.Count);
        Assert.True(File.Exists(Path.Combine(dest, "report.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "report (1).txt")));

        var copyLinks = new CopyPathsStashPlugin();
        var copyResult = await copyLinks.ExecuteAsync([file1]);
        Assert.True(copyResult.Success);
        Assert.Contains("[report.txt](file:///", copyResult.ClipboardText);

        var hashPlugin = new FileHashBentoPlugin();
        var hashResult = await hashPlugin.ExecuteAsync([file1]);
        Assert.True(hashResult.Success);
        Assert.Contains("report.txt:", hashResult.ClipboardText);

        var zipPath = Path.Combine(_tempDir, "bundle.zip");
        using (var zipStream = new ZipOutputStream(File.Create(zipPath)))
        {
            zipStream.PutNextEntry(new ZipEntry("hello.txt"));
            var bytes = "hello zip"u8.ToArray();
            zipStream.Write(bytes, 0, bytes.Length);
            zipStream.CloseEntry();
        }

        var extractDir = Path.Combine(_tempDir, "Extracted");
        var unarchive = new UnarchiveBentoPlugin();
        var unarchiveResult = await unarchive.ExecuteAsync([zipPath], extractDir);
        Assert.True(unarchiveResult.Success);
        Assert.Equal("hello zip", File.ReadAllText(Path.Combine(extractDir, "hello.txt")));
    }

    [Fact]
    public async Task OcrAndRegistry_RespectsAiToggleAndExtractsMatches()
    {
        var receiptPath = Path.Combine(_tempDir, "receipt_2026.png");
        File.WriteAllBytes(receiptPath, [1, 2, 3, 4]);

        var statePath = Path.Combine(_tempDir, "plugins-state.json");
        var registry = new PluginRegistry(new PluginStateStore(statePath));
        var ocrPlugin = new OcrImageSearchPlugin(
            new FakeOcrExtractor(new Dictionary<string, string>
            {
                [receiptPath] = "ACME Coffee Shop\nTotal: $14.50\nInvoice #9921"
            }),
            Path.Combine(_tempDir, "ocr-cache.json"));
        registry.Register(ocrPlugin);

        var disabledResults = await registry.QueryAiPluginsAsync(
            new SearchQuery("Invoice"),
            [receiptPath],
            aiEnabled: false);
        Assert.Empty(disabledResults);

        var enabledResults = await registry.QueryAiPluginsAsync(
            new SearchQuery("Invoice"),
            [receiptPath],
            aiEnabled: true);
        Assert.Single(enabledResults);
        Assert.Equal("OCR", enabledResults[0].BadgeText);
        Assert.Equal("Invoice", enabledResults[0].ContentMatchText);
        Assert.Contains("#9921", enabledResults[0].ContentSnippetAfter);
    }

    [Fact]
    public async Task DocumentSummaryPlugin_ExtractsThreeBulletSummary()
    {
        var docPath = Path.Combine(_tempDir, "notes.md");
        File.WriteAllText(docPath, "First important line\nSecond key takeaway\nThird action item\nFourth extra line");

        var summarizer = new DocumentSummaryPlugin();
        var summary = await summarizer.SummarizeAsync(docPath);

        Assert.NotNull(summary);
        var lines = summary!.Split(Environment.NewLine);
        Assert.Equal(3, lines.Length);
        Assert.All(lines, l => Assert.StartsWith("• ", l));
    }

    private sealed class FakeOcrExtractor : IOcrTextExtractor
    {
        private readonly Dictionary<string, string> _texts;

        public FakeOcrExtractor(Dictionary<string, string> texts) => _texts = texts;

        public Task<string?> ExtractTextAsync(string imagePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(_texts.TryGetValue(imagePath, out var text) ? text : null);
    }
}
