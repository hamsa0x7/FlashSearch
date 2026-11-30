using System;
using System.Collections.Generic;
using System.Threading;
using Equativ.RoaringBitmaps;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Services;

/// <summary>
/// Compact trigram inverted index backed by inline/slab small-posting slots and Roaring bitmaps
/// for high-cardinality postings, minimizing managed heap objects at 2M+ scale.
/// </summary>
public sealed class TrigramRoaringIndex
{
    private const int InlineCapacity = 4;
    private const int SmallArrayLimit = 32;

    private struct PostingSlot
    {
        public int Inline0;
        public int Inline1;
        public int Inline2;
        public int Inline3;
        public int Count; // Total elements when in inline/small-array mode; -1 when promoted to Bitmap
        public int[]? SmallArray;
        public RoaringBitmap? Bitmap;

        public readonly int EstimatedCount => Bitmap is not null ? (int)Bitmap.Cardinality + Math.Max(0, Count) : Count;

        public void Add(int recordId)
        {
            if (Bitmap is not null)
            {
                // Keep a small tail buffer? RoaringBitmap.Create + OrInPlace per element is expensive,
                // so we batch via SmallArray when promoted, or flush on demand.
                SmallArray ??= new int[SmallArrayLimit];
                if (Count < 0) Count = 0;
                if (Count == SmallArray.Length)
                {
                    FlushBitmapPending();
                }
                SmallArray[Count++] = recordId;
                return;
            }

            // Inline 0..3
            switch (Count)
            {
                case 0: Inline0 = recordId; Count = 1; return;
                case 1:
                    if (Inline0 == recordId) return;
                    Inline1 = recordId; Count = 2; return;
                case 2:
                    if (Inline0 == recordId || Inline1 == recordId) return;
                    Inline2 = recordId; Count = 3; return;
                case 3:
                    if (Inline0 == recordId || Inline1 == recordId || Inline2 == recordId) return;
                    Inline3 = recordId; Count = 4; return;
            }

            if (SmallArray is null)
            {
                if (Inline0 == recordId || Inline1 == recordId || Inline2 == recordId || Inline3 == recordId)
                {
                    return;
                }
                SmallArray = new int[8];
                SmallArray[0] = Inline0;
                SmallArray[1] = Inline1;
                SmallArray[2] = Inline2;
                SmallArray[3] = Inline3;
                SmallArray[4] = recordId;
                Count = 5;
                return;
            }

            // Check duplicate in small array
            for (int i = 0; i < Count; i++)
            {
                if (SmallArray[i] == recordId) return;
            }

            if (Count < SmallArrayLimit)
            {
                if (Count == SmallArray.Length)
                {
                    Array.Resize(ref SmallArray, Math.Min(SmallArrayLimit, SmallArray.Length * 2));
                }
                SmallArray[Count++] = recordId;
                return;
            }

            // Promote to RoaringBitmap once cardinality exceeds SmallArrayLimit
            Bitmap = RoaringBitmap.Create(SmallArray);
            Bitmap.OrInPlace(RoaringBitmap.Create([recordId]));
            SmallArray = null;
            Count = 0;
        }

        private void FlushBitmapPending()
        {
            if (Bitmap is null || SmallArray is null || Count <= 0) return;
            var batch = Count == SmallArray.Length
                ? RoaringBitmap.Create(SmallArray)
                : RoaringBitmap.Create(SmallArray[..Count]);
            Bitmap.OrInPlace(batch);
            Count = 0;
        }

        public RoaringBitmap GetFlushedBitmap()
        {
            if (Bitmap is not null)
            {
                FlushBitmapPending();
                return Bitmap;
            }

            if (Count == 0)
            {
                Bitmap = RoaringBitmap.Create([]);
                return Bitmap;
            }

            if (Count <= InlineCapacity)
            {
                int[] tmp = new int[Count];
                if (Count >= 1) tmp[0] = Inline0;
                if (Count >= 2) tmp[1] = Inline1;
                if (Count >= 3) tmp[2] = Inline2;
                if (Count >= 4) tmp[3] = Inline3;
                Bitmap = RoaringBitmap.Create(tmp);
            }
            else
            {
                Bitmap = RoaringBitmap.Create(Count == SmallArray!.Length ? SmallArray : SmallArray[..Count]);
                SmallArray = null;
            }

            Count = 0;
            return Bitmap;
        }

