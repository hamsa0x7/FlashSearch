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
    /// 1-bit binary quantization packing sign bits into 64-bit words (32x memory reduction).
    /// </summary>
    public static ulong[] QuantizeBinary(ReadOnlySpan<float> vector)
    {
        int wordCount = (vector.Length + 63) / 64;
        var words = new ulong[wordCount];
        for (int i = 0; i < vector.Length; i++)
        {
            if (vector[i] >= 0f)
            {
                words[i >> 6] |= 1UL << (i & 63);
            }
        }
        return words;
    }

    /// <summary>
    /// Hardware-accelerated Hamming distance between two binary-quantized embeddings via PopCount.
    /// </summary>
    public static int HammingDistance(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b)
    {
        int len = Math.Min(a.Length, b.Length);
        int dist = 0;
        for (int i = 0; i < len; i++)
        {
            dist += System.Numerics.BitOperations.PopCount(a[i] ^ b[i]);
        }
        return dist;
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

    /// <summary>
    /// Combines lexical and semantic scored results using Theoretical Min-Max Convex Combination (TM2C2, arXiv:2210.11934).
    /// </summary>
    public static IReadOnlyList<uint> FuseConvexTm2c2(
        IReadOnlyList<(uint Id, double Score)> lexicalScored,
        IReadOnlyList<(uint Id, double Similarity)> semanticScored,
        int maxResults,
        double alpha = 0.65)
    {
        if (maxResults <= 0 || (lexicalScored.Count == 0 && semanticScored.Count == 0))
        {
            return Array.Empty<uint>();
        }

        alpha = Math.Clamp(alpha, 0.0, 1.0);
        double maxLex = 1.0;
        for (int i = 0; i < lexicalScored.Count; i++)
        {
            if (lexicalScored[i].Score > maxLex) maxLex = lexicalScored[i].Score;
        }

        double maxSem = 0.0;
        for (int i = 0; i < semanticScored.Count; i++)
        {
            if (semanticScored[i].Similarity > maxSem) maxSem = semanticScored[i].Similarity;
        }
        const double minSem = -1.0;
        double semSpan = Math.Max(1e-6, maxSem - minSem);

        var combined = new Dictionary<uint, double>();
        for (int i = 0; i < lexicalScored.Count; i++)
        {
            var (id, s) = lexicalScored[i];
            double normLex = Math.Clamp(s / maxLex, 0.0, 1.0);
            combined[id] = combined.GetValueOrDefault(id) + (1.0 - alpha) * normLex;
        }
        for (int i = 0; i < semanticScored.Count; i++)
        {
            var (id, sim) = semanticScored[i];
            double normSem = Math.Clamp((sim - minSem) / semSpan, 0.0, 1.0);
            combined[id] = combined.GetValueOrDefault(id) + alpha * normSem;
        }

        var ordered = new List<KeyValuePair<uint, double>>(combined);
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
