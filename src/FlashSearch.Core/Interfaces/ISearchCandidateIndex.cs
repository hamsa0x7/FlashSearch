using System;
using System.Collections.Generic;
using System.Threading;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Interfaces;

/// <summary>
/// Result of candidate retrieval from the layered index prior to arena verification and ranking.
/// </summary>
public readonly record struct CandidateMatchSet(
    IReadOnlyList<uint> RecordIds,
    bool UsedFuzzyFallback);

/// <summary>
/// Layered candidate index interface decoupling candidate generation (trigrams, Roaring bitmaps, FST)
/// from the unmanaged SearchArena record store.
/// </summary>
public interface ISearchCandidateIndex
{
    int Count { get; }

    void Add(
        uint recordId,
        ReadOnlySpan<char> normalizedName,
        string extension,
        bool isDirectory,
        bool isCloudOnly,
        bool isHidden,
        FileCategory category);

    void Remove(uint recordId);

    void Clear();

    CandidateMatchSet QueryCandidates(
        IReadOnlyList<string> normalizedTerms,
        FileCategory category,
        string? requiredExtension,
        int maxCandidates,
        CancellationToken cancellationToken = default);
}
