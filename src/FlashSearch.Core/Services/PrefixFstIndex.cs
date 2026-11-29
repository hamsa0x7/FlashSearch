using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FlashSearch.Core.Services;

/// <summary>
/// Compact sorted-dictionary + SymSpell symmetric-delete index over unique normalized filenames, stems, and tokens.
/// Supports O(log N) prefix enumeration (1-2 char queries), O(1) symmetric-delete typo recovery (1-2 edits),
/// and zero-copy MemoryMappedFile persistence (SaveMmap / TryLoadMmap).
/// </summary>
public unsafe sealed class PrefixFstIndex : IDisposable
{
    private const uint MmapMagic = 0x54534646; // "FFST"
    private const int MmapVersion = 1;
    private const int MmapHeaderBytes = 16;
    private const int SymSpellMaxEditDistance = 2;
    private const int SymSpellPrefixLength = 7;

    private readonly Dictionary<string, object> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, List<int>> _symSpellDeleteHashes = new();
    private string[]? _sortedKeys;
    private bool _symSpellBuilt;
    private readonly object _lock = new();

    // Compact in-memory byte-packed representation (mirrors the mmap layout without Dictionary/string heap overhead)
    private byte[]? _packedKeyBytes;
    private int[]? _packedKeyOffsets;
    private uint[]? _packedPostings;
    private int[]? _packedPostingOffsets;
    private int _packedKeyCount;

    private MemoryMappedFile? _mmapFile;
    private MemoryMappedViewAccessor? _mmapAccessor;
    private byte* _mmapPtr;
    private int _mmapKeyCount;
    private int _mmapPostingCount;
    private long _mmapKeyOffsetsByteOffset;
    private long _mmapPostingOffsetsByteOffset;
    private long _mmapKeyBytesOffset;
    private long _mmapPostingsOffset;
    private bool _disposed;

    public int UniqueKeyCount
    {
        get
        {
            lock (_lock)
            {
                if (_mmapPtr != null) return _mmapKeyCount;
                if (_packedKeyBytes is not null) return _packedKeyCount;
                return _entries.Count;
            }
        }
    }

    public void Freeze()
    {
        lock (_lock)
        {
            if (_disposed || _mmapPtr != null || _packedKeyBytes is not null || _entries.Count == 0)
            {
                return;
            }
            PackInMemoryLocked();
        }
    }

    public void Add(uint recordId, ReadOnlySpan<char> normalizedName)
    {
        if (normalizedName.IsEmpty)
        {
            return;
        }

        lock (_lock)
        {
            if (_disposed) return;
            EnsureMutableFromMmapLocked();
            EnsureMutableFromPackedLocked();
            InsertKey(normalizedName.ToString(), recordId);

            int dotIndex = normalizedName.LastIndexOf('.');
            if (dotIndex > 0)
            {
                InsertKey(normalizedName[..dotIndex].ToString(), recordId);
            }

            int tokenStart = 0;
            for (int i = 0; i <= normalizedName.Length; i++)
            {
                bool isSep = i == normalizedName.Length ||
                             normalizedName[i] is ' ' or '-' or '_' or '.';
                if (isSep)
                {
                    int len = i - tokenStart;
                    if (len >= 2 && !(tokenStart == 0 && i == normalizedName.Length))
                    {
                        InsertKey(normalizedName.Slice(tokenStart, len).ToString(), recordId);
                    }
                    tokenStart = i + 1;
                }
            }

            _sortedKeys = null;
            _symSpellBuilt = false;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            ReleaseMmapLocked();
            ReleasePackedLocked();
            _entries.Clear();
            _symSpellDeleteHashes.Clear();
            _sortedKeys = null;
            _symSpellBuilt = false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseMmapLocked();
        }
    }

    public bool SaveMmap(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        lock (_lock)
        {
            if (_disposed) return false;
            EnsureMutableFromMmapLocked();
            if (_packedKeyBytes is null)
            {
                PackInMemoryLocked();
            }

            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tempPath = filePath + ".tmp";
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(fs))
            {
                writer.Write(MmapMagic);
                writer.Write(MmapVersion);
                writer.Write(_packedKeyCount);
                writer.Write(_packedPostings!.Length);
                writer.Write(MemoryMarshal.AsBytes(_packedKeyOffsets.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(_packedPostingOffsets.AsSpan()));
                writer.Write(_packedKeyBytes!);
                writer.Write(MemoryMarshal.AsBytes(_packedPostings.AsSpan()));
            }
            File.Move(tempPath, filePath, overwrite: true);
            return true;
        }
    }

