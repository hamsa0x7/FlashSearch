using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Services;

public enum ContentEncodingMode
{
    Auto = 0,
    Utf8 = 1,
    Utf16Le = 2,
    Utf16Be = 3,
    Ansi = 4
}

public enum QuerySortMode
{
    Relevance = 0,
    Name = 1,
    Size = 2,
    DateModified = 3,
    Path = 4
}

public sealed record ParsedQueryFilters(
    string CleanQuery,
    string? ContentTerm,
    FileCategory Category,
    IReadOnlyList<string> Extensions,
    string? PathContains,
    long? MinSizeBytes,
    long? MaxSizeBytes,
    DateTime? ModifiedAfterUtc,
    ContentEncodingMode ContentEncoding = ContentEncodingMode.Auto,
    IReadOnlyList<char>? DriveLetters = null,
    string? ParentDirTerm = null,
    IReadOnlyList<string>? ExcludedExtensions = null,
    IReadOnlyList<string>? ExcludedTerms = null,
    QuerySortMode SortMode = QuerySortMode.Relevance,
    int? MaxDepth = null,
    bool? EmptyOnly = null,
    Regex? NameRegex = null,
    bool ContentIsRegex = false,
    bool ContentMultiline = false,
    bool RespectGitIgnore = true,
    Regex? WildcardRegex = null,
    System.IO.FileAttributes? RequiredAttributes = null,
    bool DuplicatesOnly = false,
    IReadOnlyList<string>? OrTerms = null)
{
    public bool HasPostFilters =>
        Extensions.Count > 0 ||
        (ExcludedExtensions is { Count: > 0 }) ||
        (ExcludedTerms is { Count: > 0 }) ||
        !string.IsNullOrEmpty(PathContains) ||
        MinSizeBytes.HasValue ||
        MaxSizeBytes.HasValue ||
        ModifiedAfterUtc.HasValue ||
        (DriveLetters is { Count: > 0 }) ||
        !string.IsNullOrEmpty(ParentDirTerm) ||
        MaxDepth.HasValue ||
        EmptyOnly.HasValue ||
        NameRegex is not null ||
        WildcardRegex is not null ||
        RequiredAttributes.HasValue ||
        DuplicatesOnly;

    public bool MatchesItem(SearchResultItem item)
    {
        if (Category != FileCategory.All &&
            Category != FileCategory.Apps &&
            Category != FileCategory.Duplicates &&
            item.Category != Category)
        {
            return false;
        }

        if (Category == FileCategory.Apps && !IsAppExtension(item.Extension))
        {
            return false;
        }

        if (ExcludedExtensions is { Count: > 0 })
        {
            foreach (string ex in ExcludedExtensions)
            {
                if (string.Equals(item.Extension, ex, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        if (ExcludedTerms is { Count: > 0 })
        {
            foreach (string term in ExcludedTerms)
            {
                if (item.Name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }
            }
        }

        if (DriveLetters is { Count: > 0 })
        {
            if (string.IsNullOrEmpty(item.FullPath) || item.FullPath.Length < 2 || item.FullPath[1] != ':')
            {
                return false;
            }

            char driveChar = char.ToUpperInvariant(item.FullPath[0]);
            bool driveMatched = false;
            for (int i = 0; i < DriveLetters.Count; i++)
            {
                if (DriveLetters[i] == driveChar)
                {
                    driveMatched = true;
                    break;
                }
            }
            if (!driveMatched) return false;
        }

        if (!string.IsNullOrEmpty(ParentDirTerm))
        {
            string? dirName = Path.GetDirectoryName(item.FullPath);
            if (string.IsNullOrEmpty(dirName) ||
                dirName.IndexOf(ParentDirTerm, StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }
        }

        if (Extensions.Count > 0)
        {
            if (item.IsDirectory) return false;
            bool extOk = false;
            for (int i = 0; i < Extensions.Count; i++)
            {
                if (item.Extension.Equals(Extensions[i], StringComparison.OrdinalIgnoreCase))
                {
                    extOk = true;
                    break;
                }
            }
            if (!extOk) return false;
        }

        if (!string.IsNullOrEmpty(PathContains) &&
            item.FullPath.IndexOf(PathContains, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        if (MinSizeBytes.HasValue && item.SizeBytes < MinSizeBytes.Value)
        {
            return false;
        }

        if (MaxSizeBytes.HasValue && item.SizeBytes > MaxSizeBytes.Value)
        {
            return false;
        }

        if (ModifiedAfterUtc.HasValue)
        {
            DateTime lastModified = item.LastModified;
            if (lastModified == DateTime.MinValue && !string.IsNullOrEmpty(item.FullPath))
            {
                try
                {
                    if (File.Exists(item.FullPath))
                    {
                        lastModified = File.GetLastWriteTimeUtc(item.FullPath);
                    }
                    else if (Directory.Exists(item.FullPath))
                    {
                        lastModified = Directory.GetLastWriteTimeUtc(item.FullPath);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceInformation($"Modified filter skipped '{item.FullPath}': {ex.Message}");
                }
            }

            if (lastModified == DateTime.MinValue || lastModified.ToUniversalTime() < ModifiedAfterUtc.Value)
            {
                return false;
            }
        }

        if (MaxDepth.HasValue && !string.IsNullOrEmpty(item.FullPath))
        {
            int depth = 0;
            foreach (char ch in item.FullPath)
            {
                if (ch == '\\' || ch == '/') depth++;
            }
            if (depth > MaxDepth.Value)
            {
                return false;
            }
        }

        if (EmptyOnly.HasValue)
        {
            bool isEmpty = item.IsDirectory
                ? (System.IO.Directory.Exists(item.FullPath) && !System.Linq.Enumerable.Any(System.IO.Directory.EnumerateFileSystemEntries(item.FullPath)))
                : item.SizeBytes == 0;
            if (isEmpty != EmptyOnly.Value)
            {
                return false;
            }
        }

        if (NameRegex is not null && !NameRegex.IsMatch(item.Name))
        {
            return false;
        }

        if (WildcardRegex is not null && !WildcardRegex.IsMatch(item.Name))
        {
            return false;
        }

        if (RequiredAttributes.HasValue)
        {
            try
            {
                var attrs = System.IO.File.GetAttributes(item.FullPath);
                if ((attrs & RequiredAttributes.Value) != RequiredAttributes.Value)
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsAppExtension(string ext) =>
        ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".msi", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".msix", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Parses composable search filters (ext:, type:, in:/dir:, size:&gt;/&lt;, modified:, content:)
/// out of a user query while preserving remaining search terms.
/// </summary>
public static class QueryFilterParser
{
    public static ParsedQueryFilters Parse(string rawQuery, FileCategory baseCategory = FileCategory.All)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return new ParsedQueryFilters(string.Empty, null, baseCategory, [], null, null, null, null);
        }

        var terms = new List<string>();
        var contentTerms = new List<string>();
        var extensions = new List<string>();
        List<string>? excludedExtensions = null;
        List<string>? excludedTerms = null;
        List<char>? driveLetters = null;
        string? parentDirTerm = null;
        FileCategory category = baseCategory;
        string? pathContains = null;
        long? minSize = null;
        long? maxSize = null;
        DateTime? modifiedAfter = null;
        ContentEncodingMode contentEncoding = ContentEncodingMode.Auto;
        QuerySortMode sortMode = QuerySortMode.Relevance;
        int? maxDepth = null;
        bool? emptyOnly = null;
        Regex? nameRegex = null;
        bool contentIsRegex = false;
        bool contentMultiline = false;
        bool respectGitIgnore = true;
        Regex? wildcardRegex = null;
        System.IO.FileAttributes? requiredAttributes = null;
        bool duplicatesOnly = baseCategory == FileCategory.Duplicates;
        List<string>? orTerms = null;
        bool expectOrRightOperand = false;

        var parts = rawQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (part.Length > 1 && (part[0] == '-' || part[0] == '!'))
            {
                string neg = part[1..];
                if (neg.StartsWith("ext:", StringComparison.OrdinalIgnoreCase) && neg.Length > 4)
                {
                    excludedExtensions ??= [];
                    foreach (string rawExt in neg[4..].Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        excludedExtensions.Add(rawExt.StartsWith('.') ? rawExt : "." + rawExt);
                    }
                    continue;
                }
                if (!neg.Contains(':'))
                {
                    excludedTerms ??= [];
                    excludedTerms.Add(neg);
                    continue;
                }
            }

            int colon = part.IndexOf(':');
            if (colon > 0 && colon < part.Length - 1)
            {
                string key = part[..colon].ToLowerInvariant();
                string val = part[(colon + 1)..];

                switch (key)
                {
                    case "ext":
                        foreach (string rawExt in val.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            string ext = rawExt.StartsWith('.') ? rawExt : "." + rawExt;
                            extensions.Add(ext);
                        }
                        continue;

                    case "type":
                        category = val.ToLowerInvariant() switch
                        {
                            "doc" or "docs" or "document" or "documents" => FileCategory.Documents,
                            "img" or "image" or "images" => FileCategory.Images,
                            "code" or "src" => FileCategory.Code,
                            "zip" or "archive" or "archives" => FileCategory.Archives,
                            "dir" or "folder" or "folders" => FileCategory.Folders,
                            "cloud" => FileCategory.Cloud,
                            "app" or "apps" or "exe" => FileCategory.Apps,
                            "dup" or "dupe" or "dupes" or "duplicate" or "duplicates" => FileCategory.Duplicates,
                            _ => category
                        };
                        continue;

                    case "in":
                    case "dir":
                    case "path":
                        pathContains = Environment.ExpandEnvironmentVariables(val.Trim('"'));
                        continue;

                    case "size":
                        TryParseSizeFilter(val, ref minSize, ref maxSize);
                        continue;

                    case "modified":
                    case "dm":
                        modifiedAfter = TryParseModifiedFilter(val);
                        continue;

                    case "sort":
                        sortMode = val.ToLowerInvariant() switch
                        {
                            "name" => QuerySortMode.Name,
                            "size" => QuerySortMode.Size,
                            "date" or "modified" or "dm" => QuerySortMode.DateModified,
                            "path" => QuerySortMode.Path,
                            _ => QuerySortMode.Relevance
                        };
                        continue;

                    case "depth":
                    case "parents":
                        string depthStr = val.TrimStart('<', '=');
                        if (int.TryParse(depthStr, out int parsedDepth) && parsedDepth >= 0)
                        {
                            maxDepth = parsedDepth;
                        }
                        continue;

                    case "empty":
                        emptyOnly = val.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                                    val.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                                    val == "1";
                        continue;

                    case "content":
                        contentEncoding = ContentEncodingMode.Auto;
                        contentTerms.Add(val);
                        continue;

                    case "utf8content":
                        contentEncoding = ContentEncodingMode.Utf8;
                        contentTerms.Add(val);
                        continue;

                    case "utf16content":
                        contentEncoding = ContentEncodingMode.Utf16Le;
                        contentTerms.Add(val);
                        continue;

                    case "utf16becontent":
                        contentEncoding = ContentEncodingMode.Utf16Be;
                        contentTerms.Add(val);
                        continue;

                    case "ansicontent":
                        contentEncoding = ContentEncodingMode.Ansi;
                        contentTerms.Add(val);
                        continue;

                    case "contentregex":
                        contentIsRegex = true;
                        contentTerms.Add(val);
                        continue;

                    case "regex":
                        try
                        {
                            nameRegex = new Regex(val, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
                        }
                        catch (ArgumentException)
                        {
                            // Invalid regex falls back to literal term
                            terms.Add(part);
                        }
                        continue;

                    case "multiline":
                        contentMultiline = val.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                                           val.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                                           val == "1";
                        continue;

                    case "noignore":
                        respectGitIgnore = !(val.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                                             val.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                                             val == "1");
                        continue;

                    case "attrib":
                    case "attr":
                        requiredAttributes = ParseAttributes(val);
                        continue;

                    case "dupe":
                    case "dup":
                        duplicatesOnly = val.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                                         val.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                                         val == "1";
                        if (duplicatesOnly) category = FileCategory.Duplicates;
                        continue;

                    default:
                        if (TryParseDrivePrefix(key, out var parsedDrives))
                        {
                            driveLetters ??= new List<char>();
                            foreach (char d in parsedDrives)
                            {
                                if (!driveLetters.Contains(d)) driveLetters.Add(d);
                            }
                            if (!string.IsNullOrEmpty(val))
                            {
                                AddTermOrParentSplit(val, terms, ref parentDirTerm);
                            }
                            continue;
                        }
                        break;
                }
            }

            if (contentTerms.Count > 0)
            {
                contentTerms.Add(part);
            }
            else if (part is "|" or "OR")
            {
                // Boolean OR operator between adjacent terms
                if (terms.Count > 0)
                {
                    orTerms ??= [];
                    orTerms.Add(terms[^1]);
                    terms.RemoveAt(terms.Count - 1);
                    expectOrRightOperand = true;
                }
                else if (orTerms is { Count: > 0 })
                {
                    expectOrRightOperand = true;
                }
            }
            else if (part.IndexOfAny(['*', '?']) >= 0)
            {
                wildcardRegex = WildcardToRegex(part);
                string longestLiteral = ExtractLongestLiteralSegment(part);
                if (!string.IsNullOrEmpty(longestLiteral))
                {
                    if (expectOrRightOperand)
                    {
                        orTerms ??= [];
                        orTerms.Add(longestLiteral);
                        expectOrRightOperand = false;
                    }
                    else
                    {
                        terms.Add(longestLiteral);
                    }
                }
            }
            else
            {
                int prevCount = terms.Count;
                AddTermOrParentSplit(part, terms, ref parentDirTerm);
                if (expectOrRightOperand && terms.Count > prevCount)
                {
                    orTerms ??= [];
                    orTerms.Add(terms[^1]);
                    terms.RemoveAt(terms.Count - 1);
                    expectOrRightOperand = false;
                }
            }
        }

        if (orTerms is { Count: 1 })
        {
            // Dangling OR operator without a right-hand term: treat the single operand as a normal term.
            terms.Add(orTerms[0]);
            orTerms = null;
        }

        string cleanQuery = string.Join(' ', terms);
        string? contentTerm = contentTerms.Count > 0 ? string.Join(' ', contentTerms) : null;
        return new ParsedQueryFilters(
            cleanQuery,
            contentTerm,
            category,
            extensions,
            pathContains,
            minSize,
            maxSize,
            modifiedAfter,
            contentEncoding,
            driveLetters,
            parentDirTerm,
            excludedExtensions,
            excludedTerms,
            sortMode,
            maxDepth,
            emptyOnly,
            nameRegex,
            contentIsRegex,
            contentMultiline,
            respectGitIgnore,
            wildcardRegex,
            requiredAttributes,
            duplicatesOnly,
            orTerms);
    }

    private static System.IO.FileAttributes ParseAttributes(string val)
    {
        System.IO.FileAttributes attrs = 0;
        foreach (char c in val.ToLowerInvariant())
        {
            attrs |= c switch
            {
                'h' => System.IO.FileAttributes.Hidden,
                's' => System.IO.FileAttributes.System,
                'r' => System.IO.FileAttributes.ReadOnly,
                'a' => System.IO.FileAttributes.Archive,
                _ => 0
            };
        }
        return attrs;
    }

    private static Regex WildcardToRegex(string wildcard)
    {
        var sb = new System.Text.StringBuilder(wildcard.Length * 2 + 4);
        sb.Append('^');
        foreach (char c in wildcard)
        {
            sb.Append(c switch
            {
                '*' => ".*",
                '?' => ".",
                _ => Regex.Escape(c.ToString())
            });
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    }

    private static string ExtractLongestLiteralSegment(string wildcard)
    {
        string best = string.Empty;
        int start = 0;
        for (int i = 0; i <= wildcard.Length; i++)
        {
            if (i == wildcard.Length || wildcard[i] is '*' or '?')
            {
                if (i - start > best.Length)
                {
                    best = wildcard[start..i];
                }
                start = i + 1;
            }
        }
        return best;
    }

    private static void AddTermOrParentSplit(string token, List<string> terms, ref string? parentDirTerm)
    {
        int slashIdx = token.LastIndexOf('\\');
        if (slashIdx > 0 && slashIdx < token.Length - 1 && !token.Contains(':'))
        {
            parentDirTerm = token[..slashIdx];
            terms.Add(token[(slashIdx + 1)..]);
        }
        else
        {
            terms.Add(token);
        }
    }

    private static bool TryParseDrivePrefix(string key, out List<char> drives)
    {
        drives = [];
        var segments = key.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        foreach (string seg in segments)
        {
            if (seg.Length != 1 || seg[0] is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z')))
            {
                return false;
            }
            drives.Add(char.ToUpperInvariant(seg[0]));
        }
        return true;
    }

    private static void TryParseSizeFilter(string val, ref long? minSize, ref long? maxSize)
    {
        int rangeIdx = val.IndexOf("..", StringComparison.Ordinal);
        if (rangeIdx >= 0)
        {
            string left = val[..rangeIdx].Trim();
            string right = val[(rangeIdx + 2)..].Trim();
            if (left.Length > 0 && TryParseSizeBytes(left, out long minBytes)) minSize = minBytes;
            if (right.Length > 0 && TryParseSizeBytes(right, out long maxBytes)) maxSize = maxBytes;
            return;
        }

        bool isGt = val.StartsWith('>');
        bool isLt = val.StartsWith('<');
        if (!isGt && !isLt) return;

        if (TryParseSizeBytes(val[1..], out long bytes))
        {
            if (isGt) minSize = bytes;
            else maxSize = bytes;
        }
    }

    private static bool TryParseSizeBytes(string raw, out long bytes)
    {
        bytes = 0;
        string numPart = raw.Trim().ToLowerInvariant();
        long multiplier = 1;
        if (numPart.EndsWith("gb")) { multiplier = 1024L * 1024 * 1024; numPart = numPart[..^2]; }
        else if (numPart.EndsWith("mb")) { multiplier = 1024L * 1024; numPart = numPart[..^2]; }
        else if (numPart.EndsWith("kb")) { multiplier = 1024L; numPart = numPart[..^2]; }
        else if (numPart.EndsWith('b')) { numPart = numPart[..^1]; }

        if (double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && number >= 0)
        {
            bytes = (long)(number * multiplier);
            return true;
        }
        return false;
    }

    private static DateTime? TryParseModifiedFilter(string val)
    {
        string lower = val.Trim().ToLowerInvariant();
        DateTime now = DateTime.UtcNow;
        if (lower == "today") return now.Date;
        if (lower == "yesterday") return now.Date.AddDays(-1);
        if (lower == "week") return now.AddDays(-7);
        if (lower == "month") return now.AddDays(-30);
        if (lower.EndsWith('d') && int.TryParse(lower[..^1], out int days) && days > 0)
            return now.AddDays(-days);
        if (lower.EndsWith('h') && int.TryParse(lower[..^1], out int hours) && hours > 0)
            return now.AddHours(-hours);
        return null;
    }
}