        public readonly bool IsSmall => Bitmap is null;

        public readonly int CopySmallTo(Span<int> dest)
        {
            if (Bitmap is not null || Count == 0) return 0;
            if (Count <= InlineCapacity)
            {
                if (Count >= 1) dest[0] = Inline0;
                if (Count >= 2) dest[1] = Inline1;
                if (Count >= 3) dest[2] = Inline2;
                if (Count >= 4) dest[3] = Inline3;
                return Count;
            }

            SmallArray.AsSpan(0, Count).CopyTo(dest);
            return Count;
        }

        public bool Contains(int recordId)
        {
            if (Bitmap is not null)
            {
                FlushBitmapPending();
                return Bitmap.Contains(recordId);
            }

            if (Count <= InlineCapacity)
            {
                return (Count >= 1 && Inline0 == recordId) ||
                       (Count >= 2 && Inline1 == recordId) ||
                       (Count >= 3 && Inline2 == recordId) ||
                       (Count >= 4 && Inline3 == recordId);
            }

            return SmallArray.AsSpan(0, Count).IndexOf(recordId) >= 0;
        }
    }

    private readonly Dictionary<ulong, int> _trigramToSlot = new();
    private PostingSlot[] _slots = new PostingSlot[1024];
    private int _slotCount;

    private readonly PostingSlot[] _categorySlots;
    private readonly Dictionary<string, int> _extToSlot = new(StringComparer.OrdinalIgnoreCase);
    private PostingSlot[] _extSlots = new PostingSlot[64];
    private int _extSlotCount;

    private PostingSlot _directorySlot;
    private PostingSlot _cloudOnlySlot;
    private PostingSlot _hiddenSlot;
    private PostingSlot _removedSlot;
    private readonly HashSet<int> _removedPendingSet = new();
    private readonly object _lock = new();
    private int _activeCount;

