using System;
using System.Collections.Generic;
using System.Threading;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Services;

/// <summary>
/// Combines TrigramRoaringIndex (substring + metadata bitmaps) and PrefixFstIndex (exact, prefix, and fuzzy Levenshtein)
/// behind ISearchCandidateIndex.
/// </summary>
public sealed class LayeredSearchIndex : ISearchCandidateIndex
{
    private readonly bool _deferPrefixFst;
    private Action? _deferredPrefixBuilder;
    private bool _prefixFstBuilt;

    public TrigramRoaringIndex Trigrams { get; } = new();
    public PrefixFstIndex PrefixFst { get; } = new();

    public LayeredSearchIndex(bool deferPrefixFst = false)
    {
        _deferPrefixFst = deferPrefixFst;
        _prefixFstBuilt = !deferPrefixFst;
    }

    public void SetDeferredPrefixBuilder(Action builder)
    {
        _deferredPrefixBuilder = builder;
    }

    public bool TryLoadPrefixFstMmap(string filePath)
    {
        if (!PrefixFst.TryLoadMmap(filePath))
        {
            return false;
        }

        _prefixFstBuilt = true;
        _deferredPrefixBuilder = null;
        return true;
    }

    private void EnsurePrefixFst()
    {
        if (_prefixFstBuilt) return;
        _deferredPrefixBuilder?.Invoke();
        _prefixFstBuilt = true;
        _deferredPrefixBuilder = null;
    }

    public int Count => Trigrams.Count;

    public void Add(
        uint recordId,
        ReadOnlySpan<char> normalizedName,
        string extension,
        bool isDirectory,
        bool isCloudOnly,
        bool isHidden,
        FileCategory category)
    {
        Trigrams.Add(recordId, normalizedName, extension, isDirectory, isCloudOnly, isHidden, category);
        if (_prefixFstBuilt)
        {
            PrefixFst.Add(recordId, normalizedName);
        }
    }

    public void Remove(uint recordId)
    {
        Trigrams.Remove(recordId);
    }

    public void Clear()
    {
        Trigrams.Clear();
        PrefixFst.Clear();
    }

    public CandidateMatchSet QueryCandidates(
        IReadOnlyList<string> normalizedTerms,
        FileCategory category,
        string? requiredExtension,
        int maxCandidates,
        CancellationToken cancellationToken = default)
    {
        if (normalizedTerms.Count == 0 || maxCandidates <= 0)
        {
            return new CandidateMatchSet(Array.Empty<uint>(), false);
        }

        // 1. Primary path: trigram + Roaring bitmap intersection (handles >= 3 char substrings + metadata filters)
        if (Trigrams.TryQueryCandidates(normalizedTerms, category, requiredExtension, maxCandidates, out var trigramIds, cancellationToken))
        {
            if (trigramIds.Count > 0)
            {
                return new CandidateMatchSet(trigramIds, false);
            }
        }
        else
        {
            // 2. Short query (< 3 chars): FST prefix lookup + Roaring metadata filter
            EnsurePrefixFst();
            var prefixIds = PrefixFst.QueryExactOrPrefix(normalizedTerms[0], int.MaxValue, cancellationToken);
            if (prefixIds.Count > 0)
            {
                var filtered = Trigrams.FilterCandidates(prefixIds, category, requiredExtension, maxCandidates);
                if (filtered.Count > 0)
                {
                    return new CandidateMatchSet(filtered, false);
                }
            }
            return new CandidateMatchSet(Array.Empty<uint>(), false);
        }

        // 3. Typo-recovery fallback via Levenshtein-pruned FST traversal (edit distance 1-2).
        // Never fuzzy-match numeric tokens (e.g. "00000043" must not match "00000042").
        if (normalizedTerms.Count == 1)
        {
            string primaryTerm = normalizedTerms[0];
            if (primaryTerm.Length >= 3 && !ContainsDigit(primaryTerm))
            {
                EnsurePrefixFst();
                int maxDist = primaryTerm.Length >= 5 ? 2 : 1;
                var fuzzyIds = PrefixFst.QueryFuzzy(primaryTerm, maxDist, int.MaxValue, cancellationToken);
                if (fuzzyIds.Count > 0)
                {
                    var filtered = Trigrams.FilterCandidates(fuzzyIds, category, requiredExtension, maxCandidates);
                    if (filtered.Count > 0)
                    {
                        return new CandidateMatchSet(filtered, true);
                    }
                }
            }
        }
        else
        {
            HashSet<uint>? intersection = null;
            foreach (string term in normalizedTerms)
            {
                List<uint> termMatches;
                if (term.Length < 3 || ContainsDigit(term))
                {
                    if (term.Length >= 3 &&
                        Trigrams.TryQueryCandidates([term], category, requiredExtension, int.MaxValue, out var exactTrigramMatches, cancellationToken) &&
                        exactTrigramMatches.Count > 0)
                    {
                        termMatches = exactTrigramMatches;
                    }
                    else
                    {
                        EnsurePrefixFst();
                        var exactOrPrefix = PrefixFst.QueryExactOrPrefix(term, int.MaxValue, cancellationToken);
                        termMatches = Trigrams.FilterCandidates(exactOrPrefix, category, requiredExtension, int.MaxValue);
                    }
                }
                else if (Trigrams.TryQueryCandidates([term], category, requiredExtension, int.MaxValue, out var trigramMatches, cancellationToken) &&
                    trigramMatches.Count > 0)
                {
                    termMatches = trigramMatches;
                }
                else
                {
                    EnsurePrefixFst();
                    int maxDist = term.Length >= 5 ? 2 : 1;
                    var fuzzy = PrefixFst.QueryFuzzy(term, maxDist, int.MaxValue, cancellationToken);
                    termMatches = Trigrams.FilterCandidates(fuzzy, category, requiredExtension, int.MaxValue);
                }

                if (termMatches.Count == 0)
                {
                    return new CandidateMatchSet(Array.Empty<uint>(), false);
                }

                if (intersection is null)
                {
                    intersection = new HashSet<uint>(termMatches);
                }
                else
                {
                    intersection.IntersectWith(termMatches);
                    if (intersection.Count == 0)
                    {
                        return new CandidateMatchSet(Array.Empty<uint>(), false);
                    }
                }
            }

            if (intersection is not null && intersection.Count > 0)
            {
                var merged = new List<uint>(Math.Min(intersection.Count, maxCandidates));
                foreach (uint id in intersection)
                {
                    merged.Add(id);
                    if (merged.Count >= maxCandidates) break;
                }
                return new CandidateMatchSet(merged, true);
            }
        }

        return new CandidateMatchSet(Array.Empty<uint>(), false);
    }

    private static bool ContainsDigit(string term)
    {
        for (int i = 0; i < term.Length; i++)
        {
            if (char.IsDigit(term[i])) return true;
        }
        return false;
    }
}
