using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Plugins.BuiltIn;
using FlashSearch.Core.Services;
using Xunit;

namespace FlashSearch.Tests;

public class ReferencePortsTests
{
    [Fact]
    public void QueryFilterParser_ShouldParseDrivePrefixParentDirAndEncodingContent()
    {
        var parsed = QueryFilterParser.Parse(@"c,d:src\main utf16content:HelloWorld");

        Assert.NotNull(parsed.DriveLetters);
        Assert.Equal(new[] { 'C', 'D' }, parsed.DriveLetters);
        Assert.Equal("src", parsed.ParentDirTerm);
        Assert.Equal("main", parsed.CleanQuery);
        Assert.Equal(ContentEncodingMode.Utf16Le, parsed.ContentEncoding);
        Assert.Equal("HelloWorld", parsed.ContentTerm);

        var matching = new SearchResultItem { Name = "main.cs", FullPath = @"D:\repo\src\main.cs" };
        var wrongDrive = new SearchResultItem { Name = "main.cs", FullPath = @"E:\repo\src\main.cs" };
        var wrongParent = new SearchResultItem { Name = "main.cs", FullPath = @"D:\repo\docs\main.cs" };

        Assert.True(parsed.MatchesItem(matching));
        Assert.False(parsed.MatchesItem(wrongDrive));
        Assert.False(parsed.MatchesItem(wrongParent));
    }

    [Fact]
    public void SimdContentScanner_ShouldDetectAndSearchBomlessUtf16LeAndUtf16Be()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"FlashSearch_Enc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string utf16LePath = Path.Combine(tempDir, "bomless_le.txt");
            byte[] leBytes = Encoding.Unicode.GetBytes("First line\nTokenNeedleValue here\nThird line");
            File.WriteAllBytes(utf16LePath, leBytes);

            Assert.Equal(ContentEncodingMode.Utf16Le, SimdContentScanner.DetectEncoding(leBytes, out bool leBinary));
            Assert.False(leBinary);

            byte[] needle = Encoding.UTF8.GetBytes("tokenneedlevalue");
            Assert.True(SimdContentScanner.TryFindFirstMatchWithSnippet(
                utf16LePath, needle, 1024 * 1024, null, ContentEncodingMode.Auto,
                out int lineNumber, out _, out string matchText, out _));
            Assert.Equal(2, lineNumber);
            Assert.Equal("TokenNeedleValue", matchText);

            string utf16BePath = Path.Combine(tempDir, "bom_be.txt");
            byte[] bePreamble = Encoding.BigEndianUnicode.GetPreamble();
            byte[] beBody = Encoding.BigEndianUnicode.GetBytes("Header\nBigEndianNeedle\nFooter");
            byte[] beAll = new byte[bePreamble.Length + beBody.Length];
            bePreamble.CopyTo(beAll, 0);
            beBody.CopyTo(beAll, bePreamble.Length);
            File.WriteAllBytes(utf16BePath, beAll);

            Assert.True(SimdContentScanner.TryFindFirstMatchWithSnippet(
                utf16BePath, Encoding.UTF8.GetBytes("bigendianneedle"), 1024 * 1024, null, ContentEncodingMode.Auto,
                out int beLine, out _, out string beMatch, out _));
            Assert.Equal(2, beLine);
            Assert.Equal("BigEndianNeedle", beMatch);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SearchArena_ShouldFindShortSubstringsWithCharBitmaskPrefilter()
    {
        using var arena = new SearchArena(64, 4096);
        uint root = arena.AddRecord(SearchRecord.RootParentId, "C:", true, false, false, false, FileCategory.Folders, 0);
        arena.AddRecord(root, "alpha_zx_report.txt", false, false, false, false, FileCategory.Documents, 100);
        arena.AddRecord(root, "beta_notes.txt", false, false, false, false, FileCategory.Documents, 100);

        var hits = arena.Query("zx", FileCategory.All, 10);
        Assert.Single(hits);
        Assert.Equal("alpha_zx_report.txt", hits[0].Name);
    }

    [Fact]
    public async Task DuplicateFinderService_ShouldGroupByteIdenticalFilesAndExcludeDifferentContent()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"FlashSearch_Dup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string a = Path.Combine(tempDir, "a.bin");
            string b = Path.Combine(tempDir, "b.bin");
            string c = Path.Combine(tempDir, "c.bin");

            byte[] shared = new byte[4096];
            Array.Fill(shared, (byte)0x41);
            byte[] differentSameSize = new byte[4096];
            Array.Fill(differentSameSize, (byte)0x42);

