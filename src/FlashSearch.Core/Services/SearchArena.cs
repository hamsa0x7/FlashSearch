using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Services;

/// <summary>
/// High-performance, unmanaged memory arena hosting 16-byte SearchRecord structs and a contiguous UTF-8 name heap.
/// Enables sub-millisecond query evaluation across millions of records with zero GC allocations during search.
/// </summary>
public unsafe sealed class SearchArena : IDisposable
{
    private SearchRecord* _records;
    private byte* _nameHeap;
    private int _recordCount;
    private int _removedCount;
    private const int RecordsPerBlock = 64;
    private const int BlocksPerFilterGroup = 64;
    private const int FilterBits = 1024;
    private ulong[]? _nameFilters = [];
    private ulong[] _charMasks;
    private string? _savedSnapshotPath;
    private int _recordCapacity;
    private int _nameHeapOffset;
    private int _nameHeapCapacity;
    private readonly object _lock = new();
    private bool _disposed;
    private LayeredSearchIndex? _layeredIndex;
    private ArenaWriteAheadLog? _wal;

    private const int InitialRecordCapacity = 100_000;
    private const int InitialNameHeapCapacity = 2 * 1024 * 1024; // 2 MB

    public int Count
    {
        get
        {
            lock (_lock) return _recordCount - _removedCount;
        }
    }

    public long TotalAllocatedBytes
    {
        get
        {
            lock (_lock)
            {
                return ((long)_recordCapacity * sizeof(SearchRecord)) + _nameHeapCapacity +
                    (long)(_nameFilters?.Length ?? 0) * sizeof(ulong);
            }
        }
    }

    public SearchArena(int initialRecordCapacity = InitialRecordCapacity, int initialNameHeapCapacity = InitialNameHeapCapacity)
    {
        _recordCapacity = Math.Max(1024, initialRecordCapacity);
        _nameHeapCapacity = Math.Max(64 * 1024, initialNameHeapCapacity);

        _records = (SearchRecord*)NativeMemory.Alloc((nuint)_recordCapacity, (nuint)sizeof(SearchRecord));
        _nameHeap = (byte*)NativeMemory.Alloc((nuint)_nameHeapCapacity);
        _charMasks = new ulong[_recordCapacity];
    }

    /// <summary>
    /// Adds a file or directory record to the unmanaged arena.
    /// </summary>
    public uint AddRecord(
        uint parentId,
        ReadOnlySpan<char> name,
        bool isDirectory,
        bool isCloudOnly,
        bool isReparsePoint,
        bool isHidden,
        FileCategory category,
        long sizeBytes)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureCapacity();

            int utf8ByteCount = Encoding.UTF8.GetByteCount(name);
            EnsureNameHeapCapacity(utf8ByteCount);

            uint nameOffset = (uint)_nameHeapOffset;
            var destinationSpan = new Span<byte>(_nameHeap + nameOffset, utf8ByteCount);
            Encoding.UTF8.GetBytes(name, destinationSpan);
            _nameHeapOffset += utf8ByteCount;

            bool hasDiacritics = false;
            foreach (var ch in name)
            {
                if (ch > 127)
                {
                    hasDiacritics = true;
                    break;
                }
            }

            bool isLarge = sizeBytes > uint.MaxValue;
            uint sizeCompact = isLarge
                ? (uint)Math.Min(uint.MaxValue, sizeBytes / 1024L)
                : (uint)Math.Max(0, sizeBytes);

            ushort flags = SearchRecord.BuildFlags(
                isDirectory,
                isCloudOnly,
                isReparsePoint,
                isHidden,
                category,
                hasDiacritics,
                isLarge);

            uint recordIndex = (uint)_recordCount;
            AddNameFilter((int)recordIndex / RecordsPerBlock, destinationSpan, hasDiacritics);
            _charMasks[recordIndex] = hasDiacritics ? ulong.MaxValue : ComputeAsciiCharMask(destinationSpan);
            _records[recordIndex] = new SearchRecord
            {
                ParentId = parentId,
                NameOffset = nameOffset,
                NameLen = (ushort)Math.Min(ushort.MaxValue, utf8ByteCount),
                Flags = flags,
                SizeCompact = sizeCompact
            };

            _recordCount++;
            _savedSnapshotPath = null;

            if (_layeredIndex is not null)
            {
                string rawName = Encoding.UTF8.GetString(destinationSpan);
                string normName = SearchTextNormalizer.Normalize(rawName);
                string ext = isDirectory ? string.Empty : Path.GetExtension(rawName);
                _layeredIndex.Add(recordIndex, normName, ext, isDirectory, isCloudOnly, isHidden, category);
            }

