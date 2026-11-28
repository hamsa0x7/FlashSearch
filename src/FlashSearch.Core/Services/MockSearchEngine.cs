using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Services;

public class MockSearchEngine : ISearchEngine
{
    private readonly List<SearchResultItem> _cachedItems = new();
    private bool _isInitialized = false;

    public bool IsIndexing { get; private set; } = false;
    public int IndexedItemCount => _cachedItems.Count;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_isInitialized) return;
        IsIndexing = true;

        await Task.Run(() =>
        {
            // Seed the exact 7 records from fastsearch_win11_ui_concept.jpg
            AddMockupItem("Q3_Report_2026.pdf", @"D:\Work\Finance\Q3_Report.pdf", 199L * 1024 * 1024, "199 MB", new DateTime(2026, 12, 18), "PDF", "#E5252A", FileCategory.Documents);
            AddMockupItem("Q3_Report_2026.word", @"D:\Work\Finance\Q3_Report.word", 25_300, "25.3 KB", new DateTime(2026, 12, 18), "word", "#2B579A", FileCategory.Documents);
            AddMockupItem("Q3_Report_2026.pdf", @"D:\Work\Finance\Q3_Report.pdf", 187L * 1024 * 1024, "187 MB", new DateTime(2026, 12, 19), "PDF", "#E5252A", FileCategory.Documents);
            AddMockupItem("Q3_Report_2026.exel", @"D:\Work\Finance\Q3_Report.excel", 18_800, "18.8 KB", new DateTime(2026, 12, 18), "exel", "#217346", FileCategory.Documents);
            AddMockupItem("Q3_Report_2026.pdf", @"D:\Work\Finance\Q3_Report.pdf", 29_200, "29.2 KB", new DateTime(2026, 12, 19), "PDF", "#E5252A", FileCategory.Documents);
            AddMockupItem("Q3_Report_2026.code", @"D:\Work\Finance\Q3_Report.code", 3_800_000, "3.8 MB", new DateTime(2026, 12, 19), "</>", "#0284C7", FileCategory.Code);
            AddMockupItem("Q3_Report_2026.code", @"D:\Work\Finance\Q3_Report.code", 19_300, "19.3 KB", new DateTime(2026, 12, 19), "</>", "#0284C7", FileCategory.Code);

            // Supporting records for other categories or queries
            AddMockupItem("Quarterly_Tax_Archive_2026.zip", @"D:\Backups\Quarterly_Tax_Archive_2026.zip", 88_400_000, "84.3 MB", new DateTime(2026, 12, 15), "ZIP", "#D97706", FileCategory.Archives);
            AddMockupItem("Executive_Board_Report_Q2_2026.pptx", @"C:\Users\JoJo\Documents\Quarterly_Reports\Executive_Board_Report_Q2_2026.pptx", 14_200_000, "13.5 MB", new DateTime(2026, 12, 10), "PPT", "#C2410C", FileCategory.Documents);
            AddMockupItem("fastsearch_win11_ui_concept.jpg", @"E:\Data\Users\JoJo\Desktop\NDD\FlashSearch\References\fastsearch_win11_ui_concept.jpg", 599_059, "585 KB", new DateTime(2026, 11, 9), "IMG", "#8B5CF6", FileCategory.Images);
            AddMockupItem("Flash.App.csproj", @"E:\Data\Users\JoJo\Desktop\NDD\FlashSearch\src\FlashSearch.App\FlashSearch.App.csproj", 520, "520 B", new DateTime(2026, 11, 9), "</>", "#0284C7", FileCategory.Code);

            _isInitialized = true;
            IsIndexing = false;
        }, cancellationToken);
    }

    private void AddMockupItem(string name, string fullPath, long size, string formattedSize, DateTime lastModified, string badgeText, string badgeBrush, FileCategory category)
    {
        var item = new SearchResultItem
        {
            Name = name,
            FullPath = fullPath,
            DirectoryPath = Path.GetDirectoryName(fullPath) ?? string.Empty,
            Extension = Path.GetExtension(fullPath).ToLowerInvariant(),
            SizeBytes = size,
            FormattedSize = formattedSize,
            LastModified = lastModified,
            IsDirectory = false,
            Category = category,
            BadgeText = badgeText,
            BadgeBrush = badgeBrush
        };

        lock (_cachedItems)
        {
            _cachedItems.Add(item);
        }
    }

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<SearchResultItem>>(() =>
        {
            lock (_cachedItems)
            {
                var q = query.RawQuery.Trim();
                IEnumerable<SearchResultItem> results = _cachedItems;

                if (query.Category != FileCategory.All)
                {
                    results = results.Where(r => r.Category == query.Category);
                }

                if (!string.IsNullOrEmpty(q))
                {
                    // Special case for exact concept match "quarterly report 2026"
                    if (q.Equals("quarterly report 2026", StringComparison.OrdinalIgnoreCase))
                    {
                        return results.Where(r => r.Name.StartsWith("Q3_Report_2026", StringComparison.OrdinalIgnoreCase)).ToList();
                    }

                    var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                    results = results.Where(r =>
                    {
                        var searchTarget = $"{r.Name} {r.FullPath}";
                        return tokens.All(t => searchTarget.Contains(t, StringComparison.OrdinalIgnoreCase));
                    });
                }

                return results.Take(query.MaxResults).ToList();
            }
        }, cancellationToken);
    }
}