            await File.WriteAllBytesAsync(a, shared);
            await File.WriteAllBytesAsync(b, shared);
            await File.WriteAllBytesAsync(c, differentSameSize);

            var groups = await DuplicateFinderService.FindDuplicatesAsync([a, b, c]);
            Assert.Single(groups);
            Assert.Equal(4096, groups[0].FileSizeBytes);
            Assert.Equal(4096, groups[0].ReclaimableBytes);
            Assert.Equal(2, groups[0].FilePaths.Count);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WindowSwitcherSearchProvider_ShouldParseSwitchPrefix()
    {
        Assert.True(WindowSwitcherSearchProvider.TryExtractWindowFilter("switch:code.main", out string filter1));
        Assert.Equal("code.main", filter1);

        Assert.True(WindowSwitcherSearchProvider.TryExtractWindowFilter("window:", out string filter2));
        Assert.Equal(string.Empty, filter2);

        Assert.False(WindowSwitcherSearchProvider.TryExtractWindowFilter("quarterly report", out _));
    }

    [Fact]
    public void SmithWatermanScorer_BoundedMyersLevenshtein64_ShouldComputeExactEditDistance()
    {
        Assert.Equal(0, SmithWatermanScorer.BoundedMyersLevenshtein64("quarterly", "quarterly"));
        Assert.Equal(1, SmithWatermanScorer.BoundedMyersLevenshtein64("quaterly", "quarterly"));
        Assert.Equal(2, SmithWatermanScorer.BoundedMyersLevenshtein64("qarterl", "quarterly"));
    }

    [Fact]
    public void SemanticVectorIndex_BinaryQuantizationAndPopCountHamming_ShouldPreserveSimilarityOrder()
    {
        float[] query = [1.0f, -1.0f, 1.0f, -1.0f, 0.5f, 0.5f, -0.5f, -0.5f];
        float[] close = [0.8f, -0.2f, 0.9f, -0.7f, 0.1f, 0.3f, -0.1f, -0.9f];
        float[] far = [-1.0f, 1.0f, -1.0f, 1.0f, -0.5f, -0.5f, 0.5f, 0.5f];

        ulong[] qBin = SemanticVectorIndex.QuantizeBinary(query);
        ulong[] cBin = SemanticVectorIndex.QuantizeBinary(close);
        ulong[] fBin = SemanticVectorIndex.QuantizeBinary(far);

        Assert.Equal(0, SemanticVectorIndex.HammingDistance(qBin, cBin));
        Assert.Equal(8, SemanticVectorIndex.HammingDistance(qBin, fBin));
    }

    [Fact]
    public void PrefixFstIndex_SaveAndLoadMmap_ShouldQueryZeroCopyAndMaterializeOnMutation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "fs_fst_mmap_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var fstPath = Path.Combine(tempDir, "prefix.fst");

        try
        {
            using (var writer = new PrefixFstIndex())
            {
                writer.Add(1, "alpha");
                writer.Add(2, "alpha_beta");
                writer.Add(3, "alphabet");
                writer.Add(4, "beta");
                Assert.True(writer.SaveMmap(fstPath));
            }

            using var reader = new PrefixFstIndex();
            Assert.True(reader.TryLoadMmap(fstPath));
            Assert.Equal(4, reader.UniqueKeyCount);

            var prefixMatches = reader.QueryExactOrPrefix("alp", 10);
            Assert.Equal(3, prefixMatches.Count);
            Assert.Contains(1u, prefixMatches);
            Assert.Contains(2u, prefixMatches);
            Assert.Contains(3u, prefixMatches);

            var fuzzyMatches = reader.QueryFuzzy("alpa", 1, 10);
            Assert.Contains(1u, fuzzyMatches);

            reader.Add(5, "alpinist");
            var updatedMatches = reader.QueryExactOrPrefix("alp", 10);
            Assert.Equal(4, updatedMatches.Count);
            Assert.Contains(5u, updatedMatches);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void NtfsMftIndexProvider_TryOpenLiveUsnSession_ShouldHandleAccessOrReturnValidSession()
    {
        var provider = new NtfsMftIndexProvider();
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        using var session = provider.TryOpenLiveUsnSession(root, [root]);
        if (session is not null)
        {
            _ = session.PollDelta(CancellationToken.None, out _);
            Assert.Equal(root, session.VolumeRoot);
        }
    }
}