            _wal?.AppendAdd(parentId, destinationSpan, flags, sizeCompact);
            return recordIndex;
        }
    }

    /// <summary>
    /// Resolves the absolute path for an item by climbing parent pointers up to the root.
    /// </summary>
    public string GetFullPath(uint recordIndex)
    {
        lock (_lock)
        {
            return GetFullPathLocked(recordIndex);
        }
    }

    private string GetFullPathLocked(uint recordIndex)
    {
        if (recordIndex >= _recordCount) return string.Empty;

        // Collect parent indices on stack (or heap fallback if very deep)
        uint[]? heapLineage = null;
        Span<uint> lineage = stackalloc uint[64];
        int depth = 0;
        uint current = recordIndex;

        while (current != SearchRecord.RootParentId && current < (uint)_recordCount)
        {
            if (heapLineage != null)
            {
                if (depth >= heapLineage.Length)
                {
                    Array.Resize(ref heapLineage, heapLineage.Length * 2);
                }
                heapLineage[depth++] = current;
            }
            else if (depth < lineage.Length)
            {
                lineage[depth++] = current;
            }
            else
            {
                heapLineage = new uint[128];
                lineage.CopyTo(heapLineage);
                heapLineage[depth++] = current;
            }

            current = _records[current].ParentId;
        }

        var effectiveLineage = heapLineage != null ? heapLineage.AsSpan(0, depth) : lineage[..depth];

        // Build string
        var sb = new StringBuilder(128);
        for (int i = depth - 1; i >= 0; i--)
        {
            uint idx = effectiveLineage[i];
            var rec = _records[idx];
            var nameSpan = new ReadOnlySpan<byte>(_nameHeap + rec.NameOffset, rec.NameLen);
            string segment = Encoding.UTF8.GetString(nameSpan);

            if (sb.Length > 0 && sb[^1] != '\\' && !segment.StartsWith('\\'))
            {
                sb.Append('\\');
            }

            sb.Append(segment);
        }

        return sb.ToString();
    }

    private int GetPathDepthLocked(uint recordIndex)
    {
        int depth = 0;
        uint current = recordIndex;
        while (current != SearchRecord.RootParentId && current < (uint)_recordCount && depth < 128)
        {
            depth++;
            current = _records[current].ParentId;
        }
        return depth;
    }

    /// <summary>
    /// Attaches a crash-safe Write-Ahead Log for incremental updates between full snapshots.
    /// </summary>
    public bool HasWriteAheadLog => _wal is not null;

    public bool TryGetRecordSizeBytes(uint recordId, out long sizeBytes)
    {
        lock (_lock)
        {
            if (_disposed || recordId >= (uint)_recordCount || _records[recordId].IsRemoved)
            {
                sizeBytes = 0;
                return false;
            }

            var rec = _records[recordId];
            bool isLarge = (rec.Flags & SearchRecord.FlagLargeSize) != 0;
            sizeBytes = isLarge ? (long)rec.SizeCompact * 1024L : rec.SizeCompact;
            return true;
        }
    }

    public void AttachWriteAheadLog(string snapshotPath)
    {
        if (string.IsNullOrWhiteSpace(snapshotPath)) return;
        lock (_lock)
        {
            _wal?.Dispose();
            _wal = new ArenaWriteAheadLog(snapshotPath);
        }
    }

    /// <summary>
    /// Pre-warms the layered trigram index in the background so the first query is immediate.
    /// </summary>
    public Task WarmUpLayeredIndexAsync()
    {
        return Task.Run(() =>
        {
            lock (_lock)
            {
                if (_disposed || _recordCount == 0 || _layeredIndex is not null)
                {
                    return;
                }
                _ = EnsureLayeredIndexLocked();
            }
        });
    }

    private LayeredSearchIndex EnsureLayeredIndexLocked()
    {
        if (_layeredIndex is not null)
        {
            return _layeredIndex;
        }

        var index = new LayeredSearchIndex(deferPrefixFst: true);
        Span<char> charBuf = stackalloc char[512];
        for (int i = 0; i < _recordCount; i++)
        {
            var rec = _records[i];
            if (rec.IsRemoved) continue;
            var nameSpan = new ReadOnlySpan<byte>(_nameHeap + rec.NameOffset, rec.NameLen);
            if (!rec.HasDiacritics && rec.NameLen <= charBuf.Length)
            {
                int charCount = Encoding.UTF8.GetChars(nameSpan, charBuf);
                var chars = charBuf[..charCount];
                for (int c = 0; c < chars.Length; c++)
                {
                    if (chars[c] is >= 'a' and <= 'z') chars[c] = (char)(chars[c] - 32);
                }
                string ext = rec.IsDirectory ? string.Empty : GetAsciiExtension(chars);
                index.Trigrams.Add((uint)i, chars, ext, rec.IsDirectory, rec.IsCloudOnly, rec.IsHidden, rec.Category);
            }
            else
            {
                string rawName = Encoding.UTF8.GetString(nameSpan);
                string normName = SearchTextNormalizer.Normalize(rawName);
                string ext = rec.IsDirectory ? string.Empty : Path.GetExtension(rawName);
                index.Trigrams.Add((uint)i, normName, ext, rec.IsDirectory, rec.IsCloudOnly, rec.IsHidden, rec.Category);
            }
        }

        if (!string.IsNullOrWhiteSpace(_savedSnapshotPath) &&
            index.TryLoadPrefixFstMmap(_savedSnapshotPath + ".fst"))
        {
            _layeredIndex = index;
            return index;
        }

        index.SetDeferredPrefixBuilder(() =>
        {
            for (int i = 0; i < _recordCount; i++)
            {
                var rec = _records[i];
                if (rec.IsRemoved) continue;
                var nameSpan = new ReadOnlySpan<byte>(_nameHeap + rec.NameOffset, rec.NameLen);
                string rawName = Encoding.UTF8.GetString(nameSpan);
                string normName = SearchTextNormalizer.Normalize(rawName);
                index.PrefixFst.Add((uint)i, normName);
            }
            index.PrefixFst.Freeze();
        });

        _layeredIndex = index;
        return index;
    }

    private static string GetAsciiExtension(ReadOnlySpan<char> name)
    {
        int dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1) return string.Empty;
        return name[dot..].ToString();
    }

    /// <summary>
    /// Searches via the layered trigram/FST/Roaring candidate index, verifies only candidate IDs
    /// in the unmanaged arena, and ranks them with the Smith-Waterman scorer.
    /// </summary>
    public IReadOnlyList<SearchResultItem> Query(
        string rawQuery,
        FileCategory filterCategory = FileCategory.All,
        int maxResults = 500,
        CancellationToken cancellationToken = default,
        Func<string, int>? getLaunchCount = null)
    {
        if (maxResults <= 0 || string.IsNullOrWhiteSpace(rawQuery))
        {
            return Array.Empty<SearchResultItem>();
        }

        string trimmedQuery = rawQuery.Trim();
        string normalizedQuery = SearchTextNormalizer.Normalize(trimmedQuery);
        var terms = normalizedQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) return Array.Empty<SearchResultItem>();

        var queryTerms = Array.ConvertAll(terms, term => Encoding.UTF8.GetBytes(term));
        var caseInvariantTerms = queryTerms.Where(term => !Array.Exists(term, b => b is >= (byte)'A' and <= (byte)'Z'))
            .OrderByDescending(term => term.Length).ToArray();
        var asciiFoldedTerms = queryTerms.Where(term => Array.Exists(term, b => b is >= (byte)'A' and <= (byte)'Z'))
            .OrderByDescending(term => term.Length).ToArray();

        Span<byte> upperNameBuffer = stackalloc byte[512];
        Span<char> rawCharBuffer = stackalloc char[256];
        Span<char> normCharBuffer = stackalloc char[256];
        int candidateBudget = Math.Clamp(maxResults * 2, 500, 1_000);

        lock (_lock)
        {
            if (_recordCount == 0)
            {
                return Array.Empty<SearchResultItem>();
            }

            // For short (< 3 char) single-term queries, scan all blocks directly before
            // building the layered index so substring matches remain eligible without
            // triggering unneeded prefix/delete index construction.
            if (terms.Length == 1 && terms[0].Length < 3)
            {
                return QueryBlockScanFallbackLocked(
                    terms,
                    caseInvariantTerms,
                    asciiFoldedTerms,
                    filterCategory,
                    maxResults,
                    upperNameBuffer,
                    cancellationToken,
                    getLaunchCount);
            }

            var layeredIndex = EnsureLayeredIndexLocked();
            var candidateSet = layeredIndex.QueryCandidates(
                terms,
                filterCategory,
                requiredExtension: null,
                candidateBudget,
                cancellationToken);

            var scored = new List<(uint Id, SearchRecord Record, int Score)>(Math.Min(candidateSet.RecordIds.Count, candidateBudget));
            bool hasNumericTerms = candidateSet.UsedFuzzyFallback && Array.Exists(terms, static t => t.Any(char.IsDigit));

            foreach (uint id in candidateSet.RecordIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (id >= (uint)_recordCount) continue;

                var record = _records[id];
                if (record.IsRemoved) continue;
                if (filterCategory != FileCategory.All && record.Category != filterCategory) continue;

                if (!candidateSet.UsedFuzzyFallback &&
                    !VerifyRecordMatches(record, terms, caseInvariantTerms, asciiFoldedTerms, upperNameBuffer))
                {
                    continue;
                }

                var nameSpan = new ReadOnlySpan<byte>(_nameHeap + record.NameOffset, record.NameLen);
                int pathDepth = GetPathDepthLocked(id);
                string? fullPath = getLaunchCount is not null ? GetFullPathLocked(id) : null;
                int launchCount = fullPath is not null ? getLaunchCount!(fullPath) : 0;
                int score;
                if (!record.HasDiacritics && record.NameLen <= rawCharBuffer.Length)
                {
                    int charCount = Encoding.UTF8.GetChars(nameSpan, rawCharBuffer);
                    ReadOnlySpan<char> rawNameSpan = rawCharBuffer[..charCount];
                    for (int c = 0; c < charCount; c++)
                    {
                        char ch = rawNameSpan[c];
                        normCharBuffer[c] = ch is >= 'a' and <= 'z' ? (char)(ch - 32) : ch;
                    }
                    ReadOnlySpan<char> normNameSpan = normCharBuffer[..charCount];
                    if (hasNumericTerms && MissingNumericTerm(terms, normNameSpan)) continue;
                    ReadOnlySpan<char> normPathSpan = fullPath is not null
                        ? SearchTextNormalizer.Normalize(fullPath)
                        : normNameSpan;
                    score = SmithWatermanScorer.ScoreCandidate(
                        rawNameSpan, normNameSpan, normPathSpan, normalizedQuery, terms,
                        pathDepth: pathDepth, launchCount: launchCount, isDirectory: record.IsDirectory);
                }
                else
                {
                    string rawName = Encoding.UTF8.GetString(nameSpan);
                    string normName = SearchTextNormalizer.Normalize(rawName);
                    if (hasNumericTerms && MissingNumericTerm(terms, normName)) continue;
                    string normPath = fullPath is not null
                        ? SearchTextNormalizer.Normalize(fullPath)
                        : normName;
                    score = SmithWatermanScorer.ScoreCandidate(
                        rawName, normName, normPath, normalizedQuery, terms,
                        pathDepth: pathDepth, launchCount: launchCount, isDirectory: record.IsDirectory);
                }

                scored.Add((id, record, score));
            }

            if (scored.Count > 0)
            {
                scored.Sort(static (a, b) => b.Score.CompareTo(a.Score));

                int take = Math.Min(maxResults, scored.Count);
                var ranked = new List<SearchResultItem>(take);
                for (int i = 0; i < take; i++)
                {
                    var entry = scored[i];
                    ranked.Add(MaterializeItem(entry.Id, entry.Record));
                }
                return ranked;
            }

            return Array.Empty<SearchResultItem>();
        }
    }

    private static bool MissingNumericTerm(string[] terms, ReadOnlySpan<char> normName)
    {
        foreach (string term in terms)
        {
            if (term.Any(char.IsDigit) &&
                normName.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0)
            {
                return true;
            }
        }
        return false;
    }

    private bool VerifyRecordMatches(
        SearchRecord record,
        string[] terms,
        byte[][] caseInvariantTerms,
        byte[][] asciiFoldedTerms,
        Span<byte> upperNameBuffer)
    {
        var nameBytes = new ReadOnlySpan<byte>(_nameHeap + record.NameOffset, record.NameLen);
        if (!record.HasDiacritics)
        {
            if (!MatchesAllTerms(nameBytes, caseInvariantTerms)) return false;
            if (asciiFoldedTerms.Length == 0) return true;

            if (record.NameLen <= upperNameBuffer.Length)
            {
                var target = upperNameBuffer[..record.NameLen];
                AsciiUpper(nameBytes, target);
                return MatchesAllTerms(target, asciiFoldedTerms);
            }

            byte[] heapBuf = new byte[record.NameLen];
            AsciiUpper(nameBytes, heapBuf);
            return MatchesAllTerms(heapBuf, asciiFoldedTerms);
        }

        string originalName = Encoding.UTF8.GetString(nameBytes);
        string normalizedName = SearchTextNormalizer.Normalize(originalName);
        return Array.TrueForAll(terms, term => normalizedName.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static int CountPathDepth(string fullPath)
    {
        int depth = 0;
        for (int i = 0; i < fullPath.Length; i++)
        {
            if (fullPath[i] is '\\' or '/') depth++;
        }
        return depth;
    }

    private IReadOnlyList<SearchResultItem> QueryBlockScanFallbackLocked(
        string[] terms,
        byte[][] caseInvariantTerms,
        byte[][] asciiFoldedTerms,
        FileCategory filterCategory,
        int maxResults,
        Span<byte> upperNameBuffer,
        CancellationToken cancellationToken,
        Func<string, int>? getLaunchCount = null)
    {
        string normalizedQuery = string.Join(' ', terms);
        var topQueue = new PriorityQueue<(uint Id, SearchRecord Record, int Score), int>(Math.Min(maxResults, 256));
        var queryTerms = Array.ConvertAll(terms, term => Encoding.UTF8.GetBytes(term));
        var filterBits = new HashSet<int>();
        foreach (var term in queryTerms.OrderByDescending(term => term.Length))
        {
            for (int offset = term.Length - 4; offset >= 0; offset--)
                filterBits.Add(NameFilterBit(term, offset));
        }
        var requiredBits = filterBits.ToArray();
        int count = _recordCount;
        ulong queryCharMask = ComputeQueryCharMask(queryTerms);
        ulong candidateBlocks = ulong.MaxValue;
        for (int i = 0; i < count; i++)
        {
            if (i % RecordsPerBlock == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int block = i / RecordsPerBlock;
                int offset = block % BlocksPerFilterGroup;
                if (offset == 0)
                    candidateBlocks = MatchFilterGroup(block / BlocksPerFilterGroup, requiredBits);

                ulong remaining = candidateBlocks & (ulong.MaxValue << offset);
                int next = System.Numerics.BitOperations.TrailingZeroCount(remaining);
                if (next != offset)
                {
                    i += (next - offset) * RecordsPerBlock;
                    if (i >= count) break;
                    if (next == BlocksPerFilterGroup)
                    {
                        i--;
                        continue;
                    }
                }
            }
            var record = _records[i];
            if (record.IsRemoved) continue;
            if (filterCategory != FileCategory.All && record.Category != filterCategory) continue;
            if ((_charMasks[i] & queryCharMask) != queryCharMask) continue;

            if (VerifyRecordMatches(record, terms, caseInvariantTerms, asciiFoldedTerms, upperNameBuffer))
            {
                var nameSpan = new ReadOnlySpan<byte>(_nameHeap + record.NameOffset, record.NameLen);
                string rawName = Encoding.UTF8.GetString(nameSpan);
                string normName = SearchTextNormalizer.Normalize(rawName);
                int pathDepth = GetPathDepthLocked((uint)i);
                string? fullPath = getLaunchCount is not null ? GetFullPathLocked((uint)i) : null;
                int launchCount = fullPath is not null ? getLaunchCount!(fullPath) : 0;
                string normPath = fullPath is not null ? SearchTextNormalizer.Normalize(fullPath) : normName;
                int score = SmithWatermanScorer.ScoreCandidate(
                    rawName,
                    normName,
                    normPath,
                    normalizedQuery,
                    terms,
                    pathDepth: pathDepth,
                    launchCount: launchCount,
                    isDirectory: record.IsDirectory);
                if (topQueue.Count < maxResults)
                {
                    topQueue.Enqueue(((uint)i, record, score), score);
                }
                else if (topQueue.TryPeek(out _, out int minScore) && score > minScore)
                {
                    topQueue.DequeueEnqueue(((uint)i, record, score), score);
                }
            }
        }

        var scored = new List<(uint Id, SearchRecord Record, int Score)>(topQueue.Count);
        while (topQueue.TryDequeue(out var entry, out _))
        {
            scored.Add(entry);
        }
        scored.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        var results = new List<SearchResultItem>(scored.Count);
        foreach (var entry in scored)
        {
            results.Add(MaterializeItem(entry.Id, entry.Record));
        }
        return results;
    }

    // A missing byte sequence rules out the whole block. Every candidate
    // still goes through the full matcher because bits can collide.
    private static int NameFilterBit(ReadOnlySpan<byte> name, int offset)
    {
        uint hash = 2166136261;
        for (int i = offset; i < offset + 4; i++)
        {
            byte value = name[i];
            if (value is >= (byte)'a' and <= (byte)'z') value -= 32;
            hash = unchecked((hash ^ value) * 16777619);
        }
        return (int)((hash ^ (hash >> 16)) & (FilterBits - 1));
    }

    private void AddNameFilter(int block, ReadOnlySpan<byte> name, bool hasDiacritics)
    {
        if (_nameFilters is null) return;
        int start = block / BlocksPerFilterGroup * FilterBits;
        ulong blockBit = 1UL << (block % BlocksPerFilterGroup);
        if (start + FilterBits > _nameFilters.Length)
            Array.Resize(ref _nameFilters, Math.Max(start + FilterBits, _nameFilters.Length * 2));

        // Unicode normalization can change the byte sequences. Keep such blocks
        // eligible for all terms so accent-insensitive matching stays exact.
        if (hasDiacritics)
        {
            for (int bit = 0; bit < FilterBits; bit++) _nameFilters[start + bit] |= blockBit;
            return;
        }
        for (int offset = 0; offset <= name.Length - 4; offset++)
        {
            int bit = NameFilterBit(name, offset);
            _nameFilters[start + bit] |= blockBit;
        }
    }

    private ulong MatchFilterGroup(int group, ReadOnlySpan<int> bits)
    {
        if (_nameFilters is null) return ulong.MaxValue;
        int start = group * FilterBits;
        ulong matches = ulong.MaxValue;
        foreach (int bit in bits)
        {
            matches &= _nameFilters[start + bit];
            if (matches == 0) break;
        }
        return matches;
    }

    private static bool MatchesAllTerms(ReadOnlySpan<byte> name, byte[][] terms)
    {
        foreach (var term in terms)
        {
            if (name.IndexOf(term) < 0) return false;
        }
        return true;
    }

    public void RemoveRecord(uint recordId)
    {
        lock (_lock)
        {
            if (recordId >= _recordCount || _records[recordId].IsRemoved) return;
            _records[recordId].Flags |= SearchRecord.FlagRemoved;
            _removedCount++;
            _savedSnapshotPath = null;
            _layeredIndex?.Remove(recordId);
            _wal?.AppendRemove(recordId);
        }
    }

    private SearchResultItem MaterializeItem(uint recordIndex, SearchRecord record)
    {
        var nameSpan = new ReadOnlySpan<byte>(_nameHeap + record.NameOffset, record.NameLen);
        string name = Encoding.UTF8.GetString(nameSpan);
        string ext = record.IsDirectory ? string.Empty : Path.GetExtension(name);

        string badgeBrush;
        string badgeText;
        switch (record.Category)
        {
            case FileCategory.Documents:
                badgeBrush = ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "#EF4444" : "#3B82F6";
                badgeText = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "DOC";
                break;
            case FileCategory.Images:
                badgeBrush = "#10B981";
                badgeText = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "IMG";
                break;
            case FileCategory.Code:
                badgeBrush = "#06B6D4";
                badgeText = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "CODE";
                break;
            case FileCategory.Archives:
                badgeBrush = "#F59E0B";
                badgeText = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "ZIP";
                break;
            case FileCategory.Folders:
                badgeBrush = "#8B5CF6";
                badgeText = "DIR";
                break;
            default:
                if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase))
                {
                    badgeBrush = "#0EA5E9";
                    badgeText = "APP";
                }
                else
                {
                    badgeBrush = "#6B7280";
                    badgeText = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "FILE";
                }
                break;
        }

        return new SearchResultItem
        {
            Name = name,
            FullPathResolver = () => GetFullPath(recordIndex),
            Extension = ext,
            SizeBytes = record.GetSizeBytes(),
            IsDirectory = record.IsDirectory,
            IsCloudOnly = record.IsCloudOnly,
            Category = record.Category,
            BadgeText = badgeText,
            BadgeBrush = badgeBrush
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AsciiUpper(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        for (int i = 0; i < source.Length; i++)
        {
            byte b = source[i];
            destination[i] = (byte)(b >= 'a' && b <= 'z' ? b - 32 : b);
        }
    }

    /// <summary>
    /// Resets the index count and name heap offset without releasing allocated memory buffers.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _recordCount = 0;
            _removedCount = 0;
            _nameFilters = [];
            _savedSnapshotPath = null;
            _nameHeapOffset = 0;
            _layeredIndex?.PrefixFst.Dispose();
            _layeredIndex?.Clear();
            _layeredIndex = null;
        }
    }

    private const uint SnapshotMagic = 0x31485346; // "FSH1"
    private const int SnapshotVersion = 3;

    /// <summary>
    /// Atomically persists the unmanaged search arena buffers to a binary snapshot file.
    /// </summary>
    public bool TrySaveSnapshot(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        try
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = filePath + ".tmp";
            lock (_lock)
            {
                if (_disposed || _recordCount == 0) return false;

                if (string.Equals(_savedSnapshotPath, filePath, StringComparison.OrdinalIgnoreCase) && File.Exists(filePath))
                {
                    if (_layeredIndex is not null && _layeredIndex.PrefixFst.UniqueKeyCount > 0 && !File.Exists(filePath + ".fst"))
                    {
                        _layeredIndex.PrefixFst.SaveMmap(filePath + ".fst");
                    }
                    return true;
                }

                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var writer = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(SnapshotMagic);
                    writer.Write(_nameFilters is null ? 1 : SnapshotVersion);
                    writer.Write(_recordCount);
                    writer.Write(_nameHeapOffset);
                    writer.Flush();

                    var recordBytes = new ReadOnlySpan<byte>(_records, _recordCount * sizeof(SearchRecord));
                    fs.Write(recordBytes);

                    var heapBytes = new ReadOnlySpan<byte>(_nameHeap, _nameHeapOffset);
                    fs.Write(heapBytes);
                    if (_nameFilters is not null)
                    {
                        int words = GetFilterWordCount(_recordCount);
                        fs.Write(MemoryMarshal.AsBytes(_nameFilters.AsSpan(0, words)));
                    }
                }

                File.Move(tempPath, filePath, overwrite: true);
                _savedSnapshotPath = filePath;
                _wal?.Reset();
                if (_layeredIndex is not null && _layeredIndex.PrefixFst.UniqueKeyCount > 0)
                {
                    _layeredIndex.PrefixFst.SaveMmap(filePath + ".fst");
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Snapshot save failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Hydrates the unmanaged search arena via memory-mapped snapshot I/O and replays any pending WAL entries.
    /// </summary>
    public bool TryLoadSnapshot(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;

        try
        {
            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Length < 16) return false;

            using var mmf = MemoryMappedFile.CreateFromFile(
                filePath,
                FileMode.Open,
                mapName: null,
                capacity: 0,
                MemoryMappedFileAccess.Read);
            using var accessor = mmf.CreateViewAccessor(0, fileInfo.Length, MemoryMappedFileAccess.Read);

            byte* basePtr = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
            try
            {
                if (basePtr == null) return false;

                uint magic = Unsafe.ReadUnaligned<uint>(basePtr);
                if (magic != SnapshotMagic) return false;
                int version = Unsafe.ReadUnaligned<int>(basePtr + 4);
                if (version is not (1 or 2 or SnapshotVersion)) return false;

                int recordCount = Unsafe.ReadUnaligned<int>(basePtr + 8);
                int nameHeapOffset = Unsafe.ReadUnaligned<int>(basePtr + 12);
                if (recordCount <= 0 || nameHeapOffset <= 0) return false;

                int filterWords = version switch
                {
                    1 => 0,
                    2 => ((recordCount - 1) / RecordsPerBlock + 1) * (FilterBits / 64),
                    _ => GetFilterWordCount(recordCount)
                };
                long recordBytesLen = (long)recordCount * sizeof(SearchRecord);
                long expectedLength = 16L + recordBytesLen + nameHeapOffset + (long)filterWords * sizeof(ulong);
                if (fileInfo.Length != expectedLength) return false;

                byte* src = basePtr + 16;
                var srcRecords = (SearchRecord*)src;
                for (int i = 0; i < recordCount; i++)
                {
                    var record = srcRecords[i];
                    if ((long)record.NameOffset + record.NameLen > nameHeapOffset ||
                        (record.ParentId != SearchRecord.RootParentId && record.ParentId >= (uint)i))
                    {
                        return false;
                    }
                }

                lock (_lock)
                {
                    if (_disposed) return false;

                    if (recordCount > _recordCapacity)
                    {
                        int newCapacity = Math.Max(recordCount, _recordCapacity * 2);
                        _records = (SearchRecord*)NativeMemory.Realloc(_records, (nuint)newCapacity * (nuint)sizeof(SearchRecord));
                        _recordCapacity = newCapacity;
                    }

                    if (nameHeapOffset >= _nameHeapCapacity)
                    {
                        int newHeapCapacity = Math.Max(nameHeapOffset + 1024, _nameHeapCapacity * 2);
                        _nameHeap = (byte*)NativeMemory.Realloc(_nameHeap, (nuint)newHeapCapacity);
                        _nameHeapCapacity = newHeapCapacity;
                    }

                    Buffer.MemoryCopy(src, _records, (long)_recordCapacity * sizeof(SearchRecord), recordBytesLen);
                    src += recordBytesLen;

                    Buffer.MemoryCopy(src, _nameHeap, _nameHeapCapacity, nameHeapOffset);
                    src += nameHeapOffset;

                    ulong[]? filters = version == SnapshotVersion ? new ulong[filterWords] : null;
                    if (filters is not null && filterWords > 0)
                    {
                        new ReadOnlySpan<byte>(src, filterWords * sizeof(ulong))
                            .CopyTo(MemoryMarshal.AsBytes(filters.AsSpan()));
                    }

                    _recordCount = recordCount;
                    _nameFilters = filters ?? new ulong[GetFilterWordCount(recordCount)];
                    if (_charMasks.Length < _recordCapacity)
                    {
                        _charMasks = new ulong[_recordCapacity];
                    }
                    _removedCount = 0;
                    _layeredIndex = null;

                    for (int i = 0; i < recordCount; i++)
                    {
                        var record = _records[i];
                        if (record.IsRemoved)
                        {
                            _removedCount++;
                        }
                        else
                        {
                            var name = new ReadOnlySpan<byte>(_nameHeap + record.NameOffset, record.NameLen);
                            _charMasks[i] = record.HasDiacritics ? ulong.MaxValue : ComputeAsciiCharMask(name);
                            if (filters is null)
                            {
                                AddNameFilter(i / RecordsPerBlock, name, record.HasDiacritics);
                            }
                        }
                    }
                    _nameHeapOffset = nameHeapOffset;
                    _savedSnapshotPath = filters is null ? null : filePath;
                }
            }
            finally
            {
                if (basePtr != null)
                {
                    accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                }
            }

            // Replay any crash-safe incremental WAL entries written after the snapshot.
            using var wal = new ArenaWriteAheadLog(filePath);
            int replayed = wal.ReplayInto(this);
            if (replayed > 0)
            {
                lock (_lock)
                {
                    _savedSnapshotPath = null;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            System.Diagnostics.Trace.TraceWarning($"Snapshot load failed: {ex.Message}");
            return false;
        }
    }

    private static int GetFilterWordCount(int records) =>
        ((records - 1) / (RecordsPerBlock * BlocksPerFilterGroup) + 1) * FilterBits;

    private static long _nextLockOrder;
    private readonly long _lockOrder = Interlocked.Increment(ref _nextLockOrder);

    /// <summary>
    /// Returns up to <paramref name="maxResults"/> active records for filter-only queries (e.g. ext:pdf without keywords),
    /// applying <paramref name="filterTransform"/> before counting toward <paramref name="maxResults"/> and using a bounded
    /// top-K queue when <paramref name="sortDescendingComparer"/> is provided.
    /// </summary>
    public IReadOnlyList<SearchResultItem> QueryUnfiltered(
        FileCategory filterCategory = FileCategory.All,
        int maxResults = 500,
        CancellationToken cancellationToken = default,
        Func<SearchResultItem, SearchResultItem?>? filterTransform = null,
        IComparer<SearchResultItem>? sortDescendingComparer = null)
    {
        if (maxResults <= 0) return Array.Empty<SearchResultItem>();
        lock (_lock)
        {
            if (_disposed || _recordCount == 0) return Array.Empty<SearchResultItem>();

            if (sortDescendingComparer is null)
            {
                var results = new List<SearchResultItem>(Math.Min(maxResults, _recordCount));
                for (int i = 0; i < _recordCount && results.Count < maxResults; i++)
                {
                    if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var rec = _records[i];
                    if (rec.IsRemoved) continue;
                    if (filterCategory != FileCategory.All && rec.Category != filterCategory) continue;

                    var item = MaterializeItem((uint)i, rec);
                    if (filterTransform is not null)
                    {
                        item = filterTransform(item);
                        if (item is null) continue;
                    }
                    results.Add(item);
                }
                return results;
            }

            // Bounded top-K heap: retain only the best maxResults items while scanning all eligible records.
            // Heap priority is reversed so Dequeue/Peek evicts the worst item in the top-K window.
            var reverseComparer = Comparer<SearchResultItem>.Create((a, b) => sortDescendingComparer.Compare(b, a));
            var topQueue = new PriorityQueue<SearchResultItem, SearchResultItem>(Math.Min(maxResults, 256), reverseComparer);

            for (int i = 0; i < _recordCount; i++)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                var rec = _records[i];
                if (rec.IsRemoved) continue;
                if (filterCategory != FileCategory.All && rec.Category != filterCategory) continue;

                var item = MaterializeItem((uint)i, rec);
                if (filterTransform is not null)
                {
                    item = filterTransform(item);
                    if (item is null) continue;
                }

                if (topQueue.Count < maxResults)
                {
                    topQueue.Enqueue(item, item);
                }
                else if (topQueue.TryPeek(out var worst, out _) && sortDescendingComparer.Compare(item, worst) < 0)
                {
                    topQueue.DequeueEnqueue(item, item);
                }
            }

            var sorted = new List<SearchResultItem>(topQueue.Count);
            while (topQueue.TryDequeue(out var entry, out _))
            {
                sorted.Add(entry);
            }
            sorted.Sort(sortDescendingComparer);
            return sorted;
        }
    }

    /// <summary>
    /// Atomically swaps internal unmanaged buffers with a freshly built arena and frees old buffers.
    /// </summary>
    public void SwapFrom(SearchArena fresh)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if (ReferenceEquals(this, fresh)) return;

        object firstLock = _lockOrder < fresh._lockOrder ? _lock : fresh._lock;
        object secondLock = _lockOrder < fresh._lockOrder ? fresh._lock : _lock;

        lock (firstLock)
        {
            lock (secondLock)
            {
                if (_disposed || fresh._disposed) return;

                var oldRecords = _records;
                var oldHeap = _nameHeap;
                var oldMasks = _charMasks;
                int oldRecordCap = _recordCapacity;
                int oldHeapCap = _nameHeapCapacity;

                _records = fresh._records;
                _nameHeap = fresh._nameHeap;
                _recordCount = fresh._recordCount;
                _removedCount = fresh._removedCount;
                _nameFilters = fresh._nameFilters;
                _charMasks = fresh._charMasks;
                _savedSnapshotPath = null;
                _recordCapacity = fresh._recordCapacity;
                _nameHeapOffset = fresh._nameHeapOffset;
                _nameHeapCapacity = fresh._nameHeapCapacity;
                _layeredIndex = null;

                fresh._records = oldRecords;
                fresh._nameHeap = oldHeap;
                fresh._charMasks = oldMasks;
                fresh._recordCapacity = oldRecordCap;
                fresh._nameHeapCapacity = oldHeapCap;
                fresh._recordCount = 0;
                fresh._removedCount = 0;
                fresh._nameHeapOffset = 0;
                fresh._layeredIndex = null;
            }
        }
    }

    /// <summary>
    /// Populates directory and path lookup collections from existing records in the arena.
    /// </summary>
    internal void PopulateLookups(IDictionary<string, uint> dirToRecordId, IndexedPathLookup indexedPaths)
    {
        lock (_lock)
        {
            for (int i = 0; i < _recordCount; i++)
            {
                if (_records[i].IsRemoved) continue;
                string path = GetFullPath((uint)i);
                if (string.IsNullOrEmpty(path)) continue;
                if (path.Length == 2 && path[1] == ':') path += '\\';

                if (!indexedPaths.Contains(path, this)) indexedPaths.Add(path, (uint)i);
                if (_records[i].IsDirectory)
                {
                    dirToRecordId[path] = (uint)i;
                }
            }
        }
    }

    /// <summary>
    /// Returns a lightweight list of non-directory, non-cloud-only candidate items for content search.
    /// </summary>
    public List<SearchResultItem> CollectFileCandidates(FileCategory category, long maxBytes)
    {
        var candidates = new List<SearchResultItem>();
        lock (_lock)
        {
            for (int i = 0; i < _recordCount; i++)
            {
                var record = _records[i];
                if (record.IsRemoved || record.IsDirectory || record.IsCloudOnly) continue;
                if (category != FileCategory.All && record.Category != category) continue;

                long size = record.GetSizeBytes();
                if (size <= 0 || size > maxBytes) continue;

                candidates.Add(MaterializeItem((uint)i, record));
            }
        }

        return candidates;
    }

    /// <summary>
    /// Collects non-directory, non-cloud files with known size >= <paramref name="minSizeBytes"/>
    /// paired with their indexed size so callers can group duplicates across multiple volumes.
    /// </summary>
    public List<(long SizeBytes, string FullPath)> CollectSizedFileCandidates(long minSizeBytes = 1, int maxCandidates = 10_000)
    {
        var candidates = new List<(long SizeBytes, string FullPath)>();
        lock (_lock)
        {
            for (int i = 0; i < _recordCount; i++)
            {
                var record = _records[i];
                if (record.IsRemoved || record.IsDirectory || record.IsCloudOnly) continue;
                long size = record.GetSizeBytes();
                if (size < minSizeBytes) continue;

                candidates.Add((size, GetFullPathLocked((uint)i)));
                if (candidates.Count >= maxCandidates)
                {
                    break;
                }
            }
        }
        return candidates;
    }

    /// <summary>
    /// Groups indexed non-directory, non-cloud files by exact size in memory and returns only paths
    /// that share a size with at least one other file (zero disk I/O pre-filter for DuplicateFinderService).
    /// </summary>
    public List<string> CollectDuplicateSizeCandidates(long minSizeBytes = 1, int maxCandidates = 5_000)
    {
        var sizeGroups = new Dictionary<long, List<uint>>();
        var paths = new List<string>();

        lock (_lock)
        {
            for (int i = 0; i < _recordCount; i++)
            {
                var record = _records[i];
                if (record.IsRemoved || record.IsDirectory || record.IsCloudOnly) continue;
                long size = record.GetSizeBytes();
                if (size < minSizeBytes) continue;

                if (!sizeGroups.TryGetValue(size, out var ids))
                {
                    ids = new List<uint>(1);
                    sizeGroups[size] = ids;
                }
                ids.Add((uint)i);
            }

            foreach (var ids in sizeGroups.Values)
            {
                if (ids.Count < 2) continue;
                foreach (uint id in ids)
                {
                    paths.Add(GetFullPathLocked(id));
                    if (paths.Count >= maxCandidates)
                    {
                        return paths;
                    }
                }
            }
        }

        return paths;
    }

    private static ulong ComputeAsciiCharMask(ReadOnlySpan<byte> utf8Bytes)
    {
        ulong mask = 0;
        for (int i = 0; i < utf8Bytes.Length; i++)
        {
            int bit = CharMaskBit(utf8Bytes[i]);
            if (bit >= 0)
            {
                mask |= 1UL << bit;
            }
        }
        return mask;
    }

    private static ulong ComputeQueryCharMask(byte[][] queryTerms)
    {
        ulong mask = 0;
        foreach (var term in queryTerms)
        {
            for (int i = 0; i < term.Length; i++)
            {
                if (term[i] > 127)
                {
                    // Non-ASCII query bytes cannot be filtered by ASCII mask.
                    continue;
                }
                int bit = CharMaskBit(term[i]);
                if (bit >= 0)
                {
                    mask |= 1UL << bit;
                }
            }
        }
        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CharMaskBit(byte b)
    {
        if (b is >= (byte)'a' and <= (byte)'z') return b - 'a';          // 0..25
        if (b is >= (byte)'A' and <= (byte)'Z') return b - 'A';          // 0..25
        if (b is >= (byte)'0' and <= (byte)'9') return 26 + (b - '0');   // 26..35
        return b switch
        {
            (byte)'.' => 36,
            (byte)'_' => 37,
            (byte)'-' => 38,
            (byte)' ' => 39,
            (byte)'+' => 40,
            (byte)'#' => 41,
            (byte)'(' => 42,
            (byte)')' => 43,
            (byte)'[' => 44,
            (byte)']' => 45,
            (byte)'$' => 46,
            (byte)'@' => 47,
            _ => -1
        };
    }

    private void EnsureCapacity()
    {
        if (_recordCount >= _recordCapacity)
        {
            int newCapacity = _recordCapacity * 2;
            _records = (SearchRecord*)NativeMemory.Realloc(_records, (nuint)newCapacity * (nuint)sizeof(SearchRecord));
            Array.Resize(ref _charMasks, newCapacity);
            _recordCapacity = newCapacity;
        }
    }

    internal void TrimUnusedCapacity()
    {
        lock (_lock)
        {
            if (_disposed || _recordCount < InitialRecordCapacity) return;

            // Leave headroom for watcher insertions without retaining an entire
            // growth step after the initial crawl.
            int recordCapacity = _recordCount + Math.Max(1_024, _recordCount / 100);
            if (recordCapacity < _recordCapacity)
            {
                _records = (SearchRecord*)NativeMemory.Realloc(_records, (nuint)recordCapacity * (nuint)sizeof(SearchRecord));
                Array.Resize(ref _charMasks, recordCapacity);
                _recordCapacity = recordCapacity;
            }

            int nameCapacity = (int)Math.Min(int.MaxValue, (long)_nameHeapOffset + Math.Max(65_536, _nameHeapOffset / 100));
            if (nameCapacity < _nameHeapCapacity)
            {
                _nameHeap = (byte*)NativeMemory.Realloc(_nameHeap, (nuint)nameCapacity);
                _nameHeapCapacity = nameCapacity;
            }

            int filterCapacity = GetFilterWordCount(recordCapacity);
            if (_nameFilters is not null && filterCapacity < _nameFilters.Length)
                Array.Resize(ref _nameFilters, filterCapacity);
        }
    }

    private void EnsureNameHeapCapacity(int incomingBytes)
    {
        if (_nameHeapOffset + incomingBytes >= _nameHeapCapacity)
        {
            int newCapacity = Math.Max(_nameHeapCapacity * 2, _nameHeapCapacity + incomingBytes + (1024 * 1024));
            _nameHeap = (byte*)NativeMemory.Realloc(_nameHeap, (nuint)newCapacity);
            _nameHeapCapacity = newCapacity;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                _disposed = true;
                _wal?.Dispose();
                _wal = null;
                _layeredIndex?.PrefixFst.Dispose();
                _layeredIndex = null;
                if (_records != null)
                {
                    NativeMemory.Free(_records);
                    _records = null;
                }
                if (_nameHeap != null)
                {
                    NativeMemory.Free(_nameHeap);
                    _nameHeap = null;
                }
                _recordCount = 0;
                _nameHeapOffset = 0;
            }
        }
    }
}
