using System;

namespace FlashSearch.Core.Services;

/// <summary>
/// Modified Smith-Waterman fuzzy/substring relevance scorer inspired by fzf.
/// Rewards exact matches, prefixes, consecutive hits, word/path/camelCase boundaries,
/// compact spans, and bounded frecency; penalizes gaps without scanning the whole index.
/// </summary>
public static class SmithWatermanScorer
{
    private const int ScoreMatch = 16;
    private const int ScoreGapStart = -3;
    private const int ScoreGapExtension = -1;
    private const int BonusBoundary = ScoreMatch / 2;       // +8
    private const int BonusNonWord = ScoreMatch / 2;        // +8
    private const int BonusCamel = BonusBoundary - 1;       // +7
    private const int BonusConsecutive = 12;
    private const int BonusFirstCharMultiplier = 2;
    private const int MaxStackTextLength = 256;
    private const int MaxStackPatternLength = 64;

    public static int ScoreCandidate(
        ReadOnlySpan<char> originalName,
        ReadOnlySpan<char> normalizedName,
        ReadOnlySpan<char> normalizedFullPath,
        ReadOnlySpan<char> normalizedQuery,
        string[] normalizedTokens,
        int pathDepth,
        int launchCount,
        bool isDirectory)
    {
        if (normalizedQuery.IsEmpty || normalizedTokens.Length == 0)
        {
            return 0;
        }

        int score = 0;

        // 1. Exact & prefix filename bonuses (highest priority)
        if (normalizedName.Equals(normalizedQuery, StringComparison.Ordinal))
        {
            score += 4_000;
        }
        else if (normalizedName.StartsWith(normalizedQuery, StringComparison.Ordinal))
        {
            score += 2_200;
        }
        else if (normalizedName.IndexOf(normalizedQuery, StringComparison.Ordinal) >= 0)
        {
            score += 1_100;
        }

        // 2. Per-token Smith-Waterman alignment on filename (preferred) or path
        int tokenSum = 0;
        foreach (var token in normalizedTokens)
        {
            if (token.Length == 0) continue;
            var tokenSpan = token.AsSpan();

            int nameSw = ScoreSmithWaterman(originalName, normalizedName, tokenSpan);
            if (nameSw > 0)
            {
                // Prefer filename matches over path-only matches
                tokenSum += nameSw + 400;
                continue;
            }

            int pathSw = ScoreSmithWaterman(normalizedFullPath, normalizedFullPath, tokenSpan);
            if (pathSw > 0)
            {
                tokenSum += pathSw;
                continue;
            }

            // Typo recovery fallback: bounded Damerau-Levenshtein on filename
            int dist = BoundedDamerauLevenshtein(normalizedName, tokenSpan, maxDistance: 2);
            if (dist <= 2)
            {
                tokenSum += dist == 1 ? 150 : 60;
            }
        }

        score += tokenSum;

        // 3. Structural signals: shallower paths & directories slightly favored on ties
        score -= Math.Min(pathDepth * 4, 80);
        if (isDirectory)
        {
            score += 10;
        }

        // 4. Bounded frecency weight so launch count breaks ties without overriding exact matches
        if (launchCount > 0)
        {
            score += Math.Min(launchCount * 15, 250);
        }

        return score;
    }

