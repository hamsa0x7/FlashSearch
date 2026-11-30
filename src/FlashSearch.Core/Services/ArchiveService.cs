using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ICSharpCode.SharpZipLib.Zip;

namespace FlashSearch.Core.Services;

public sealed class ArchiveService
{
    public ArchiveCreationResult CreateZip(
        string archivePath,
        IEnumerable<string> sourcePaths,
        string? password,
        IProgress<ArchiveCreationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int compressionLevel = 6)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentNullException.ThrowIfNull(sourcePaths);
        if (password is { Length: 0 })
        {
            password = null;
        }
        else if (password is not null && password.Length < 12)
        {
            throw new ArgumentException("AES-256 archive passwords must contain at least 12 characters.", nameof(password));
        }

        if (compressionLevel is < 0 or > 9)
        {
            throw new ArgumentOutOfRangeException(nameof(compressionLevel), "ZIP compression level must be between 0 and 9.");
        }

        var fullArchivePath = Path.GetFullPath(archivePath);
        var outputDirectory = Path.GetDirectoryName(fullArchivePath)
            ?? throw new ArgumentException("The archive path must include a parent directory.", nameof(archivePath));
        Directory.CreateDirectory(outputDirectory);
        var partialPath = Path.Combine(outputDirectory, $".fastsearch-{Guid.NewGuid():N}.partial");
        var archivedFiles = 0;
        var skippedReparsePoints = 0;
        void ReportSkipped(int count)
        {
            skippedReparsePoints += count;
            progress?.Report(new ArchiveCreationProgress(archivedFiles, skippedReparsePoints));
        }

        try
        {
            using (var outputFile = new FileStream(partialPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                       64 * 1024, FileOptions.SequentialScan))
            using (var zip = new ZipOutputStream(outputFile))
            {
                zip.IsStreamOwner = false;
                zip.UseZip64 = UseZip64.Dynamic;
                zip.SetLevel(compressionLevel);
                zip.Password = password;

                foreach (var source in EnumerateFiles(sourcePaths, fullArchivePath, partialPath,
                             ReportSkipped, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var input = new FileStream(source.FullPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
                    var entry = new ZipEntry(ZipEntry.CleanName(source.RelativePath.Replace(Path.DirectorySeparatorChar, '/')))
                    {
                        CompressionMethod = CompressionMethod.Deflated,
                        DateTime = File.GetLastWriteTime(source.FullPath),
                        Size = input.Length,
                        AESKeySize = password is null ? 0 : 256
                    };

                    zip.PutNextEntry(entry);
                    CopyToArchive(input, zip, cancellationToken);
                    zip.CloseEntry();
                    archivedFiles++;
                    if (archivedFiles % 16 == 0)
                    {
                        progress?.Report(new ArchiveCreationProgress(archivedFiles, skippedReparsePoints));
                    }
                }

                zip.Finish();
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partialPath, fullArchivePath, overwrite: true);
            return new ArchiveCreationResult(archivedFiles, skippedReparsePoints, password is not null);
        }
        catch (OperationCanceledException)
        {
            try
            {
                File.Delete(partialPath);
            }
            catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                throw new IOException($"Archive creation was canceled and the partial file could not be removed: {partialPath}", cleanupException);
            }

            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or
                                          ArgumentException or InvalidOperationException or NotSupportedException or ZipException)
        {
            try
            {
                File.Delete(partialPath);
            }
            catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                throw new ArchiveCreationException(
                    $"Archive creation failed ({exception.Message}); the incomplete file remains at {partialPath}.",
                    new AggregateException(exception, cleanupException));
            }

            throw new ArchiveCreationException($"Archive creation failed: {exception.Message}", exception);
        }
    }

    private static IEnumerable<FileSource> EnumerateFiles(
        IEnumerable<string> sourcePaths,
        string archivePath,
        string partialPath,
        Action<int> reportSkippedReparsePoint,
        CancellationToken cancellationToken)
    {
        var rootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distinctRoots = sourcePaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (distinctRoots.Length == 0)
        {
            throw new ArgumentException("At least one file or folder is required.", nameof(sourcePaths));
        }

        foreach (var root in distinctRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rootName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(rootName)) rootName = "Drive";
            rootName = MakeUniqueRootName(rootName, rootNames);

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(root);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                reportSkippedReparsePoint(1);
                continue;
            }

            if ((attributes & FileAttributes.Directory) == 0)
            {
                if (!PathsEqual(root, archivePath) && !PathsEqual(root, partialPath))
                {
                    yield return new FileSource(root, rootName);
                }

                continue;
            }

            var cursors = new Stack<DirectoryCursor>();
            try
            {
                try
                {
                    cursors.Push(OpenDirectory(root, rootName));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    continue;
                }
                while (cursors.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var cursor = cursors.Peek();
                    bool hasNext;
                    try
                    {
                        hasNext = cursor.Entries.MoveNext();
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        cursors.Pop().Dispose();
                        continue;
                    }
                    if (!hasNext)
                    {
                        cursors.Pop().Dispose();
                        continue;
                    }

                    var child = cursor.Entries.Current;
                    if (PathsEqual(child, archivePath) || PathsEqual(child, partialPath))
                    {
                        continue;
                    }

                    FileAttributes childAttributes;
                    try
                    {
                        childAttributes = File.GetAttributes(child);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        continue;
                    }
                    if ((childAttributes & FileAttributes.ReparsePoint) != 0)
                    {
                        reportSkippedReparsePoint(1);
                        continue;
                    }

                    var childName = Path.Combine(cursor.RelativePath, Path.GetFileName(child));
                    if ((childAttributes & FileAttributes.Directory) != 0)
                    {
                        try
                        {
                            cursors.Push(OpenDirectory(child, childName));
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        {
                        }
                    }
                    else
                    {
                        yield return new FileSource(child, childName);
                    }
                }
            }
            finally
            {
                while (cursors.Count > 0)
                {
                    cursors.Pop().Dispose();
                }
            }
        }
    }

    private static DirectoryCursor OpenDirectory(string path, string relativePath) =>
        new(relativePath, Directory.EnumerateFileSystemEntries(path).GetEnumerator());

    private static string MakeUniqueRootName(string name, HashSet<string> usedNames)
    {
        if (usedNames.Add(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var index = 2; ; index++)
        {
            var candidate = $"{stem} ({index}){extension}";
            if (usedNames.Add(candidate)) return candidate;
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static void CopyToArchive(Stream input, Stream output, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) return;
            output.Write(buffer, 0, read);
        }
    }

    private sealed record FileSource(string FullPath, string RelativePath);

    private sealed class DirectoryCursor(string relativePath, IEnumerator<string> entries) : IDisposable
    {
        public string RelativePath { get; } = relativePath;
        public IEnumerator<string> Entries { get; } = entries;
        public void Dispose() => Entries.Dispose();
    }
}

public sealed record ArchiveCreationProgress(int FilesAdded, int SkippedReparsePoints);

public sealed record ArchiveCreationResult(int FilesAdded, int SkippedReparsePoints, bool EncryptedWithAes256);

public sealed class ArchiveCreationException(string message, Exception innerException) : IOException(message, innerException);
