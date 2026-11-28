using System;
using System.Collections.Generic;
using System.Threading;

namespace FlashSearch.Core.Services;

/// <summary>
/// Compact sorted-dictionary + SymSpell symmetric-delete index over unique normalized filenames, stems, and tokens.
/// Supports O(log N) prefix enumeration (1-2 char queries) and O(1) symmetric-delete typo recovery (1-2 edits).
/// </summary>
public sealed class PrefixFstIndex
{
    private const int SymSpellMaxEditDistance = 2;
    private const int SymSpellPrefixLength = 7;

    private readonly Dictionary<string, object> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _symSpellDeletes = new(StringComparer.Ordinal);
    private string[]? _sortedKeys;
    private readonly object _lock = new();

    public int UniqueKeyCount
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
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
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _symSpellDeletes.Clear();
            _sortedKeys = null;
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
            if (_entries.TryGetValue(normalizedTerm, out var exactVal))
            {
                AppendRecordIds(exactVal, exactBucket, exactSeen, maxCandidates);
            }

            // O(1) SymSpell symmetric-delete lookup: generate <= maxEditDistance deletes of the
            // query prefix and verify only the matching dictionary candidates.
            string queryPrefix = normalizedTerm.Length > SymSpellPrefixLength
                ? normalizedTerm[..SymSpellPrefixLength]
                : normalizedTerm;

            var queryDeletes = new HashSet<string>(StringComparer.Ordinal) { queryPrefix };
            CollectDeletes(queryPrefix, 0, Math.Min(maxEditDistance, SymSpellMaxEditDistance), queryDeletes);

            foreach (string del in queryDeletes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_symSpellDeletes.TryGetValue(del, out var candidates))
                {
                    continue;
                }

                for (int i = 0; i < candidates.Count; i++)
                {
                    string candidate = candidates[i];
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
            // Box single uint only when shared, or store uint directly for unique keys
            _entries[key] = recordId;
            IndexSymSpellDeletesLocked(key);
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

    private void IndexSymSpellDeletesLocked(string key)
    {
        if (key.Length < 2) return;
        string prefix = key.Length > SymSpellPrefixLength ? key[..SymSpellPrefixLength] : key;
        var deletes = new HashSet<string>(StringComparer.Ordinal) { prefix };
        CollectDeletes(prefix, 0, SymSpellMaxEditDistance, deletes);
        foreach (string del in deletes)
        {
            if (!_symSpellDeletes.TryGetValue(del, out var list))
            {
                list = new List<string>(1);
                _symSpellDeletes[del] = list;
            }
            list.Add(key);
        }
    }

    private static void CollectDeletes(string word, int editDistance, int maxEditDistance, HashSet<string> deletes)
    {
        if (editDistance >= maxEditDistance || word.Length <= 1) return;
        int nextDist = editDistance + 1;
        for (int i = 0; i < word.Length; i++)
        {
            string delete = word.Remove(i, 1);
            if (deletes.Add(delete) && nextDist < maxEditDistance)
            {
                CollectDeletes(delete, nextDist, maxEditDistance, deletes);
            }
        }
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
