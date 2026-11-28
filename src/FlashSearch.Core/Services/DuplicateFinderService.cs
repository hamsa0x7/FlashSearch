using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FlashSearch.Core.Services;

public sealed record DuplicateGroup(
    long FileSizeBytes,
    long ReclaimableBytes,
    IReadOnlyList<string> FilePaths);

/// <summary>
/// 3-stage byte-verified duplicate file finder ported from omni-search (scanner.cpp):
/// 1) Exact size bucketing
/// 2) 64 KB head + tail FNV-1a quick signature
/// 3) Full-file 1 MB FNV-1a + byte-for-byte verification
/// </summary>
public static class DuplicateFinderService
{
    private const int QuickChunkSize = 64 * 1024;
    private const int FullChunkSize = 1024 * 1024;
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    public static Task<IReadOnlyList<DuplicateGroup>> FindDuplicatesAsync(
        IEnumerable<string> candidatePaths,
        long minFileSizeBytes = 1,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => FindDuplicatesCore(candidatePaths, minFileSizeBytes, cancellationToken), cancellationToken);
    }

    private static IReadOnlyList<DuplicateGroup> FindDuplicatesCore(
        IEnumerable<string> candidatePaths,
        long minFileSizeBytes,
        CancellationToken cancellationToken)
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sizeBuckets = new Dictionary<long, List<string>>();
        foreach (string path in candidatePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) continue;

            try
            {
                string fullPath = Path.GetFullPath(path);
                if (!seenPaths.Add(fullPath)) continue;

                var info = new FileInfo(fullPath);
                if (!info.Exists || info.Length < minFileSizeBytes) continue;
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                if (!sizeBuckets.TryGetValue(info.Length, out var bucket))
                {
                    bucket = [];
                    sizeBuckets[info.Length] = bucket;
                }
                bucket.Add(fullPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                System.Diagnostics.Trace.TraceInformation($"Duplicate scan skipped '{path}': {ex.Message}");
            }
        }

        var groups = new List<DuplicateGroup>();
        int workers = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = workers
        };

        foreach (var (size, paths) in sizeBuckets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (paths.Count < 2) continue;

            // Stage 1: Quick signature (size + first 64 KB + last 64 KB)
            var quickBuckets = new ConcurrentDictionary<ulong, ConcurrentBag<string>>();
            Parallel.ForEach(paths, parallelOptions, path =>
            {
                if (TryComputeQuickSignature64(path, size, out ulong sig))
                {
                    quickBuckets.GetOrAdd(sig, _ => []).Add(path);
                }
            });

            foreach (var quickGroup in quickBuckets.Values)
            {
                if (quickGroup.Count < 2) continue;

                // Stage 2: Full-file FNV-1a 64-bit hash
                var fullBuckets = new ConcurrentDictionary<ulong, ConcurrentBag<string>>();
                Parallel.ForEach(quickGroup, parallelOptions, path =>
                {
                    if (TryComputeFullFnv1a64(path, cancellationToken, out ulong fullHash))
                    {
                        fullBuckets.GetOrAdd(fullHash, _ => []).Add(path);
                    }
                });

                // Stage 3: Byte-for-byte verification to eliminate hash collisions
                foreach (var hashGroup in fullBuckets.Values)
                {
                    var items = hashGroup.ToArray();
                    if (items.Length < 2) continue;

                    var visited = new bool[items.Length];
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (visited[i]) continue;
                        visited[i] = true;

                        var verified = new List<string> { items[i] };
                        for (int j = i + 1; j < items.Length; j++)
                        {
                            if (visited[j]) continue;
                            cancellationToken.ThrowIfCancellationRequested();
                            if (AreFilesByteEqual(items[i], items[j], size, cancellationToken))
                            {
                                visited[j] = true;
                                verified.Add(items[j]);
                            }
                        }

                        if (verified.Count >= 2)
                        {
                            verified.Sort(StringComparer.OrdinalIgnoreCase);
                            long reclaimable = (long)(verified.Count - 1) * size;
                            groups.Add(new DuplicateGroup(size, reclaimable, verified));
                        }
                    }
                }
            }
        }

        groups.Sort(static (a, b) => b.ReclaimableBytes.CompareTo(a.ReclaimableBytes));
        return groups;
    }

    private static bool TryComputeQuickSignature64(string path, long size, out ulong hash)
    {
        hash = FnvOffsetBasis;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> sizeBytes = stackalloc byte[sizeof(long)];
            BitConverter.TryWriteBytes(sizeBytes, size);
            hash = HashBytes(hash, sizeBytes);

            byte[] buffer = new byte[QuickChunkSize];
            int headRead = fs.Read(buffer, 0, QuickChunkSize);
            if (headRead > 0)
            {
                hash = HashBytes(hash, buffer.AsSpan(0, headRead));
            }

            if (size > QuickChunkSize)
            {
                long tailOffset = Math.Max(QuickChunkSize, size - QuickChunkSize);
                fs.Seek(tailOffset, SeekOrigin.Begin);
                int tailRead = fs.Read(buffer, 0, QuickChunkSize);
                if (tailRead > 0)
                {
                    hash = HashBytes(hash, buffer.AsSpan(0, tailRead));
                }
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool TryComputeFullFnv1a64(string path, CancellationToken cancellationToken, out ulong hash)
    {
        hash = FnvOffsetBasis;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] buffer = new byte[FullChunkSize];
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash = HashBytes(hash, buffer.AsSpan(0, read));
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool AreFilesByteEqual(string pathA, string pathB, long expectedSize, CancellationToken cancellationToken)
    {
        try
        {
            using var fsA = new FileStream(pathA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var fsB = new FileStream(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fsA.Length != expectedSize || fsB.Length != expectedSize) return false;

            byte[] bufA = new byte[FullChunkSize];
            byte[] bufB = new byte[FullChunkSize];
            long totalRead = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int readA = fsA.Read(bufA, 0, bufA.Length);
                int readB = fsB.Read(bufB, 0, bufB.Length);
                if (readA != readB) return false;
                if (readA == 0) return totalRead == expectedSize;
                if (!bufA.AsSpan(0, readA).SequenceEqual(bufB.AsSpan(0, readB))) return false;
                totalRead += readA;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static ulong HashBytes(ulong seed, ReadOnlySpan<byte> data)
    {
        ulong h = seed;
        for (int i = 0; i < data.Length; i++)
        {
            h ^= data[i];
            h *= FnvPrime;
        }
        return h;
    }
}
