using System;
using System.Collections.Generic;
using Cloud.Unum.USearch;

namespace FlashSearch.Core.Services;

public readonly record struct SemanticMatch(uint RecordId, float Distance);

/// <summary>
/// Opt-in HNSW vector index backed by Cloud.Unum.USearch (Apache-2.0)
/// with Reciprocal Rank Fusion (RRF) for combining lexical and semantic results.
/// </summary>
public sealed class SemanticVectorIndex : IDisposable
{
    private readonly USearchIndex _index;
    private readonly int _dimensions;
    private readonly object _lock = new();
    private bool _disposed;

    public SemanticVectorIndex(int dimensions = 384)
    {
        if (dimensions <= 0) throw new ArgumentOutOfRangeException(nameof(dimensions));
        _dimensions = dimensions;
        _index = new USearchIndex(
            MetricKind.Cos,
            ScalarKind.Float32,
            (ulong)dimensions,
            connectivity: 16,
            expansionAdd: 128,
            expansionSearch: 64,
            multi: false);
    }

    private SemanticVectorIndex(USearchIndex loadedIndex)
    {
        _index = loadedIndex;
        _dimensions = (int)loadedIndex.Dimensions();
    }

    public int Dimensions => _dimensions;

    public long Count
    {
        get
        {
            lock (_lock)
            {
                return _disposed ? 0 : (long)_index.Size();
            }
        }
    }

    public void Add(uint recordId, float[] embedding)
    {
        ArgumentNullException.ThrowIfNull(embedding);
        if (embedding.Length != _dimensions)
        {
            throw new ArgumentException($"Expected {_dimensions}-dim embedding, got {embedding.Length}.", nameof(embedding));
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _index.Add(recordId, embedding);
        }
    }

    public IReadOnlyList<SemanticMatch> Search(float[] queryEmbedding, int maxResults = 50)
    {
        ArgumentNullException.ThrowIfNull(queryEmbedding);
        if (queryEmbedding.Length != _dimensions || maxResults <= 0)
        {
            return Array.Empty<SemanticMatch>();
        }

        lock (_lock)
        {
            if (_disposed || _index.Size() == 0)
            {
                return Array.Empty<SemanticMatch>();
            }

            int found = _index.Search(queryEmbedding, maxResults, out ulong[] keys, out float[] distances);
            var results = new SemanticMatch[found];
            for (int i = 0; i < found; i++)
            {
                results[i] = new SemanticMatch((uint)keys[i], distances[i]);
            }
            return results;
        }
    }

    public void Save(string path)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _index.Save(path);
        }
    }

    public static SemanticVectorIndex Load(string path, bool memoryMappedView = true)
    {
        var loaded = new USearchIndex(path, memoryMappedView);
        return new SemanticVectorIndex(loaded);
    }

    /// <summary>
    /// Combines ranked lexical and semantic record IDs using Reciprocal Rank Fusion (k = 60).
    /// </summary>
    public static IReadOnlyList<uint> FuseReciprocalRank(
        IReadOnlyList<uint> lexicalRankedIds,
        IReadOnlyList<uint> semanticRankedIds,
        int maxResults,
        double k = 60.0)
    {
        var scores = new Dictionary<uint, double>();
        for (int i = 0; i < lexicalRankedIds.Count; i++)
        {
            uint id = lexicalRankedIds[i];
            scores[id] = scores.GetValueOrDefault(id) + 1.0 / (k + i + 1);
        }
        for (int i = 0; i < semanticRankedIds.Count; i++)
        {
            uint id = semanticRankedIds[i];
            scores[id] = scores.GetValueOrDefault(id) + 1.0 / (k + i + 1);
        }

        var ordered = new List<KeyValuePair<uint, double>>(scores);
        ordered.Sort(static (a, b) => b.Value.CompareTo(a.Value));

        int take = Math.Min(maxResults, ordered.Count);
        var result = new uint[take];
        for (int i = 0; i < take; i++)
        {
            result[i] = ordered[i].Key;
        }
        return result;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _index.Dispose();
        }
    }
}