    public static int ScoreSmithWaterman(
        ReadOnlySpan<char> originalText,
        ReadOnlySpan<char> normalizedText,
        ReadOnlySpan<char> normalizedPattern)
    {
        int n = normalizedText.Length;
        int m = normalizedPattern.Length;
        if (m == 0 || n == 0 || m > n)
        {
            return 0;
        }

        // Fast exact substring check
        int exactIdx = normalizedText.IndexOf(normalizedPattern, StringComparison.Ordinal);

        // Nucleo-style subsequence prefilter: reject non-matching texts in O(n) before DP
        if (exactIdx < 0)
        {
            int pos = 0;
            for (int i = 0; i < m; i++)
            {
                int found = normalizedText[pos..].IndexOf(normalizedPattern[i]);
                if (found < 0) return 0;
                pos += found + 1;
            }
        }

        if (n > MaxStackTextLength || m > MaxStackPatternLength)
        {
            if (exactIdx >= 0)
            {
                return ScoreMatch * m + (exactIdx == 0 ? 32 : 8);
            }

            // Greedy subsequence fallback for long paths > 256 chars
            return ScoreMatch * m;
        }

        Span<int> prevRow = stackalloc int[n];
        Span<int> currRow = stackalloc int[n];
        Span<int> bonus = stackalloc int[n];

        char prevOrig = '/';
        for (int j = 0; j < n; j++)
        {
            char origCh = j < originalText.Length ? originalText[j] : normalizedText[j];
            bonus[j] = ComputeBoundaryBonus(prevOrig, origCh);
            prevOrig = origCh;
        }

        int bestScore = 0;

        // First pattern character
        char p0 = normalizedPattern[0];
        bool anyFirst = false;
        for (int j = 0; j < n; j++)
        {
            if (normalizedText[j] == p0)
            {
                anyFirst = true;
                int s = ScoreMatch + bonus[j] * BonusFirstCharMultiplier;
                // Reward earlier occurrence
                s -= Math.Min(j, 24);
                prevRow[j] = s;
                if (m == 1 && s > bestScore)
                {
                    bestScore = s;
                }
            }
            else
            {
                prevRow[j] = 0;
            }
        }

        if (!anyFirst)
        {
            return 0;
        }

        for (int i = 1; i < m; i++)
        {
            char pi = normalizedPattern[i];
            bool rowMatched = false;
            int maxLeft = 0;
            int lastMatchIdx = -1;

            for (int j = 0; j < n; j++)
            {
                if (j > 0 && prevRow[j - 1] > 0)
                {
                    int candidateLeft = prevRow[j - 1];
                    if (candidateLeft > maxLeft)
                    {
                        maxLeft = candidateLeft;
                        lastMatchIdx = j - 1;
                    }
                }

                if (normalizedText[j] == pi && maxLeft > 0)
                {
                    rowMatched = true;
                    int gap = j - 1 - lastMatchIdx;
                    int diag = prevRow[j - 1] > 0
                        ? prevRow[j - 1] + ScoreMatch + Math.Max(bonus[j], BonusConsecutive)
                        : 0;
                    int gapped = gap > 0
                        ? maxLeft + ScoreMatch + bonus[j] + ScoreGapStart + (gap - 1) * ScoreGapExtension
                        : diag;

                    int cell = Math.Max(diag, gapped);
                    currRow[j] = Math.Max(0, cell);
                    if (i == m - 1 && currRow[j] > bestScore)
                    {
                        bestScore = currRow[j];
                    }
                }
                else
                {
                    currRow[j] = 0;
                }
            }

            if (!rowMatched)
            {
                return 0;
            }

            currRow.CopyTo(prevRow);
        }

        if (exactIdx == 0)
        {
            bestScore += 64;
        }
        else if (exactIdx > 0)
        {
            bestScore += 24;
        }

        return bestScore;
    }

