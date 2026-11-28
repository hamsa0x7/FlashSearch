using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace FlashSearch.Core.Services;

/// <summary>
/// File action utilities for Checksum Verification and Bulk Rename,
/// with cloud-placeholder safety and non-locking file reads.
/// </summary>
public static class FileActionUtilities
{
    private const FileAttributes CloudDehydratedMask =
        FileAttributes.Offline |
        (FileAttributes)0x00040000 | // FILE_ATTRIBUTE_RECALL_ON_OPEN
        (FileAttributes)0x00400000;  // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

    public static async Task<(byte[] Bytes, bool Truncated)> ReadPreviewBytesAsync(string path, int maximumBytes)
    {
        if (maximumBytes is <= 0 or int.MaxValue) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if ((File.GetAttributes(path) & CloudDehydratedMask) != 0)
            throw new IOException("This cloud-only file needs to be downloaded before it can be previewed.");

        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        int capacity = checked((int)Math.Min(input.Length, maximumBytes) + 1);
        var buffer = new byte[capacity];
        int count = await input.ReadAtLeastAsync(buffer, capacity, false).ConfigureAwait(false);
        bool truncated = count == capacity;
        Array.Resize(ref buffer, Math.Min(count, maximumBytes));
        return (buffer, truncated);
    }

    public static string ComputeChecksum(string filePath, HashAlgorithmName algorithm)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new FileNotFoundException("File not found.", filePath);
        }

        var attrs = File.GetAttributes(filePath);
        if ((attrs & CloudDehydratedMask) != 0)
        {
            throw new IOException($"Skipped cloud-only file '{Path.GetFileName(filePath)}' to avoid hydration.");
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] hash = algorithm.Name switch
        {
            "MD5" => MD5.HashData(stream),
            "SHA1" => SHA1.HashData(stream),
            _ => SHA256.HashData(stream)
        };

        return Convert.ToHexString(hash);
    }

    public static (int RenamedCount, IReadOnlyList<string> Errors) BulkRename(
        IReadOnlyList<string> filePaths,
        string findText,
        string replaceText,
        string prefix = "",
        string suffix = "")
    {
        int renamed = 0;
        var errors = new List<string>();

        foreach (var path in filePaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            try
            {
                var dir = Path.GetDirectoryName(path) ?? string.Empty;
                var stem = Path.GetFileNameWithoutExtension(path);
                var ext = Path.GetExtension(path);

                var updatedStem = string.IsNullOrEmpty(findText)
                    ? stem
                    : stem.Replace(findText, replaceText ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                var targetName = $"{prefix}{updatedStem}{suffix}{ext}";
                if (string.IsNullOrWhiteSpace(targetName) || targetName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    errors.Add($"Invalid target name for '{Path.GetFileName(path)}'.");
                    continue;
                }

                var targetPath = Path.Combine(dir, targetName);
                if (string.Equals(path, targetPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (File.Exists(targetPath))
                {
                    errors.Add($"Target already exists: '{targetName}'.");
                    continue;
                }

                File.Move(path, targetPath);
                renamed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }

        return (renamed, errors);
    }
}
