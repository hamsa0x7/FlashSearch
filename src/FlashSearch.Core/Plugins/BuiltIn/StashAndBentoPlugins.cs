using System.Security.Cryptography;
using System.Text;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace FlashSearch.Core.Plugins.BuiltIn;

public sealed class BatchFlattenStashPlugin : IStashActionPlugin
{
    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.stash.flatten",
        Name: "Batch Flatten / Collect",
        Version: "1.0.0",
        Description: "Copies all stashed files from nested folders into a single destination directory.",
        Category: PluginCategory.StashHandler);

    public string ActionLabel => "Flatten to folder";

    public Task<PluginActionResult> ExecuteAsync(
        IReadOnlyList<string> filePaths,
        string? destinationPath = null,
        CancellationToken cancellationToken = default)
    {
        if (filePaths.Count == 0)
        {
            return Task.FromResult(new PluginActionResult(false, "No files in Stash Tray."));
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return Task.FromResult(new PluginActionResult(false, "Destination folder is required."));
        }

        Directory.CreateDirectory(destinationPath);
        var outputs = new List<string>();
        foreach (var source in filePaths.Where(File.Exists))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ResolveUniquePath(destinationPath, Path.GetFileName(source));
            File.Copy(source, target, overwrite: false);
            outputs.Add(target);
        }

        return Task.FromResult(new PluginActionResult(
            outputs.Count > 0,
            $"Collected {outputs.Count} file{(outputs.Count == 1 ? string.Empty : "s")} into '{destinationPath}'.",
            outputs));
    }

    private static string ResolveUniquePath(string folder, string fileName)
    {
        var candidate = Path.Combine(folder, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var index = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(folder, $"{stem} ({index++}){ext}");
        }
        return candidate;
    }
}

public sealed class CopyPathsStashPlugin : IStashActionPlugin
{
    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.stash.copy-paths",
        Name: "Copy Markdown Links",
        Version: "1.0.0",
        Description: "Formats stashed file paths as Markdown links for notes, docs, or chat.",
        Category: PluginCategory.StashHandler);

    public string ActionLabel => "Copy Markdown links";

    public Task<PluginActionResult> ExecuteAsync(
        IReadOnlyList<string> filePaths,
        string? destinationPath = null,
        CancellationToken cancellationToken = default)
    {
        if (filePaths.Count == 0)
        {
            return Task.FromResult(new PluginActionResult(false, "No files in Stash Tray."));
        }

        var sb = new StringBuilder();
        foreach (var path in filePaths)
        {
            var name = Path.GetFileName(path);
            var normalized = path.Replace('\\', '/');
            sb.AppendLine($"- [{name}](file:///{normalized})");
        }

        return Task.FromResult(new PluginActionResult(
            true,
            $"Formatted {filePaths.Count} Markdown link{(filePaths.Count == 1 ? string.Empty : "s")}.",
            ClipboardText: sb.ToString().TrimEnd()));
    }
}

public sealed class FileHashBentoPlugin : IBentoActionPlugin
{
    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.bento.hash",
        Name: "File Checksum (SHA-256)",
        Version: "1.0.0",
        Description: "Computes SHA-256 checksums for dropped or stashed files with cloud-placeholder safety.",
        Category: PluginCategory.BentoAction);

    public string ActionLabel => "Compute SHA-256";

    public Task<PluginActionResult> ExecuteAsync(
        IReadOnlyList<string> filePaths,
        string? destinationPath = null,
        CancellationToken cancellationToken = default)
    {
        if (filePaths.Count == 0)
        {
            return Task.FromResult(new PluginActionResult(false, "No files selected."));
        }

        var sb = new StringBuilder();
        var count = 0;
        foreach (var path in filePaths.Where(File.Exists))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = FileActionUtilities.ComputeChecksum(path, HashAlgorithmName.SHA256);
            sb.AppendLine($"{Path.GetFileName(path)}: {hash}");
            count++;
        }

        return Task.FromResult(new PluginActionResult(
            count > 0,
            count > 0 ? $"Computed SHA-256 for {count} file(s)." : "No local files found.",
            ClipboardText: sb.ToString().TrimEnd()));
    }
}