    public static int BoundedDamerauLevenshtein(
        ReadOnlySpan<char> source,
        ReadOnlySpan<char> target,
        int maxDistance)
    {
        int n = source.Length;
        int m = target.Length;
        if (Math.Abs(n - m) > maxDistance)
        {
            return maxDistance + 1;
        }

        if (n == 0) return m;
        if (m == 0) return n;
        if (n > MaxStackTextLength || m > MaxStackPatternLength)
        {
            return maxDistance + 1;
        }

        // O(n) Myers 64-bit bit-parallel Levenshtein pre-filter (rapidfuzz-cpp / nucleo strategy).
        // Any Damerau transposition reduces edit distance by at most maxDistance, so if standard
        // Levenshtein exceeds 2 * maxDistance, Damerau-Levenshtein cannot be <= maxDistance.
        if (m <= 64 && BoundedMyersLevenshtein64(source, target) > maxDistance * 2)
        {
            return maxDistance + 1;
        }

        int stride = m + 1;
        Span<int> d = stackalloc int[(n + 1) * stride];

        for (int i = 0; i <= n; i++) d[i * stride] = i;
        for (int j = 0; j <= m; j++) d[j] = j;

        for (int i = 1; i <= n; i++)
        {
            int rowMin = int.MaxValue;
            char si = source[i - 1];
            for (int j = 1; j <= m; j++)
            {
                char tj = target[j - 1];
                int cost = si == tj ? 0 : 1;
                int del = d[(i - 1) * stride + j] + 1;
                int ins = d[i * stride + (j - 1)] + 1;
                int sub = d[(i - 1) * stride + (j - 1)] + cost;
                int val = Math.Min(del, Math.Min(ins, sub));

                if (i > 1 && j > 1 && si == target[j - 2] && source[i - 2] == tj)
                {
                    val = Math.Min(val, d[(i - 2) * stride + (j - 2)] + cost);
                }

                d[i * stride + j] = val;
                if (val < rowMin) rowMin = val;
            }

            if (rowMin > maxDistance)
            {
                return maxDistance + 1;
            }
        }

        return d[n * stride + m];
    }

    /// <summary>
    /// Myers' O(n) 64-bit bit-parallel Levenshtein distance for patterns up to 64 characters,
    /// with precomputed ASCII PatternMatchVector (rapidfuzz-cpp style).
    /// </summary>
    public static int BoundedMyersLevenshtein64(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern)
    {
        // Strip common prefix and suffix (rapidfuzz-cpp remove_common_affix)
        int start = 0;
        int minLen = Math.Min(text.Length, pattern.Length);
        while (start < minLen && text[start] == pattern[start]) start++;
        int textEnd = text.Length;
        int patEnd = pattern.Length;
        while (textEnd > start && patEnd > start && text[textEnd - 1] == pattern[patEnd - 1])
        {
            textEnd--;
            patEnd--;
        }

        text = text[start..textEnd];
        pattern = pattern[start..patEnd];

        int m = pattern.Length;
        if (m == 0) return text.Length;
        if (text.Length == 0) return m;
        if (m > 64) return Math.Max(text.Length, m);

        Span<ulong> asciiEq = stackalloc ulong[128];
        asciiEq.Clear();
        bool hasNonAscii = false;
        for (int j = 0; j < m; j++)
        {
            char pc = pattern[j];
            if (pc < 128) asciiEq[pc] |= 1UL << j;
            else hasNonAscii = true;
        }

        ulong vp = ulong.MaxValue;
        ulong vn = 0;
        int score = m;
        ulong highBit = 1UL << (m - 1);

        for (int i = 0; i < text.Length; i++)
        {
            char tc = text[i];
            ulong eq = tc < 128 ? asciiEq[tc] : 0UL;
            if (hasNonAscii && tc >= 128)
            {
                for (int j = 0; j < m; j++)
                {
                    if (pattern[j] == tc) eq |= 1UL << j;
                }
            }

            ulong xv = eq | vn;
            ulong xh = (((eq & vp) + vp) ^ vp) | eq;
            ulong ph = vn | ~(xh | vp);
            ulong mh = vp & xh;

            if ((ph & highBit) != 0) score++;
            else if ((mh & highBit) != 0) score--;

            ph = (ph << 1) | 1UL;
            mh <<= 1;
            vp = mh | ~(xv | ph);
            vn = ph & xv;
        }

        return score;
    }

    private static int ComputeBoundaryBonus(char prev, char curr)
    {
        if (prev is '/' or '\\')
        {
            return BonusBoundary + 4;
        }
        if (prev is '_' or '-' or '.' or ' ')
        {
            return BonusBoundary;
        }
        if (char.IsLower(prev) && char.IsUpper(curr))
        {
            return BonusCamel;
        }
        if (!char.IsLetterOrDigit(prev) && char.IsLetterOrDigit(curr))
        {
            return BonusNonWord;
        }
        return 0;
    }
}
