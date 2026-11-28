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

    public static unsafe bool TryFindFirstMatchWithSnippet(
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
        return TryFindFirstMatchWithSnippet(
            fullPath,
            needleLower,
            maxFileBytes,
            firstByteTargets,
            ContentEncodingMode.Auto,
            out lineNumber,
            out before,
            out matchText,
            out after,
            extractSnippet);
    }

    public static unsafe bool TryFindFirstMatchWithSnippet(
        string fullPath,
        ReadOnlySpan<byte> needleLower,
        long maxFileBytes,
        SearchValues<byte>? firstByteTargets,
        ContentEncodingMode encodingMode,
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

        if (needleLower.Length == 0 || (encodingMode == ContentEncodingMode.Utf8 && needleLower.Length > length))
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
                return TryMatchSpanWithEncoding(
                    slice, needleLower, firstByteTargets, encodingMode,
                    extractSnippet, out lineNumber, out before, out matchText, out after);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        if (length > 16 * 1024 * 1024)
        {
            return TryMatchStreamChunked(
                stream, needleLower, firstByteTargets, encodingMode,
                extractSnippet, out lineNumber, out before, out matchText, out after);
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
            return TryMatchSpanWithEncoding(
                haystack, needleLower, firstByteTargets, encodingMode,
                extractSnippet, out lineNumber, out before, out matchText, out after);
        }
        finally
        {
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static bool TryMatchStreamChunked(
        FileStream stream,
        ReadOnlySpan<byte> needleLower,
        SearchValues<byte>? firstByteTargets,
        ContentEncodingMode requestedMode,
        bool extractSnippet,
        out int lineNumber,
        out string before,
        out string matchText,
        out string after)
    {
        lineNumber = 0;
        before = string.Empty;
        matchText = string.Empty;
        after = string.Empty;

        const int chunkSize = 1024 * 1024;
        int overlap = Math.Max(0, needleLower.Length - 1);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize + overlap);
        try
        {
            int carry = 0;
            bool firstChunk = true;
            while (true)
            {
                int read = stream.Read(buffer, carry, chunkSize);
                if (read == 0) break;

                var slice = buffer.AsSpan(0, carry + read);
                if (firstChunk && requestedMode == ContentEncodingMode.Auto)
                {
                    _ = DetectEncoding(slice[..Math.Min(4096, slice.Length)], out bool isBinary);
                    if (isBinary) return false;
                    firstChunk = false;
                }

                int matchOffset = FindFirstMatchOffset(slice, needleLower, firstByteTargets);
                if (matchOffset >= 0)
                {
                    if (extractSnippet)
                    {
                        ExtractSnippet(slice, matchOffset, needleLower.Length, out lineNumber, out before, out matchText, out after);
                    }
                    return true;
                }

                if (read < chunkSize) break;
                carry = Math.Min(overlap, slice.Length);
                if (carry > 0)
                {
                    slice[^carry..].CopyTo(buffer.AsSpan(0, carry));
                }
            }

            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static bool TryMatchSpanWithEncoding(
        ReadOnlySpan<byte> haystack,
        ReadOnlySpan<byte> needleLower,
        SearchValues<byte>? firstByteTargets,
        ContentEncodingMode requestedMode,
        bool extractSnippet,
        out int lineNumber,
        out string before,
        out string matchText,
        out string after)
    {
        lineNumber = 0;
        before = string.Empty;
        matchText = string.Empty;
        after = string.Empty;

        ContentEncodingMode effectiveMode = requestedMode;
        if (effectiveMode == ContentEncodingMode.Auto)
        {
            var probe = haystack[..Math.Min(4096, haystack.Length)];
            effectiveMode = DetectEncoding(probe, out bool isBinary);
            if (isBinary)
            {
                return false;
            }
        }

        if (effectiveMode == ContentEncodingMode.Utf8)
        {
            int matchOffset = FindFirstMatchOffset(haystack, needleLower, firstByteTargets);
            if (matchOffset < 0) return false;
            if (extractSnippet)
            {
                ExtractSnippet(haystack, matchOffset, needleLower.Length, out lineNumber, out before, out matchText, out after);
            }
            return true;
        }

        Encoding enc = effectiveMode switch
        {
            ContentEncodingMode.Utf16Le => Encoding.Unicode,
            ContentEncodingMode.Utf16Be => Encoding.BigEndianUnicode,
            ContentEncodingMode.Ansi => GetAnsiEncoding(),
            _ => Encoding.UTF8
        };

        ReadOnlySpan<byte> payload = haystack;
        if (effectiveMode == ContentEncodingMode.Utf16Le && payload.Length >= 2 && payload[0] == 0xFF && payload[1] == 0xFE)
        {
            payload = payload[2..];
        }
        else if (effectiveMode == ContentEncodingMode.Utf16Be && payload.Length >= 2 && payload[0] == 0xFE && payload[1] == 0xFF)
        {
            payload = payload[2..];
        }

        string decoded = enc.GetString(payload);
        string needleStr = Encoding.UTF8.GetString(needleLower);
        int idx = decoded.IndexOf(needleStr, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;

        if (extractSnippet)
        {
            ExtractSnippetFromString(decoded, idx, needleStr.Length, out lineNumber, out before, out matchText, out after);
        }
        return true;
    }

    private static Encoding GetAnsiEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        int codePage = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        return codePage > 0 ? Encoding.GetEncoding(codePage) : Encoding.Default;
    }

    /// <summary>
    /// Probes initial bytes for BOMs and even/odd null-byte ratios (ported from omni-search DetectAutoContentMode)
    /// to distinguish UTF-8, UTF-16LE, UTF-16BE, and binary files without relying on BOMs alone.
    /// </summary>
    public static ContentEncodingMode DetectEncoding(ReadOnlySpan<byte> bytes, out bool isBinary)
    {
        isBinary = false;
        if (bytes.IsEmpty)
        {
            return ContentEncodingMode.Utf8;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return ContentEncodingMode.Utf8;
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return ContentEncodingMode.Utf16Le;
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return ContentEncodingMode.Utf16Be;
        }

        int evenNulls = 0;
        int oddNulls = 0;
        int suspiciousControls = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte value = bytes[i];
            if (value == 0)
            {
                if ((i & 1) == 0) evenNulls++;
                else oddNulls++;
                continue;
            }

            if (value < 0x09 || (value > 0x0D && value < 0x20))
            {
                suspiciousControls++;
            }
        }

        if (oddNulls >= Math.Max(4, bytes.Length / 8) && evenNulls * 4 <= oddNulls)
        {
            return ContentEncodingMode.Utf16Le;
        }
        if (evenNulls >= Math.Max(4, bytes.Length / 8) && oddNulls * 4 <= evenNulls)
        {
            return ContentEncodingMode.Utf16Be;
        }
        if (evenNulls + oddNulls >= Math.Max(8, bytes.Length / 10))
        {
            isBinary = true;
            return ContentEncodingMode.Utf8;
        }
        if (suspiciousControls * 5 > bytes.Length)
        {
            isBinary = true;
            return ContentEncodingMode.Utf8;
        }

        return ContentEncodingMode.Utf8;
    }

    private static void ExtractSnippetFromString(
        string text,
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
            if (text[i] == '\n')
            {
                line++;
                lineStart = i + 1;
            }
        }

        int lineEnd = matchOffset + matchLength;
        while (lineEnd < text.Length && text[lineEnd] is not ('\n' or '\r'))
        {
            lineEnd++;
        }

        int beforeStart = Math.Max(lineStart, matchOffset - 32);
        int afterEnd = Math.Min(lineEnd, matchOffset + matchLength + 48);

        lineNumber = line;
        string prefix = beforeStart > lineStart ? "…" : string.Empty;
        string suffix = afterEnd < lineEnd ? "…" : string.Empty;

        before = (prefix + text[beforeStart..matchOffset]).TrimStart();
        matchText = text.Substring(matchOffset, matchLength);
        after = text[(matchOffset + matchLength)..afterEnd] + suffix;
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
        var prefixSpan = haystack[..matchOffset];
        int line = 1 + prefixSpan.Count((byte)'\n');
        int lastNewline = prefixSpan.LastIndexOf((byte)'\n');
        int lineStart = lastNewline >= 0 ? lastNewline + 1 : 0;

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