    public bool TryLoadMmap(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;

        lock (_lock)
        {
            if (_disposed) return false;
            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Length < MmapHeaderBytes) return false;

            MemoryMappedFile? mmf = null;
            MemoryMappedViewAccessor? accessor = null;
            byte* ptr = null;
            try
            {
                mmf = MemoryMappedFile.CreateFromFile(filePath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
                accessor = mmf.CreateViewAccessor(0, fileInfo.Length, MemoryMappedFileAccess.Read);
                accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
                if (ptr == null) return false;

                uint magic = Unsafe.ReadUnaligned<uint>(ptr);
                int version = Unsafe.ReadUnaligned<int>(ptr + 4);
                int keyCount = Unsafe.ReadUnaligned<int>(ptr + 8);
                int postingCount = Unsafe.ReadUnaligned<int>(ptr + 12);
                if (magic != MmapMagic || version != MmapVersion || keyCount < 0 || postingCount < 0)
                {
                    return false;
                }

                long keyOffsetsOff = MmapHeaderBytes;
                long postingOffsetsOff = keyOffsetsOff + (long)(keyCount + 1) * sizeof(int);
                long keyBytesOff = postingOffsetsOff + (long)(keyCount + 1) * sizeof(int);
                if (keyBytesOff > fileInfo.Length) return false;

                int totalKeyBytes = Unsafe.ReadUnaligned<int>(ptr + keyOffsetsOff + (long)keyCount * sizeof(int));
                long postingsOff = keyBytesOff + totalKeyBytes;
                long expectedSize = postingsOff + (long)postingCount * sizeof(uint);
                if (expectedSize != fileInfo.Length) return false;

                ReleaseMmapLocked();
                ReleasePackedLocked();
                _entries.Clear();
                _symSpellDeleteHashes.Clear();
                _sortedKeys = null;
                _symSpellBuilt = false;

                _mmapFile = mmf;
                _mmapAccessor = accessor;
                _mmapPtr = ptr;
                _mmapKeyCount = keyCount;
                _mmapPostingCount = postingCount;
                _mmapKeyOffsetsByteOffset = keyOffsetsOff;
                _mmapPostingOffsetsByteOffset = postingOffsetsOff;
                _mmapKeyBytesOffset = keyBytesOff;
                _mmapPostingsOffset = postingsOff;

                mmf = null;
                accessor = null;
                ptr = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                if (ptr != null && accessor is not null)
                {
                    accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                }
                accessor?.Dispose();
                mmf?.Dispose();
            }
        }
    }

    public List<uint> QueryExactOrPrefix(
        string normalizedPrefix,
        int maxCandidates,
        CancellationToken cancellationToken = default)
    {
        var results = new List<uint>();
        if (string.IsNullOrEmpty(normalizedPrefix) || maxCandidates <= 0)
        {
            return results;
        }

        lock (_lock)
        {
            if (_mmapPtr != null)
            {
                return QueryExactOrPrefixMmapLocked(normalizedPrefix, maxCandidates, cancellationToken);
            }

            if (_packedKeyBytes is not null)
            {
                return QueryExactOrPrefixPackedLocked(normalizedPrefix, maxCandidates, cancellationToken);
            }

            string[] keys = EnsureSortedKeysLocked();
            int start = Array.BinarySearch(keys, normalizedPrefix, StringComparer.Ordinal);
            if (start < 0)
            {
                start = ~start;
            }

            var seen = new HashSet<uint>();
            for (int i = start; i < keys.Length && results.Count < maxCandidates; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = keys[i];
                if (!key.StartsWith(normalizedPrefix, StringComparison.Ordinal))
                {
                    break;
                }

                AppendRecordIds(_entries[key], results, seen, maxCandidates);
            }
        }

        return results;
    }

