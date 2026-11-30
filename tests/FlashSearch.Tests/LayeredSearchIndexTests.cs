using System;
using System.IO;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;
using Xunit;

namespace FlashSearch.Tests;

public class LayeredSearchIndexTests
{
    [Fact]
    public void TrigramRoaringIndex_ShouldIntersectRarestFirstAndFilterByCategoryAndExtension()
    {
        var index = new TrigramRoaringIndex();
        index.Add(0, SearchTextNormalizer.Normalize("quarterly-report.pdf"), ".pdf", false, false, false, FileCategory.Documents);
        index.Add(1, SearchTextNormalizer.Normalize("quarterly-report.cs"), ".cs", false, false, false, FileCategory.Code);
        index.Add(2, SearchTextNormalizer.Normalize("annual-budget.xlsx"), ".xlsx", false, false, false, FileCategory.Documents);

        Assert.True(index.TryQueryCandidates(["REPORT"], FileCategory.Documents, ".pdf", 50, out var pdfOnly));
        Assert.Equal(new uint[] { 0 }, pdfOnly);

        index.Remove(0);
        Assert.True(index.TryQueryCandidates(["REPORT"], FileCategory.All, null, 50, out var afterRemove));
        Assert.Equal(new uint[] { 1 }, afterRemove);
    }

    [Fact]
    public void PrefixFstIndex_ShouldSupportShortPrefixAndTypoRecovery()
    {
        var fst = new PrefixFstIndex();
        fst.Add(10, "QUARTERLY-REPORT.PDF");
        fst.Add(11, "QUICK-NOTES.TXT");

        var shortPrefix = fst.QueryExactOrPrefix("QU", 10);
        Assert.Contains(10u, shortPrefix);
        Assert.Contains(11u, shortPrefix);

        var typo = fst.QueryFuzzy("QUARTELRY", maxEditDistance: 2, maxCandidates: 10);
        Assert.Contains(10u, typo);
    }

    [Fact]
    public void SmithWatermanScorer_ShouldPreferExactAndWordBoundaryOverPathOnly()
    {
        int exactScore = SmithWatermanScorer.ScoreCandidate(
            "report.pdf", "REPORT.PDF", @"C:\WORK\REPORT.PDF", "REPORT.PDF", ["REPORT.PDF"], 2, 0, false);
        int boundaryScore = SmithWatermanScorer.ScoreCandidate(
            "quarterly-report.pdf", "QUARTERLY-REPORT.PDF", @"C:\WORK\QUARTERLY-REPORT.PDF", "REPORT", ["REPORT"], 2, 0, false);
        int pathOnlyScore = SmithWatermanScorer.ScoreCandidate(
            "notes.txt", "NOTES.TXT", @"C:\REPORT\NOTES.TXT", "REPORT", ["REPORT"], 2, 200, false);

        Assert.True(exactScore > boundaryScore);
        Assert.True(boundaryScore > pathOnlyScore);
    }

    [Fact]
    public void MemoryMappedSnapshot_ShouldReplayWriteAheadLogAfterReload()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "flashsearch-wal-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string snapshotPath = Path.Combine(tempDir, "arena.bin");

        try
        {
            using (var arena = new SearchArena(32, 512))
            {
                uint root = arena.AddRecord(SearchRecord.RootParentId, "C:", true, false, false, false, FileCategory.Folders, 0);
                uint oldId = arena.AddRecord(root, "initial-report.pdf", false, false, false, false, FileCategory.Documents, 100);
                Assert.True(arena.TrySaveSnapshot(snapshotPath));

                // Simulate incremental watcher updates logged to WAL without rewriting the snapshot
                arena.AttachWriteAheadLog(snapshotPath);
                arena.AddRecord(root, "wal-added-budget.xlsx", false, false, false, false, FileCategory.Documents, 200);
                arena.RemoveRecord(oldId);
            }

            using (var reopened = new SearchArena(32, 512))
            {
                Assert.True(reopened.TryLoadSnapshot(snapshotPath));
                Assert.Empty(reopened.Query("initial-report"));
                var added = Assert.Single(reopened.Query("wal-added-budget"));
                Assert.Equal("wal-added-budget.xlsx", added.Name);
            }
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
