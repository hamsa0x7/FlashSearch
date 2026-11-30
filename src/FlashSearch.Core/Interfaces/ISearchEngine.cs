using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Interfaces;

public record SearchQuery(
    string RawQuery,
    FileCategory Category = FileCategory.All,
    int MaxResults = 500
);

public interface ISearchEngine
{
    Task<IReadOnlyList<SearchResultItem>> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default);
    Task InitializeAsync(CancellationToken cancellationToken = default);
    bool IsIndexing { get; }
    int IndexedItemCount { get; }
}