    public List<uint> QueryFuzzy(
        string normalizedTerm,
        int maxEditDistance,
        int maxCandidates,
        CancellationToken cancellationToken = default)
    {
        var results = new List<uint>();
        if (string.IsNullOrEmpty(normalizedTerm) || maxEditDistance <= 0 || maxCandidates <= 0)
        {
            return results;
        }

        var exactSeen = new HashSet<uint>();
        var d1Seen = new HashSet<uint>();
        var d2Seen = new HashSet<uint>();
        var exactBucket = new List<uint>();
        var d1Bucket = new List<uint>();
        var d2Bucket = new List<uint>();
        var checkedCandidates = new HashSet<string>(StringComparer.Ordinal);

        lock (_lock)
        {
            EnsureMutableFromMmapLocked();
            EnsureMutableFromPackedLocked();
            if (_entries.TryGetValue(normalizedTerm, out var exactVal))
            {
                AppendRecordIds(exactVal, exactBucket, exactSeen, maxCandidates);
            }

            // O(1) SymSpell symmetric-delete lookup: generate <= maxEditDistance deletes of the
            // query prefix and verify only the matching dictionary candidates.
            EnsureSymSpellBuiltLocked();
            string[] keys = _sortedKeys!;
            string queryPrefix = normalizedTerm.Length > SymSpellPrefixLength
                ? normalizedTerm[..SymSpellPrefixLength]
                : normalizedTerm;

            var queryDeleteHashes = new HashSet<ulong> { HashString64(queryPrefix) };
            CollectDeleteHashes(queryPrefix, 0, Math.Min(maxEditDistance, SymSpellMaxEditDistance), queryDeleteHashes);

            foreach (ulong delHash in queryDeleteHashes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_symSpellDeleteHashes.TryGetValue(delHash, out var candidateIndices))
                {
                    continue;
                }

                for (int i = 0; i < candidateIndices.Count; i++)
                {
                    string candidate = keys[candidateIndices[i]];
                    if (!checkedCandidates.Add(candidate)) continue;
                    if (Math.Abs(candidate.Length - normalizedTerm.Length) > maxEditDistance) continue;

                    int dist = SmithWatermanScorer.BoundedDamerauLevenshtein(candidate, normalizedTerm, maxEditDistance);
                    if (dist > maxEditDistance || !_entries.TryGetValue(candidate, out var val)) continue;

                    if (dist == 0) AppendRecordIds(val, exactBucket, exactSeen, maxCandidates);
                    else if (dist == 1) AppendRecordIds(val, d1Bucket, d1Seen, maxCandidates);
                    else AppendRecordIds(val, d2Bucket, d2Seen, maxCandidates);
                }
            }
        }

