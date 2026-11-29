using System;
using System.IO;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Plugins.BuiltIn;
using FlashSearch.Core.Services;
using Xunit;

namespace FlashSearch.Tests;

public class CompleteAdoptionsTests
{
    [Fact]
    public async Task SimdContentScanner_FindAllMatches_ShouldReturnAllOccurrencesWithLineAndColumn()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"flashsearch-multi-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(tempFile, "alpha beta\ngamma timeout delta\nsecond timeout here and timeout again\n");

            var matches = SimdContentScanner.FindAllMatches(tempFile, "timeout");
            Assert.Equal(3, matches.Count);
            Assert.Equal(2, matches[0].LineNumber);
            Assert.Equal(7, matches[0].ColumnNumber);
            Assert.Equal(3, matches[1].LineNumber);
            Assert.Equal(8, matches[1].ColumnNumber);
            Assert.Equal(3, matches[2].LineNumber);
            Assert.Equal(25, matches[2].ColumnNumber);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task SimdContentScanner_FindAllMatches_ShouldSupportRegexAndMultiline()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"flashsearch-regex-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(tempFile, "start_block\n  inner_value = 42\nend_block\n");

            var matches = SimdContentScanner.FindAllMatches(
                tempFile,
                @"start_block.*?end_block",
                isRegex: true,
                multiline: true);

