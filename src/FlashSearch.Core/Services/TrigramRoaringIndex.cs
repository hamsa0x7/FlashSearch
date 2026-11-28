using System;
using System.Collections.Generic;
using System.Threading;
using Equativ.RoaringBitmaps;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Services;

/// <summary>
/// Trigram inverted index backed by Roaring bitmaps for fast substring and metadata filter intersections.
/// </summary>
public sealed class TrigramRoaringIndex
{
    private const int PendingFlushThreshold = 64;

    private sealed class PostingBucket
    {
        public RoaringBitmap? Bitmap;
        public List<int>? Pending;
        public int EstimatedCount => (int)(Bitmap?.Cardinality ?? 0) + (Pending?.Count ?? 0);

        public void Add(int recordId)
        {
            Pending ??= new List<int>(8);
            Pending.Add(recordId);
            if (Pending.Count >= PendingFlushThreshold)
            {
                Flush();
            }
        }

        public RoaringBitmap GetFlushedBitmap()
        {
            Flush();
            return Bitmap!;
        }

        public void Flush()
        {
            if (Pending is null || Pending.Count == 0)
            {
                Bitmap ??= RoaringBitmap.Create([]);
                return;
            }

            var batch = RoaringBitmap.Create(Pending);
            Pending.Clear();
            if (Bitmap is null)
            {
                Bitmap = batch;
            }
            else
            {
                Bitmap.OrInPlace(batch);
            }
        }
    }

    private readonly Dictionary<ulong, PostingBucket> _trigrams = new();
    private readonly PostingBucket[] _categoryBuckets;
    private readonly Dictionary<string, PostingBucket> _extensionBuckets = new(StringComparer.OrdinalIgnoreCase);
    private readonly PostingBucket _directoryBucket = new();
    private readonly PostingBucket _cloudOnlyBucket = new();
    private readonly PostingBucket _hiddenBucket = new();
    private readonly PostingBucket _removedBucket = new();
    private readonly HashSet<int> _removedPendingSet = new();
    private readonly object _lock = new();
    private int _activeCount;

