namespace FlashSearch.Core.Services;

/// <summary>Maps paths to arena records without retaining another copy of every full path.</summary>
internal sealed class IndexedPathLookup
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<int, uint> _primary = new();
    private readonly Dictionary<string, uint> _collisions = new(PathComparer);

    public bool Contains(string path, SearchArena arena)
    {
        return TryGetId(path, arena, out _);
    }

    public bool TryGetId(string path, SearchArena arena, out uint id)
    {
        int hash = PathComparer.GetHashCode(path);
        if (_primary.TryGetValue(hash, out id) && PathComparer.Equals(path, GetPath(arena, id)))
        {
            return true;
        }

        return _collisions.TryGetValue(path, out id);
    }

    public int RemoveUnseenUnderRoot(string rootPrefix, HashSet<uint> seenIds, SearchArena arena, Dictionary<string, uint> dirToRecordId)
    {
        int removed = 0;
        foreach (var entry in _primary)
        {
            if (seenIds.Contains(entry.Value))
            {
                continue;
            }

            string fullPath = GetPath(arena, entry.Value);
            if (fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                arena.RemoveRecord(entry.Value);
                _primary.Remove(entry.Key);
                dirToRecordId.Remove(fullPath);
                removed++;
            }
        }

        foreach (var entry in _collisions)
        {
            if (seenIds.Contains(entry.Value))
            {
                continue;
            }

            if (entry.Key.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                arena.RemoveRecord(entry.Value);
                _collisions.Remove(entry.Key);
                dirToRecordId.Remove(entry.Key);
                removed++;
            }
        }

        return removed;
    }

    public void Add(string path, uint id)
    {
        if (!_primary.TryAdd(PathComparer.GetHashCode(path), id))
        {
            _collisions.TryAdd(path, id);
        }
    }

    public bool Remove(string path, SearchArena arena, out uint id)
    {
        int hash = PathComparer.GetHashCode(path);
        if (_primary.TryGetValue(hash, out id) && PathComparer.Equals(path, GetPath(arena, id)))
        {
            return _primary.Remove(hash);
        }
        return _collisions.Remove(path, out id);
    }

    public void RemoveDescendants(string prefix, SearchArena arena)
    {
        // Dictionary.Remove permits removal while enumerating on .NET 8.
        foreach (var entry in _primary)
        {
            if (GetPath(arena, entry.Value).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                arena.RemoveRecord(entry.Value);
                _primary.Remove(entry.Key);
            }
        }
        foreach (var entry in _collisions)
        {
            if (entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                arena.RemoveRecord(entry.Value);
                _collisions.Remove(entry.Key);
            }
        }
    }

    private static string GetPath(SearchArena arena, uint id)
    {
        string path = arena.GetFullPath(id);
        return path.Length == 2 && path[1] == ':' ? path + "\\" : path;
    }
}