    public TrigramRoaringIndex()
    {
        int categoryCount = Enum.GetValues<FileCategory>().Length;
        _categorySlots = new PostingSlot[categoryCount];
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
            if ((uint)catIndex < (uint)_categorySlots.Length)
            {
                _categorySlots[catIndex].Add(id);
            }

            if (isDirectory) _directorySlot.Add(id);
            if (isCloudOnly) _cloudOnlySlot.Add(id);
            if (isHidden) _hiddenSlot.Add(id);

            if (!string.IsNullOrEmpty(extension))
            {
                if (!_extToSlot.TryGetValue(extension, out int extIdx))
                {
                    extIdx = _extSlotCount++;
                    if (extIdx >= _extSlots.Length)
                    {
                        Array.Resize(ref _extSlots, _extSlots.Length * 2);
                    }
                    _extToSlot[extension] = extIdx;
                }
                _extSlots[extIdx].Add(id);
            }

            if (normalizedName.Length < 3)
            {
                return;
            }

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

                if (!_trigramToSlot.TryGetValue(key, out int slotIdx))
                {
                    slotIdx = _slotCount++;
                    if (slotIdx >= _slots.Length)
                    {
                        Array.Resize(ref _slots, _slots.Length * 2);
                    }
                    _trigramToSlot[key] = slotIdx;
                }
                _slots[slotIdx].Add(id);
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
                _removedSlot.Add(id);
                if (_activeCount > 0) _activeCount--;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _trigramToSlot.Clear();
            Array.Clear(_slots, 0, _slotCount);
            _slotCount = 0;
            _extToSlot.Clear();
            Array.Clear(_extSlots, 0, _extSlotCount);
            _extSlotCount = 0;
            Array.Clear(_categorySlots, 0, _categorySlots.Length);
            _directorySlot = default;
            _cloudOnlySlot = default;
            _hiddenSlot = default;
            _removedSlot = default;
            _removedPendingSet.Clear();
            _activeCount = 0;
        }
    }

    private enum SlotKind : byte { Trigram = 0, Category = 1, Extension = 2 }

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
            var postings = new List<(SlotKind Kind, int Index, int EstCount)>(16);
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
                    if (!_trigramToSlot.TryGetValue(key, out int slotIdx))
                    {
                        return true;
                    }
                    postings.Add((SlotKind.Trigram, slotIdx, _slots[slotIdx].EstimatedCount));
                }
            }

            if (!hasTrigramTerm)
            {
                return false;
            }

            if (category != FileCategory.All)
            {
                int catIndex = (int)category;
                if ((uint)catIndex < (uint)_categorySlots.Length)
                {
                    int est = _categorySlots[catIndex].EstimatedCount;
                    if (est == 0) return true;
                    postings.Add((SlotKind.Category, catIndex, est));
                }
            }

            if (!string.IsNullOrEmpty(requiredExtension))
            {
                if (!_extToSlot.TryGetValue(requiredExtension, out int extIdx) ||
                    _extSlots[extIdx].EstimatedCount == 0)
                {
                    return true;
                }
                postings.Add((SlotKind.Extension, extIdx, _extSlots[extIdx].EstimatedCount));
            }

            postings.Sort(static (a, b) => a.EstCount.CompareTo(b.EstCount));
            cancellationToken.ThrowIfCancellationRequested();

            // Zero-allocation fast path when the rarest posting is small (<= 32 IDs)
            ref PostingSlot rarest = ref GetSlotRef(postings[0].Kind, postings[0].Index);
            if (rarest.IsSmall)
            {
                Span<int> smallIds = stackalloc int[SmallArrayLimit];
                int n = rarest.CopySmallTo(smallIds);
                for (int k = 0; k < n && candidateIds.Count < maxCandidates; k++)
                {
                    int id = smallIds[k];
                    if (_removedPendingSet.Contains(id)) continue;

                    bool match = true;
                    for (int p = 1; p < postings.Count; p++)
                    {
                        if (!GetSlotRef(postings[p].Kind, postings[p].Index).Contains(id))
                        {
                            match = false;
                            break;
                        }
                    }

                    if (match)
                    {
                        candidateIds.Add((uint)id);
                    }
                }
                return true;
            }

            RoaringBitmap result = rarest.GetFlushedBitmap().Clone();
            if (result.Cardinality == 0) return true;

            for (int i = 1; i < postings.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.AndInPlace(GetSlotRef(postings[i].Kind, postings[i].Index).GetFlushedBitmap());
                if (result.Cardinality == 0) return true;
            }

            if (_removedSlot.EstimatedCount > 0 || _removedSlot.Bitmap is not null)
            {
                result.AndNotInPlace(_removedSlot.GetFlushedBitmap());
            }

            if (result.Cardinality == 0) return true;

            candidateIds.Capacity = (int)Math.Min(result.Cardinality, maxCandidates);
            foreach (int id in result)
            {
                candidateIds.Add((uint)id);
                if (candidateIds.Count >= maxCandidates) break;
            }

            return true;
        }
    }

    private ref PostingSlot GetSlotRef(SlotKind kind, int index)
    {
        switch (kind)
        {
            case SlotKind.Category: return ref _categorySlots[index];
            case SlotKind.Extension: return ref _extSlots[index];
            default: return ref _slots[index];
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
                if ((uint)catIndex < (uint)_categorySlots.Length)
                {
                    result.AndInPlace(_categorySlots[catIndex].GetFlushedBitmap());
                }
            }

            if (!string.IsNullOrEmpty(requiredExtension))
            {
                if (_extToSlot.TryGetValue(requiredExtension, out int extIdx))
                {
                    result.AndInPlace(_extSlots[extIdx].GetFlushedBitmap());
                }
                else
                {
                    return new List<uint>();
                }
            }

            if (_removedSlot.EstimatedCount > 0 || _removedSlot.Bitmap is not null)
            {
                result.AndNotInPlace(_removedSlot.GetFlushedBitmap());
            }

            var filtered = new List<uint>((int)Math.Min(result.Cardinality, maxCandidates));
            foreach (int id in result)
            {
                filtered.Add((uint)id);
                if (filtered.Count >= maxCandidates) break;
            }
            return filtered;
        }
    }

    private static ulong PackTrigram(char c0, char c1, char c2)
        => ((ulong)(uint)c0 << 42) | ((ulong)(uint)c1 << 21) | (uint)c2;
}