    public TrigramRoaringIndex()
    {
        int categoryCount = Enum.GetValues<FileCategory>().Length;
        _categoryBuckets = new PostingBucket[categoryCount];
        for (int i = 0; i < categoryCount; i++)
        {
            _categoryBuckets[i] = new PostingBucket();
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _activeCount;
            }
        }
    }

    public void Add(
        uint recordId,
        ReadOnlySpan<char> normalizedName,
        string? extension,
        bool isDirectory,
        bool isCloudOnly,
        bool isHidden,
        FileCategory category)
    {
        int id = checked((int)recordId);
        lock (_lock)
        {
            _activeCount++;
            int catIndex = (int)category;
            if ((uint)catIndex < (uint)_categoryBuckets.Length)
            {
                _categoryBuckets[catIndex].Add(id);
            }

            if (isDirectory) _directoryBucket.Add(id);
            if (isCloudOnly) _cloudOnlyBucket.Add(id);
            if (isHidden) _hiddenBucket.Add(id);

            if (!string.IsNullOrEmpty(extension))
            {
                if (!_extensionBuckets.TryGetValue(extension, out var extBucket))
                {
                    extBucket = new PostingBucket();
                    _extensionBuckets[extension] = extBucket;
                }
                extBucket.Add(id);
            }

            if (normalizedName.Length < 3)
            {
                return;
            }

            // Deduplicate trigrams within a single filename before inserting.
            Span<ulong> seenStack = stackalloc ulong[Math.Min(normalizedName.Length, 128)];
            int seenCount = 0;
            HashSet<ulong>? seenHeap = normalizedName.Length > 128 ? new HashSet<ulong>() : null;

            for (int i = 0; i <= normalizedName.Length - 3; i++)
            {
                ulong key = PackTrigram(normalizedName[i], normalizedName[i + 1], normalizedName[i + 2]);
                if (seenHeap is not null)
                {
                    if (!seenHeap.Add(key)) continue;
                }
                else
                {
                    bool duplicate = false;
                    for (int s = 0; s < seenCount; s++)
                    {
                        if (seenStack[s] == key)
                        {
                            duplicate = true;
                            break;
                        }
                    }
                    if (duplicate) continue;
                    seenStack[seenCount++] = key;
                }

                if (!_trigrams.TryGetValue(key, out var bucket))
                {
                    bucket = new PostingBucket();
                    _trigrams[key] = bucket;
                }
                bucket.Add(id);
            }
        }
    }

    public void Remove(uint recordId)
    {
        int id = checked((int)recordId);
        lock (_lock)
        {
            if (_removedPendingSet.Add(id))
            {
                _removedBucket.Add(id);
                if (_activeCount > 0) _activeCount--;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _trigrams.Clear();
            _extensionBuckets.Clear();
            for (int i = 0; i < _categoryBuckets.Length; i++)
            {
                _categoryBuckets[i] = new PostingBucket();
            }
            _directoryBucket.Bitmap = null;
            _directoryBucket.Pending = null;
            _cloudOnlyBucket.Bitmap = null;
            _cloudOnlyBucket.Pending = null;
            _hiddenBucket.Bitmap = null;
            _hiddenBucket.Pending = null;
            _removedBucket.Bitmap = null;
            _removedBucket.Pending = null;
            _removedPendingSet.Clear();
            _activeCount = 0;
        }
    }

    /// <summary>
    /// Intersects the rarest trigram postings and metadata filter bitmaps.
    /// Returns false if no term has at least 3 characters (caller should use FST/prefix path).
    /// </summary>
    public bool TryQueryCandidates(
        IReadOnlyList<string> normalizedTerms,
        FileCategory category,
        string? requiredExtension,
        int maxCandidates,
        out List<uint> candidateIds,
        CancellationToken cancellationToken = default)
    {
        candidateIds = new List<uint>();
        if (normalizedTerms.Count == 0 || maxCandidates <= 0)
        {
            return false;
        }

        lock (_lock)
        {
            var postings = new List<PostingBucket>();
            var seenTrigrams = new HashSet<ulong>();
            bool hasTrigramTerm = false;

            foreach (var term in normalizedTerms)
            {
                if (term.Length < 3)
                {
                    continue;
                }

                hasTrigramTerm = true;
                for (int i = 0; i <= term.Length - 3; i++)
                {
                    ulong key = PackTrigram(term[i], term[i + 1], term[i + 2]);
                    if (!seenTrigrams.Add(key))
                    {
                        continue;
                    }
                    if (!_trigrams.TryGetValue(key, out var bucket))
                    {
                        // Missing trigram guarantees zero exact matches for this term.
                        return true;
                    }
                    postings.Add(bucket);
                }
            }

            if (!hasTrigramTerm)
            {
                return false;
            }

            if (category != FileCategory.All)
            {
                int catIndex = (int)category;
                if ((uint)catIndex < (uint)_categoryBuckets.Length)
                {
                    var catBucket = _categoryBuckets[catIndex];
                    if (catBucket.EstimatedCount == 0)
                    {
                        return true;
                    }
                    postings.Add(catBucket);
                }
            }

            if (!string.IsNullOrEmpty(requiredExtension))
            {
                if (!_extensionBuckets.TryGetValue(requiredExtension, out var extBucket) || extBucket.EstimatedCount == 0)
                {
                    return true;
                }
                postings.Add(extBucket);
            }

            // Intersect rarest postings first so candidate set collapses immediately.
            postings.Sort(static (a, b) => a.EstimatedCount.CompareTo(b.EstimatedCount));

            cancellationToken.ThrowIfCancellationRequested();
            RoaringBitmap result = postings[0].GetFlushedBitmap().Clone();
            if (result.Cardinality == 0)
            {
                return true;
            }

            for (int i = 1; i < postings.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.AndInPlace(postings[i].GetFlushedBitmap());
                if (result.Cardinality == 0)
                {
                    return true;
                }
            }

            if (_removedBucket.EstimatedCount > 0)
            {
                result.AndNotInPlace(_removedBucket.GetFlushedBitmap());
            }

            if (result.Cardinality == 0)
            {
                return true;
            }

            candidateIds.Capacity = (int)Math.Min(result.Cardinality, maxCandidates);
            foreach (int id in result)
            {
                candidateIds.Add((uint)id);
                if (candidateIds.Count >= maxCandidates)
                {
                    break;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Filters an existing candidate ID list against metadata bitmaps (category, extension, removed).
    /// </summary>
    public List<uint> FilterCandidates(
        IEnumerable<uint> recordIds,
        FileCategory category,
        string? requiredExtension,
        int maxCandidates)
    {
        var input = new List<int>();
        foreach (uint id in recordIds)
        {
            input.Add((int)id);
        }

        if (input.Count == 0)
        {
            return new List<uint>();
        }

        lock (_lock)
        {
            var result = RoaringBitmap.Create(input);
            if (category != FileCategory.All)
            {
                int catIndex = (int)category;
                if ((uint)catIndex < (uint)_categoryBuckets.Length)
                {
                    result.AndInPlace(_categoryBuckets[catIndex].GetFlushedBitmap());
                }
            }

            if (!string.IsNullOrEmpty(requiredExtension))
            {
                if (_extensionBuckets.TryGetValue(requiredExtension, out var extBucket))
                {
                    result.AndInPlace(extBucket.GetFlushedBitmap());
                }
                else
                {
                    return new List<uint>();
                }
            }

            if (_removedBucket.EstimatedCount > 0)
            {
                result.AndNotInPlace(_removedBucket.GetFlushedBitmap());
            }

            var filtered = new List<uint>((int)Math.Min(result.Cardinality, maxCandidates));
            foreach (int id in result)
            {
                filtered.Add((uint)id);
                if (filtered.Count >= maxCandidates)
                {
                    break;
                }
            }
            return filtered;
        }
    }

    private static ulong PackTrigram(char c0, char c1, char c2)
        => ((ulong)(uint)c0 << 42) | ((ulong)(uint)c1 << 21) | (uint)c2;
}