public sealed class UnarchiveBentoPlugin : IBentoActionPlugin
{
    private static readonly string[] SupportedExtensions =
    [
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".xz", ".bz2"
    ];

    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.bento.unarchive",
        Name: "Unarchive (ZIP, 7z, RAR, TAR)",
        Version: "1.1.0",
        Description: "Extracts .zip, .7z, .rar, .tar, .gz, and .xz archives safely into a sibling folder with ZipSlip path protection.",
        Category: PluginCategory.BentoAction);

    public string ActionLabel => "Extract archive";

    public static bool IsSupportedArchive(string path) =>
        SupportedExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    public Task<PluginActionResult> ExecuteAsync(
        IReadOnlyList<string> filePaths,
        string? destinationPath = null,
        CancellationToken cancellationToken = default)
    {
        var archives = filePaths.Where(p => File.Exists(p) && IsSupportedArchive(p)).ToArray();
        if (archives.Length == 0)
        {
            return Task.FromResult(new PluginActionResult(false, "No supported archives (.zip, .7z, .rar, .tar, .gz, .xz) selected."));
        }

        var extractedRoots = new List<string>();
        foreach (var archivePath in archives)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetDir = string.IsNullOrWhiteSpace(destinationPath)
                ? Path.Combine(Path.GetDirectoryName(archivePath) ?? string.Empty, Path.GetFileNameWithoutExtension(archivePath))
                : destinationPath;
            var fullTargetDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir));
            Directory.CreateDirectory(fullTargetDir);

            using var archive = ArchiveFactory.Open(archivePath);
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.IsDirectory || string.IsNullOrEmpty(entry.Key)) continue;

                var destFile = Path.GetFullPath(Path.Combine(fullTargetDir, entry.Key));
                if (!destFile.StartsWith(fullTargetDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(destFile, fullTargetDir, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Blocked unsafe archive entry path '{entry.Key}'.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
                entry.WriteToFile(destFile, new ExtractionOptions
                {
                    ExtractFullPath = false,
                    Overwrite = true
                });
            }

            extractedRoots.Add(fullTargetDir);
        }

        return Task.FromResult(new PluginActionResult(
            true,
            $"Extracted {extractedRoots.Count} archive(s).",
            extractedRoots));
    }
}

public sealed class DuplicateFinderBentoPlugin : IBentoActionPlugin
{
    public PluginDescriptor Descriptor { get; } = new(
        Id: "builtin.bento.duplicates",
        Name: "Duplicate File Finder",
        Version: "1.0.0",
        Description: "Finds byte-identical duplicate files using 3-stage FNV-1a + byte verification and reports reclaimable space.",
        Category: PluginCategory.BentoAction);

    public string ActionLabel => "Find duplicates";

    public async Task<PluginActionResult> ExecuteAsync(
        IReadOnlyList<string> filePaths,
        string? destinationPath = null,
        CancellationToken cancellationToken = default)
    {
        var expanded = await Task.Run(() =>
        {
            var list = new List<string>();
            var enumOpts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (string path in filePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Directory.Exists(path))
                {
                    try
                    {
                        list.AddRange(Directory.EnumerateFiles(path, "*", enumOpts));
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                else if (File.Exists(path))
                {
                    list.Add(path);
                }
            }
            return list;
        }, cancellationToken).ConfigureAwait(false);

        if (expanded.Count < 2)
        {
            return new PluginActionResult(false, "Select at least two files or a folder to scan for duplicates.");
        }

        var groups = await DuplicateFinderService.FindDuplicatesAsync(expanded, minFileSizeBytes: 1, cancellationToken)
            .ConfigureAwait(false);

        if (groups.Count == 0)
        {
            return new PluginActionResult(true, "No duplicate files found.");
        }

        long totalReclaimable = groups.Sum(g => g.ReclaimableBytes);
        var duplicatePaths = groups.SelectMany(g => g.FilePaths).ToArray();
        return new PluginActionResult(
            true,
            $"Found {groups.Count} duplicate group{(groups.Count == 1 ? string.Empty : "s")} ({SearchResultItem.FormatFileSize(totalReclaimable)} reclaimable).",
            duplicatePaths);
    }
}
