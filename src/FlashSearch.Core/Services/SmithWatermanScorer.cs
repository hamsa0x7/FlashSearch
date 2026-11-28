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

        // Fast exact substring check when pattern is short or exact
        int exactIdx = normalizedText.IndexOf(normalizedPattern, StringComparison.Ordinal);

        if (n > MaxStackTextLength || m > MaxStackPatternLength)
        {
            return exactIdx >= 0 ? ScoreMatch * m + (exactIdx == 0 ? 32 : 8) : 0;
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
