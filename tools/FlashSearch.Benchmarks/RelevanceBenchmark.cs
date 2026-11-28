using System.Diagnostics;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;

namespace FlashSearch.Benchmarks;

internal sealed record RelevanceCaseResult(string CaseName, bool Passed, double ElapsedMilliseconds, string Detail);

internal sealed record RelevanceSuiteReport(int PassedCount, int TotalCount, RelevanceCaseResult[] Cases);

internal static class RelevanceBenchmark
{
    public static RelevanceSuiteReport Run()
    {
        using var arena = new SearchArena(2_048, 65_536);

        uint root = arena.AddRecord(SearchRecord.RootParentId, "C:", true, false, false, false, FileCategory.Folders, 0);
        uint work = arena.AddRecord(root, "Work", true, false, false, false, FileCategory.Folders, 0);
        uint docs = arena.AddRecord(work, "Reports", true, false, false, false, FileCategory.Folders, 0);
        uint archive = arena.AddRecord(work, "Archive", true, false, false, false, FileCategory.Folders, 0);

        arena.AddRecord(docs, "report.pdf", false, false, false, false, FileCategory.Documents, 1024);
        arena.AddRecord(docs, "quarterly-report-2026.pdf", false, false, false, false, FileCategory.Documents, 4096);
        arena.AddRecord(docs, "QuarterlyReportSummary.docx", false, false, false, false, FileCategory.Documents, 2048);
        arena.AddRecord(docs, "résumé-2026.pdf", false, false, false, false, FileCategory.Documents, 1500);
        arena.AddRecord(archive, "notes.txt", false, false, false, false, FileCategory.Documents, 256);
        arena.AddRecord(docs, "SearchArena.cs", false, false, false, false, FileCategory.Code, 8192);

        // Add noise records so ranking & candidate retrieval are exercised
        for (int i = 0; i < 1_000; i++)
        {
            arena.AddRecord(archive, $"filler-document-{i:D4}.tmp", false, false, false, false, FileCategory.Other, 64);
        }

        var cases = new List<RelevanceCaseResult>
        {
            Check("Exact match ranks first", arena, "report.pdf", FileCategory.All,
                items => items.Count > 0 && items[0].Name == "report.pdf"),
            Check("Prefix match ranks before substring", arena, "qu", FileCategory.All,
                items => items.Count >= 2 && items[0].Name.StartsWith("qu", StringComparison.OrdinalIgnoreCase)),
            Check("Substring match", arena, "arterly", FileCategory.All,
                items => items.Any(x => x.Name == "quarterly-report-2026.pdf")),
            Check("Multi-token match", arena, "quarterly 2026", FileCategory.All,
                items => items.Any(x => x.Name == "quarterly-report-2026.pdf")),
            Check("Typo recovery (1-2 edits)", arena, "quartelry", FileCategory.All,
                items => items.Any(x => x.Name.Contains("quarterly", StringComparison.OrdinalIgnoreCase))),
            Check("Accented/diacritic match", arena, "resume", FileCategory.All,
                items => items.Any(x => x.Name == "résumé-2026.pdf")),
            Check("Category filter (Code only)", arena, "SearchArena", FileCategory.Code,
                items => items.Count == 1 && items[0].Name == "SearchArena.cs"),
            Check("Numeric token strictness", arena, "quarterly 2099", FileCategory.All,
                items => items.Count == 0),
        };

        int passed = cases.Count(c => c.Passed);
        return new RelevanceSuiteReport(passed, cases.Count, cases.ToArray());
    }

    private static RelevanceCaseResult Check(
        string name,
        SearchArena arena,
        string query,
        FileCategory category,
        Func<IReadOnlyList<SearchResultItem>, bool> predicate)
    {
        var sw = Stopwatch.StartNew();
        var results = arena.Query(query, category, 50);
        sw.Stop();
        bool ok = predicate(results);
        string top = results.Count > 0 ? results[0].Name : "<empty>";
        return new RelevanceCaseResult(name, ok, sw.Elapsed.TotalMilliseconds, $"count={results.Count}, top={top}");
    }
}
