using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Interfaces;

public interface IFolderSearchEngine : ISearchEngine
{
    event Action<SearchIndexProgress>? ProgressChanged;
    event Action? IndexChanged;
    IReadOnlyList<string> SearchRoots { get; }
    IReadOnlyList<string> ExcludedPaths { get; }
    Task AddSearchRootAsync(string path, CancellationToken cancellationToken = default);
    Task RemoveSearchRootAsync(string path, CancellationToken cancellationToken = default);
    Task SetExcludedPathsAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default);
    Task ReindexAsync(CancellationToken cancellationToken = default);
}