            Assert.Single(matches);
            Assert.Equal(1, matches[0].LineNumber);
            Assert.Equal(1, matches[0].ColumnNumber);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task GitIgnoreMatcher_ShouldRespectIgnoredAndNegatedPatterns()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"flashsearch-gi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempDir, ".gitignore"), "*.log\n!keep.log\nbuild/\n");
            string ignoredLog = Path.Combine(tempDir, "debug.log");
            string keptLog = Path.Combine(tempDir, "keep.log");
            string buildFile = Path.Combine(tempDir, "build", "out.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(buildFile)!);
            await File.WriteAllTextAsync(ignoredLog, "x");
            await File.WriteAllTextAsync(keptLog, "x");
            await File.WriteAllTextAsync(buildFile, "x");

            var matcher = new GitIgnoreMatcher();
            Assert.True(matcher.IsIgnored(ignoredLog));
            Assert.False(matcher.IsIgnored(keptLog));
            Assert.True(matcher.IsIgnored(buildFile));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void QueryFilterParser_ShouldParseRegexContentRegexMultilineAndNoIgnore()
    {
        var parsed = QueryFilterParser.Parse(@"regex:^report_\d+\.pdf$ contentregex:err\d+ multiline:true noignore:true");
        Assert.NotNull(parsed.NameRegex);
        Assert.True(parsed.ContentIsRegex);
        Assert.True(parsed.ContentMultiline);
        Assert.False(parsed.RespectGitIgnore);
        Assert.Equal(@"err\d+", parsed.ContentTerm);
    }

    [Fact]
    public async Task DocumentSummaryPlugin_ShouldExtractTfIdfRankedLines()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"flashsearch-sum-{Guid.NewGuid():N}.md");
        try
        {
            await File.WriteAllTextAsync(tempFile,
                "# Architecture Overview\n" +
                "short\n" +
                "The storage engine uses an append-only write-ahead log for crash recovery.\n" +
                "Another filler line with generic words only.\n" +
                "The crash recovery pipeline replays WAL records into the memory arena.\n");

            var plugin = new DocumentSummaryPlugin();
            string? summary = await plugin.SummarizeAsync(tempFile);
            Assert.NotNull(summary);
            Assert.Contains("write-ahead log", summary);
            Assert.Contains("crash recovery", summary);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task SemanticFileSearchPlugin_ShouldRetrieveRelatedFileViaHnsw()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"flashsearch-sem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string invoice = Path.Combine(tempDir, "quarterly_invoice_2026.pdf");
            string photo = Path.Combine(tempDir, "sunset_beach.jpg");
            await File.WriteAllTextAsync(invoice, "pdf");
            await File.WriteAllTextAsync(photo, "jpg");

            using var plugin = new SemanticFileSearchPlugin();
            var hits = await plugin.SearchAsync(new SearchQuery("invoice"), [invoice, photo]);
            Assert.Contains(hits, h => h.FullPath == invoice);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DuplicateFinderBentoPlugin_ShouldReportReclaimableDuplicates()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"flashsearch-dup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string f1 = Path.Combine(tempDir, "a.txt");
            string f2 = Path.Combine(tempDir, "b.txt");
            await File.WriteAllTextAsync(f1, "identical-payload-123456");
            await File.WriteAllTextAsync(f2, "identical-payload-123456");

            var plugin = new DuplicateFinderBentoPlugin();
            var res = await plugin.ExecuteAsync([tempDir]);
            Assert.True(res.Success);
            Assert.Contains("1 duplicate group", res.Message);
            Assert.NotNull(res.OutputPaths);
            Assert.Equal(2, res.OutputPaths!.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PrefixFstIndex_Freeze_ShouldServePrefixAndFuzzyFromBytePackedStorage()
    {
        using var fst = new PrefixFstIndex();
        fst.Add(1, "QUARTERLY_REPORT.PDF");
        fst.Add(2, "QUARTERLY_SUMMARY.DOCX");
        fst.Freeze();

        Assert.True(fst.UniqueKeyCount > 0);
        var prefixHits = fst.QueryExactOrPrefix("QUART", 10);
        Assert.Contains(1u, prefixHits);
        Assert.Contains(2u, prefixHits);

        var fuzzyHits = fst.QueryFuzzy("QUARTELRY", 2, 10);
        Assert.Contains(1u, fuzzyHits);
    }

    [Fact]
    public void QueryFilterParser_ShouldParseOrWildcardsAttribAndDupe()
    {
        var parsedOr = QueryFilterParser.Parse("alpha | beta");
        Assert.NotNull(parsedOr.OrTerms);
        Assert.Equal(2, parsedOr.OrTerms!.Count);
        Assert.Equal("alpha", parsedOr.OrTerms[0]);
        Assert.Equal("beta", parsedOr.OrTerms[1]);

        var parsedWild = QueryFilterParser.Parse("report_202?.pdf attrib:hr dupe:true");
        Assert.NotNull(parsedWild.WildcardRegex);
        Assert.True(parsedWild.WildcardRegex!.IsMatch("report_2026.pdf"));
        Assert.False(parsedWild.WildcardRegex.IsMatch("report_20267.pdf"));
        Assert.Equal(FileAttributes.Hidden | FileAttributes.ReadOnly, parsedWild.RequiredAttributes);
        Assert.True(parsedWild.DuplicatesOnly);
        Assert.Equal(FileCategory.Duplicates, parsedWild.Category);
    }

    [Fact]
    public async Task SearchEngine_ShouldSupportWholeIndexDuplicatesAndOrQueries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"flashsearch-or-dup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string f1 = Path.Combine(tempDir, "alpha_one.txt");
            string f2 = Path.Combine(tempDir, "alpha_copy.txt");
            string f3 = Path.Combine(tempDir, "beta_unique.txt");
            await File.WriteAllTextAsync(f1, "duplicate-content-payload");
            await File.WriteAllTextAsync(f2, "duplicate-content-payload");
            await File.WriteAllTextAsync(f3, "unique-beta-payload-12345");

            using var engine = new FileSystemSearchEngine(new FileSystemSearchEngineOptions
            {
                InitialRoots = [tempDir],
                LoadPersistedRoots = false,
                UseWindowsSearch = false,
                UseNtfsMft = false,
                EnableWatchers = false,
                EnableIndexSnapshot = false
            });
            await engine.InitializeAsync();

            var dupHits = await engine.SearchAsync(new SearchQuery(string.Empty, FileCategory.Duplicates));
            Assert.Equal(2, dupHits.Count);
            Assert.Contains(dupHits, h => h.BadgeText == "KEEP");
            Assert.Contains(dupHits, h => h.BadgeText == "DEL");

            var orHits = await engine.SearchAsync(new SearchQuery("alpha_one | beta_unique"));
            Assert.Equal(2, orHits.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GitIgnoreMatcher_ShouldAlsoRespectRgIgnore()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"flashsearch-rgi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempDir, ".rgignore"), "*.tmp\n");
            string tmpFile = Path.Combine(tempDir, "cache.tmp");
            await File.WriteAllTextAsync(tmpFile, "x");

            var matcher = new GitIgnoreMatcher();
            Assert.True(matcher.IsIgnored(tmpFile));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FlashSearchPaths_ShouldUsePortableDataDirectoryWhenEnvVarIsSet()
    {
        string? prev = Environment.GetEnvironmentVariable("FLASHSEARCH_PORTABLE");
        try
        {
            Environment.SetEnvironmentVariable("FLASHSEARCH_PORTABLE", "1");
            Assert.True(FlashSearchPaths.IsPortableMode);
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "data"), FlashSearchPaths.DataDirectory);
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "data", "app-settings.json"),
                FlashSearchPaths.GetDataFile("app-settings.json"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("FLASHSEARCH_PORTABLE", prev);
        }
    }
}