        var mergedSeen = new HashSet<uint>();
        AppendUniqueUpTo(results, exactBucket, mergedSeen, maxCandidates);
        AppendUniqueUpTo(results, d1Bucket, mergedSeen, maxCandidates);
        AppendUniqueUpTo(results, d2Bucket, mergedSeen, maxCandidates);
        return results;
    }

    private void InsertKey(string key, uint recordId)
    {
        if (!_entries.TryGetValue(key, out var existing))
        {
            _entries[key] = recordId;
            return;
        }

        if (existing is uint firstId)
        {
            if (firstId == recordId) return;
            _entries[key] = new List<uint>(2) { firstId, recordId };
        }
        else if (existing is List<uint> list)
        {
            if (list[^1] != recordId)
            {
                list.Add(recordId);
            }
        }
    }

    private void EnsureSymSpellBuiltLocked()
    {
        if (_symSpellBuilt) return;
        _symSpellDeleteHashes.Clear();
        string[] keys = EnsureSortedKeysLocked();
        var deletes = new HashSet<ulong>();
        for (int keyIdx = 0; keyIdx < keys.Length; keyIdx++)
        {
            string key = keys[keyIdx];
            if (key.Length < 2) continue;
            string prefix = key.Length > SymSpellPrefixLength ? key[..SymSpellPrefixLength] : key;
            deletes.Clear();
            deletes.Add(HashString64(prefix));
            CollectDeleteHashes(prefix, 0, SymSpellMaxEditDistance, deletes);
            foreach (ulong delHash in deletes)
            {
                if (!_symSpellDeleteHashes.TryGetValue(delHash, out var list))
                {
                    list = new List<int>(1);
                    _symSpellDeleteHashes[delHash] = list;
                }
                list.Add(keyIdx);
            }
        }
        _symSpellBuilt = true;
    }

    private static void CollectDeleteHashes(ReadOnlySpan<char> word, int editDistance, int maxEditDistance, HashSet<ulong> deletes)
    {
        if (editDistance >= maxEditDistance || word.Length <= 1) return;
        int nextDist = editDistance + 1;
        Span<char> buf = word.Length <= 64 ? stackalloc char[word.Length - 1] : new char[word.Length - 1];
        for (int i = 0; i < word.Length; i++)
        {
            if (i > 0) word[..i].CopyTo(buf);
            if (i + 1 < word.Length) word[(i + 1)..].CopyTo(buf[i..]);
            ulong hash = HashSpan64(buf);
            if (deletes.Add(hash) && nextDist < maxEditDistance)
            {
                CollectDeleteHashes(buf, nextDist, maxEditDistance, deletes);
            }
        }
    }

    private static ulong HashString64(string text) => HashSpan64(text.AsSpan());

    private static ulong HashSpan64(ReadOnlySpan<char> span)
    {
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < span.Length; i++)
        {
            hash = (hash ^ span[i]) * 1099511628211UL;
        }
        return hash;
    }

    private string[] EnsureSortedKeysLocked()
    {
        if (_sortedKeys is not null)
        {
            return _sortedKeys;
        }

        var keys = new string[_entries.Count];
        _entries.Keys.CopyTo(keys, 0);
        Array.Sort(keys, StringComparer.Ordinal);
        _sortedKeys = keys;
        return keys;
    }

    private static void AppendRecordIds(object entryValue, List<uint> dest, HashSet<uint> seen, int maxCount)
    {
        if (entryValue is uint singleId)
        {
            if (seen.Add(singleId) && dest.Count < maxCount)
            {
                dest.Add(singleId);
            }
            return;
        }

        if (entryValue is List<uint> list)
        {
            for (int i = 0; i < list.Count && dest.Count < maxCount; i++)
            {
                uint id = list[i];
                if (seen.Add(id))
                {
                    dest.Add(id);
                }
            }
        }
    }

    private List<uint> QueryExactOrPrefixMmapLocked(
        string normalizedPrefix,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var results = new List<uint>();
        if (_mmapPtr == null || _mmapKeyCount == 0) return results;

        byte[] prefixBytes = Encoding.UTF8.GetBytes(normalizedPrefix);
        int lo = 0;
        int hi = _mmapKeyCount - 1;
        int start = _mmapKeyCount;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var midKey = GetMmapKeySpan(mid);
            int cmp = midKey.SequenceCompareTo(prefixBytes);
            if (cmp >= 0)
            {
                start = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        var seen = new HashSet<uint>();
        for (int i = start; i < _mmapKeyCount && results.Count < maxCandidates; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = GetMmapKeySpan(i);
            if (!key.StartsWith(prefixBytes)) break;

            int pStart = Unsafe.ReadUnaligned<int>(_mmapPtr + _mmapPostingOffsetsByteOffset + (long)i * sizeof(int));
            int pEnd = Unsafe.ReadUnaligned<int>(_mmapPtr + _mmapPostingOffsetsByteOffset + (long)(i + 1) * sizeof(int));
            for (int p = pStart; p < pEnd && results.Count < maxCandidates; p++)
            {
                uint id = Unsafe.ReadUnaligned<uint>(_mmapPtr + _mmapPostingsOffset + (long)p * sizeof(uint));
                if (seen.Add(id))
                {
                    results.Add(id);
                }
            }
        }

        return results;
    }

    private ReadOnlySpan<byte> GetMmapKeySpan(int index)
    {
        int start = Unsafe.ReadUnaligned<int>(_mmapPtr + _mmapKeyOffsetsByteOffset + (long)index * sizeof(int));
        int end = Unsafe.ReadUnaligned<int>(_mmapPtr + _mmapKeyOffsetsByteOffset + (long)(index + 1) * sizeof(int));
        return new ReadOnlySpan<byte>(_mmapPtr + _mmapKeyBytesOffset + start, end - start);
    }

    private void EnsureMutableFromMmapLocked()
    {
        if (_mmapPtr == null) return;

        for (int i = 0; i < _mmapKeyCount; i++)
        {
            string key = Encoding.UTF8.GetString(GetMmapKeySpan(i));
            int pStart = Unsafe.ReadUnaligned<int>(_mmapPtr + _mmapPostingOffsetsByteOffset + (long)i * sizeof(int));
            int pEnd = Unsafe.ReadUnaligned<int>(_mmapPtr + _mmapPostingOffsetsByteOffset + (long)(i + 1) * sizeof(int));
            for (int p = pStart; p < pEnd; p++)
            {
                uint id = Unsafe.ReadUnaligned<uint>(_mmapPtr + _mmapPostingsOffset + (long)p * sizeof(uint));
                InsertKey(key, id);
            }
        }
        _sortedKeys = null;
        ReleaseMmapLocked();
    }

    private void PackInMemoryLocked()
    {
        string[] keys = EnsureSortedKeysLocked();
        int keyCount = keys.Length;
        using var keyBytesStream = new MemoryStream(Math.Max(256, keyCount * 10));
        var keyOffsets = new int[keyCount + 1];
        var postingOffsets = new int[keyCount + 1];
        var postings = new List<uint>(keyCount);

        for (int i = 0; i < keyCount; i++)
        {
            keyOffsets[i] = (int)keyBytesStream.Length;
            byte[] utf8 = Encoding.UTF8.GetBytes(keys[i]);
            keyBytesStream.Write(utf8, 0, utf8.Length);

            postingOffsets[i] = postings.Count;
            object val = _entries[keys[i]];
            if (val is uint singleId)
            {
                postings.Add(singleId);
            }
            else if (val is List<uint> list)
            {
                postings.AddRange(list);
            }
        }
        keyOffsets[keyCount] = (int)keyBytesStream.Length;
        postingOffsets[keyCount] = postings.Count;

        _packedKeyBytes = keyBytesStream.ToArray();
        _packedKeyOffsets = keyOffsets;
        _packedPostings = postings.ToArray();
        _packedPostingOffsets = postingOffsets;
        _packedKeyCount = keyCount;

        _entries.Clear();
        _sortedKeys = null;
        _symSpellDeleteHashes.Clear();
        _symSpellBuilt = false;
    }

    private void EnsureMutableFromPackedLocked()
    {
        if (_packedKeyBytes is null || _packedKeyOffsets is null || _packedPostings is null || _packedPostingOffsets is null)
        {
            return;
        }

        for (int i = 0; i < _packedKeyCount; i++)
        {
            int kStart = _packedKeyOffsets[i];
            int kEnd = _packedKeyOffsets[i + 1];
            string key = Encoding.UTF8.GetString(_packedKeyBytes, kStart, kEnd - kStart);
            int pStart = _packedPostingOffsets[i];
            int pEnd = _packedPostingOffsets[i + 1];
            for (int p = pStart; p < pEnd; p++)
            {
                InsertKey(key, _packedPostings[p]);
            }
        }

        ReleasePackedLocked();
        _sortedKeys = null;
    }

    private void ReleasePackedLocked()
    {
        _packedKeyBytes = null;
        _packedKeyOffsets = null;
        _packedPostings = null;
        _packedPostingOffsets = null;
        _packedKeyCount = 0;
    }

    private List<uint> QueryExactOrPrefixPackedLocked(
        string normalizedPrefix,
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        var results = new List<uint>();
        if (_packedKeyBytes is null || _packedKeyOffsets is null || _packedPostings is null || _packedPostingOffsets is null || _packedKeyCount == 0)
        {
            return results;
        }

        byte[] prefixBytes = Encoding.UTF8.GetBytes(normalizedPrefix);
        int lo = 0;
        int hi = _packedKeyCount - 1;
        int start = _packedKeyCount;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int kStart = _packedKeyOffsets[mid];
            int kEnd = _packedKeyOffsets[mid + 1];
            var midKey = _packedKeyBytes.AsSpan(kStart, kEnd - kStart);
            int cmp = midKey.SequenceCompareTo(prefixBytes);
            if (cmp >= 0)
            {
                start = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        var seen = new HashSet<uint>();
        for (int i = start; i < _packedKeyCount && results.Count < maxCandidates; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int kStart = _packedKeyOffsets[i];
            int kEnd = _packedKeyOffsets[i + 1];
            var key = _packedKeyBytes.AsSpan(kStart, kEnd - kStart);
            if (!key.StartsWith(prefixBytes)) break;

            int pStart = _packedPostingOffsets[i];
            int pEnd = _packedPostingOffsets[i + 1];
            for (int p = pStart; p < pEnd && results.Count < maxCandidates; p++)
            {
                uint id = _packedPostings[p];
                if (seen.Add(id))
                {
                    results.Add(id);
                }
            }
        }

        return results;
    }

    private void ReleaseMmapLocked()
    {
        if (_mmapPtr != null && _mmapAccessor is not null)
        {
            _mmapAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
        _mmapPtr = null;
        _mmapAccessor?.Dispose();
        _mmapAccessor = null;
        _mmapFile?.Dispose();
        _mmapFile = null;
        _mmapKeyCount = 0;
        _mmapPostingCount = 0;
    }

    private static void AppendUniqueUpTo(List<uint> dest, List<uint> source, HashSet<uint> seen, int maxCount)
    {
        for (int i = 0; i < source.Count && dest.Count < maxCount; i++)
        {
            uint id = source[i];
            if (seen.Add(id))
            {
                dest.Add(id);
            }
        }
    }
}
