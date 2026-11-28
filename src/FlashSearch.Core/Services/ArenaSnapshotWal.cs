using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using FlashSearch.Core.Models;

namespace FlashSearch.Core.Services;

/// <summary>
/// Crash-safe append-only Write-Ahead Log (WAL) for incremental SearchArena updates
/// between full memory-mapped snapshot writes.
/// </summary>
public sealed class ArenaWriteAheadLog : IDisposable
{
    private const uint WalMagic = 0x4C575346; // "FSWL"
    private const byte OpAdd = 1;
    private const byte OpRemove = 2;

    private readonly string _walPath;
    private readonly object _lock = new();
    private FileStream? _stream;
    private bool _disposed;

    public string WalPath => _walPath;

    public ArenaWriteAheadLog(string snapshotPath)
    {
        _walPath = snapshotPath + ".wal";
    }

    public void AppendAdd(
        uint parentId,
        ReadOnlySpan<byte> nameUtf8,
        ushort flags,
        uint sizeCompact)
    {
        lock (_lock)
        {
            if (_disposed) return;
            EnsureOpen();
            if (_stream is null) return;

            // Payload: [op:1][parentId:4][flags:2][sizeCompact:4][nameLen:4][nameBytes:N]
            int payloadLen = 1 + 4 + 2 + 4 + 4 + nameUtf8.Length;
            byte[] buf = new byte[4 + payloadLen + 4];
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), payloadLen);
            buf[4] = OpAdd;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(5, 4), parentId);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(9, 2), flags);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(11, 4), sizeCompact);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(15, 4), nameUtf8.Length);
            nameUtf8.CopyTo(buf.AsSpan(19));

            uint crc = ComputeChecksum(buf.AsSpan(4, payloadLen));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4 + payloadLen, 4), crc);

            _stream.Write(buf, 0, buf.Length);
            // Flushes to the OS page cache (not fsync) for low-latency indexing.
            _stream.Flush(flushToDisk: false);
        }
    }

    public void AppendRemove(uint recordId)
    {
        lock (_lock)
        {
            if (_disposed) return;
            EnsureOpen();
            if (_stream is null) return;

            const int payloadLen = 1 + 4;
            Span<byte> buf = stackalloc byte[4 + payloadLen + 4];
            BinaryPrimitives.WriteInt32LittleEndian(buf[..4], payloadLen);
            buf[4] = OpRemove;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(5, 4), recordId);
            uint crc = ComputeChecksum(buf.Slice(4, payloadLen));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(4 + payloadLen, 4), crc);

            _stream.Write(buf);
            _stream.Flush(flushToDisk: false);
        }
    }

    public int ReplayInto(SearchArena arena)
    {
        if (!File.Exists(_walPath))
        {
            return 0;
        }

        int applied = 0;
        try
        {
            using var fs = new FileStream(_walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 4)
            {
                return 0;
            }

            Span<byte> header = stackalloc byte[4];
            fs.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != WalMagic)
            {
                return 0;
            }

            Span<byte> lenBuf = stackalloc byte[4];
            while (fs.Position + 4 <= fs.Length)
            {
                int read = fs.Read(lenBuf);
                if (read < 4) break;
                int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                if (payloadLen <= 0 || payloadLen > 65536 || fs.Position + payloadLen + 4 > fs.Length)
                {
                    // Truncated tail record from crash; stop cleanly.
                    break;
                }

                byte[] frame = new byte[payloadLen + 4];
                fs.ReadExactly(frame);
                uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(payloadLen, 4));
                if (ComputeChecksum(frame.AsSpan(0, payloadLen)) != expectedCrc)
                {
                    break;
                }

                byte op = frame[0];
                if (op == OpAdd && payloadLen >= 15)
                {
                    uint parentId = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(1, 4));
                    ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(5, 2));
                    uint sizeCompact = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(7, 4));
                    int nameLen = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(11, 4));
                    if (nameLen >= 0 && 15 + nameLen == payloadLen)
                    {
                        string name = Encoding.UTF8.GetString(frame, 15, nameLen);
                        bool isDir = (flags & SearchRecord.FlagDirectory) != 0;
                        bool isCloud = (flags & SearchRecord.FlagCloudOnly) != 0;
                        bool isReparse = (flags & SearchRecord.FlagReparsePoint) != 0;
                        bool isHidden = (flags & SearchRecord.FlagHidden) != 0;
                        var cat = (FileCategory)((flags & SearchRecord.FlagCategoryMask) >> SearchRecord.FlagCategoryShift);
                        long sizeBytes = (flags & SearchRecord.FlagLargeSize) != 0 ? (long)sizeCompact * 1024L : sizeCompact;

                        arena.AddRecord(parentId, name, isDir, isCloud, isReparse, isHidden, cat, sizeBytes);
                        applied++;
                    }
                }
                else if (op == OpRemove && payloadLen == 5)
                {
                    uint recordId = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(1, 4));
                    arena.RemoveRecord(recordId);
                    applied++;
                }
            }
        }
        catch (IOException)
        {
            return applied;
        }

        return applied;
    }

    public void Reset()
    {
        lock (_lock)
        {
            _stream?.Dispose();
            _stream = null;
            if (File.Exists(_walPath))
            {
                try
                {
                    File.Delete(_walPath);
                }
                catch (IOException ex)
                {
                    System.Diagnostics.Trace.TraceWarning($"WAL reset failed to delete '{_walPath}': {ex.Message}");
                }
            }
        }
    }

    private void EnsureOpen()
    {
        if (_stream is not null) return;

        var dir = Path.GetDirectoryName(_walPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        bool isNew = !File.Exists(_walPath) || new FileInfo(_walPath).Length == 0;
        _stream = new FileStream(_walPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096);
        if (isNew)
        {
            _stream.Seek(0, SeekOrigin.End);
            Span<byte> magic = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(magic, WalMagic);
            _stream.Write(magic);
            _stream.Flush(flushToDisk: false);
        }
        else
        {
            RepairTailLocked(_stream);
        }
    }

    private static void RepairTailLocked(FileStream fs)
    {
        fs.Seek(0, SeekOrigin.Begin);
        if (fs.Length < 4)
        {
            fs.SetLength(0);
            Span<byte> magic = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(magic, WalMagic);
            fs.Write(magic);
            fs.Flush(flushToDisk: false);
            return;
        }

        Span<byte> header = stackalloc byte[4];
        fs.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != WalMagic)
        {
            fs.SetLength(0);
            fs.Seek(0, SeekOrigin.Begin);
            BinaryPrimitives.WriteUInt32LittleEndian(header, WalMagic);
            fs.Write(header);
            fs.Flush(flushToDisk: false);
            return;
        }

        long validEnd = 4;
        Span<byte> lenBuf = stackalloc byte[4];
        while (fs.Position + 4 <= fs.Length)
        {
            int read = fs.Read(lenBuf);
            if (read < 4) break;

            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            if (payloadLen <= 0 || payloadLen > 65536 || fs.Position + payloadLen + 4 > fs.Length)
            {
                break;
            }

            byte[] frame = new byte[payloadLen + 4];
            fs.ReadExactly(frame);
            uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(payloadLen, 4));
            if (ComputeChecksum(frame.AsSpan(0, payloadLen)) != expectedCrc)
            {
                break;
            }

            validEnd = fs.Position;
        }

        if (validEnd != fs.Length)
        {
            fs.SetLength(validEnd);
        }
        fs.Seek(validEnd, SeekOrigin.Begin);
    }

    private static uint ComputeChecksum(ReadOnlySpan<byte> data)
    {
        // Fast FNV-1a 32-bit checksum (zero external dependency, identical across net8/net10)
        uint hash = 2166136261;
        for (int i = 0; i < data.Length; i++)
        {
            hash = unchecked((hash ^ data[i]) * 16777619);
        }
        return hash;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _stream?.Dispose();
            _stream = null;
        }
    }
}
