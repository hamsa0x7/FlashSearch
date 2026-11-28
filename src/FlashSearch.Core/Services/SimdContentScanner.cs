using System;
using System.Buffers;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace FlashSearch.Core.Services;

/// <summary>
/// Zero-lock, memory-mapped SIMD content scanner for Tier-2 on-demand content: queries.
/// Never hydrates cloud-only placeholder files.
/// </summary>
public static class SimdContentScanner
{
    private const FileAttributes CloudDehydratedMask =
        FileAttributes.Offline |
        (FileAttributes)0x00040000 | // FILE_ATTRIBUTE_RECALL_ON_OPEN
        (FileAttributes)0x00400000;  // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

    public static unsafe bool ContainsTermMemoryMapped(string fullPath, string term, long maxFileBytes = 2 * 1024 * 1024)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrEmpty(term))
        {
            return false;
        }

        return ContainsTerm(fullPath, Encoding.UTF8.GetBytes(term.ToLowerInvariant()), maxFileBytes);
    }

    internal static unsafe bool ContainsTerm(string fullPath, ReadOnlySpan<byte> needleLower, long maxFileBytes,
        SearchValues<byte>? firstByteTargets = null)
    {
        return TryFindFirstMatchWithSnippet(
            fullPath, needleLower, maxFileBytes, firstByteTargets,
            out _, out _, out _, out _, extractSnippet: false);
    }

    internal static unsafe bool TryFindFirstMatchWithSnippet(
        string fullPath,
        ReadOnlySpan<byte> needleLower,
        long maxFileBytes,
        SearchValues<byte>? firstByteTargets,
        out int lineNumber,
        out string before,
        out string matchText,
        out string after,
        bool extractSnippet = true)
    {
        lineNumber = 0;
        before = string.Empty;
        matchText = string.Empty;
        after = string.Empty;

        var attributes = File.GetAttributes(fullPath);
        if ((attributes & CloudDehydratedMask) != 0)
        {
            return false;
        }

        using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        long length = stream.Length;
        if (length <= 0 || length > maxFileBytes)
        {
            return false;
        }

        if (needleLower.Length == 0 || needleLower.Length > length)
        {
            return false;
        }

        // A pooled read avoids two mapping handles for a small text file.
        if (length <= 64 * 1024)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent((int)length);
            try
            {
                var data = buffer.AsSpan(0, (int)length);
                int read = stream.ReadAtLeast(data, data.Length, false);
                var slice = data[..read];
                int matchOffset = FindFirstMatchOffset(slice, needleLower, firstByteTargets);
                if (matchOffset < 0) return false;
                if (extractSnippet)
                {
                    ExtractSnippet(slice, matchOffset, needleLower.Length, out lineNumber, out before, out matchText, out after);
                }
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        using var mmf = MemoryMappedFile.CreateFromFile(
            stream,
            mapName: null,
            capacity: 0,
            MemoryMappedFileAccess.Read,
            HandleInheritability.None,
            leaveOpen: false);

        using var accessor = mmf.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
        byte* ptr = null;
        accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            if (ptr == null)
            {
                return false;
            }

            var haystack = new ReadOnlySpan<byte>(ptr, (int)length);
            int matchOffset = FindFirstMatchOffset(haystack, needleLower, firstByteTargets);
            if (matchOffset < 0) return false;
            if (extractSnippet)
            {
                ExtractSnippet(haystack, matchOffset, needleLower.Length, out lineNumber, out before, out matchText, out after);
            }
            return true;
        }
        finally
        {
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    public static bool ContainsAsciiCaseInsensitive(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needleLower)
        => ContainsAsciiCaseInsensitive(haystack, needleLower, null);

    internal static SearchValues<byte> FirstByteTargets(byte firstLower)
    {
        bool isAsciiLetter = firstLower is >= (byte)'a' and <= (byte)'z';
        return isAsciiLetter
            ? SearchValues.Create([firstLower, (byte)(firstLower - 32)])
            : SearchValues.Create([firstLower]);
    }

    private static bool ContainsAsciiCaseInsensitive(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needleLower,
        SearchValues<byte>? firstByteTargets)
        => FindFirstMatchOffset(haystack, needleLower, firstByteTargets) >= 0;

    private static int FindFirstMatchOffset(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needleLower,
        SearchValues<byte>? firstByteTargets)
    {
        if (needleLower.Length == 0) return 0;
        if (needleLower.Length > haystack.Length) return -1;

        firstByteTargets ??= FirstByteTargets(needleLower[0]);

        int offset = 0;
        int limit = haystack.Length - needleLower.Length;
        while (offset <= limit)
        {
            int idx = haystack[offset..(limit + 1)].IndexOfAny(firstByteTargets);
            if (idx < 0)
            {
                return -1;
            }

            int candidateStart = offset + idx;
            if (FoldAscii(haystack[candidateStart + needleLower.Length - 1]) == needleLower[^1] &&
                MatchesAsciiCaseInsensitive(haystack.Slice(candidateStart, needleLower.Length), needleLower))
            {
                return candidateStart;
            }

            offset = candidateStart + 1;
        }

        return -1;
    }

    private static void ExtractSnippet(
        ReadOnlySpan<byte> haystack,
        int matchOffset,
        int matchLength,
        out int lineNumber,
        out string before,
        out string matchText,
        out string after)
    {
        int line = 1;
        int lineStart = 0;
        for (int i = 0; i < matchOffset; i++)
        {
            if (haystack[i] == (byte)'\n')
            {
                line++;
                lineStart = i + 1;
            }
        }

        int lineEnd = matchOffset + matchLength;
        while (lineEnd < haystack.Length && haystack[lineEnd] is not ((byte)'\n' or (byte)'\r'))
        {
            lineEnd++;
        }

        int beforeStart = Math.Max(lineStart, matchOffset - 32);
        int afterEnd = Math.Min(lineEnd, matchOffset + matchLength + 48);

        lineNumber = line;
        string prefix = beforeStart > lineStart ? "…" : string.Empty;
        string suffix = afterEnd < lineEnd ? "…" : string.Empty;

        before = (prefix + Encoding.UTF8.GetString(haystack[beforeStart..matchOffset])).TrimStart();
        matchText = Encoding.UTF8.GetString(haystack.Slice(matchOffset, matchLength));
        after = Encoding.UTF8.GetString(haystack[(matchOffset + matchLength)..afterEnd]) + suffix;
    }

    private static byte FoldAscii(byte value) =>
        value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;

    private static bool MatchesAsciiCaseInsensitive(ReadOnlySpan<byte> slice, ReadOnlySpan<byte> needleLower)
    {
        for (int i = 0; i < needleLower.Length; i++)
        {
            if (FoldAscii(slice[i]) != needleLower[i])
            {
                return false;
            }
        }

        return true;
    }
}
