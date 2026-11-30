using System.Collections.Concurrent;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;

namespace FlashSearch.Core.Plugins.BuiltIn;

/// <summary>
/// Local AI Intelligence plugin that indexes candidate file paths into USearch HNSW
/// via SemanticVectorIndex and retrieves semantically similar matches.
/// </summary>
public sealed class SemanticFileSearchPlugin : IAiIntelligencePlugin, IDisposable
{
    private const int Dimensions = 384;
    private readonly SemanticVectorIndex _vectorIndex = new(Dimensions);
    private readonly ConcurrentDictionary<string, uint> _pathToId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<uint, string> _idToPath = new();
    private uint _nextId = 1;

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.ai.semantic",
        Name: "Semantic HNSW File Search",
        Version: "1.0.0",
        Description: "Finds conceptually and morphologically related files using USearch HNSW vector indexing.",
        Category: PluginCategory.AiIntelligence);

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        SearchQuery query,
        IReadOnlyList<string> candidateFilePaths,
        CancellationToken cancellationToken = default)
    {
        string term = query.RawQuery.Trim();
        if (term.Length < 3 || candidateFilePaths.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        }

        int budget = Math.Min(candidateFilePaths.Count, 256);
        for (int i = 0; i < budget; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = candidateFilePaths[i];
            if (string.IsNullOrWhiteSpace(path) || _pathToId.ContainsKey(path)) continue;

            uint id = Interlocked.Increment(ref _nextId);
            if (_pathToId.TryAdd(path, id))
            {
                _idToPath[id] = path;
                string fileName = Path.GetFileNameWithoutExtension(path).Replace('_', ' ').Replace('-', ' ');
                float[] embedding = SemanticVectorIndex.ComputeTextEmbedding(fileName, Dimensions);
                _vectorIndex.Add(id, embedding);
            }
        }

        if (_vectorIndex.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        }

        float[] queryVec = SemanticVectorIndex.ComputeTextEmbedding(term, Dimensions);
        var matches = _vectorIndex.Search(queryVec, maxResults: 10);
        var allowedCandidates = new HashSet<string>(candidateFilePaths, StringComparer.OrdinalIgnoreCase);
        var results = new List<SearchResultItem>();

        foreach (var match in matches)
        {
            // Cosine distance <= 0.80 (similarity >= 0.20)
            if (match.Distance > 0.80f) continue;
            if (!_idToPath.TryGetValue(match.RecordId, out string? path) ||
                !allowedCandidates.Contains(path) ||
                !File.Exists(path))
            {
                continue;
            }

            results.Add(new SearchResultItem
            {
                Name = Path.GetFileName(path),
                FullPath = path,
                Extension = Path.GetExtension(path),
                BadgeText = "AI",
                BadgeBrush = "#8B5CF6"
            });
        }

        return Task.FromResult<IReadOnlyList<SearchResultItem>>(results);
    }

    public Task<string?> SummarizeAsync(string filePath, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public void Dispose() => _vectorIndex.Dispose();
}
