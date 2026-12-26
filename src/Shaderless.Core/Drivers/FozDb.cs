using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;

namespace Shaderless.Core.Drivers;

/// <summary>A Fossilize database that can't be trusted: nothing is written from or over it.</summary>
public sealed class FozException(string message) : IOException(message);

/// <summary>The 20-byte key of an entry (its name is these bytes in hex).</summary>
public readonly record struct FozKey(ulong A, ulong B, uint C);

/// <param name="Offset">Of the payload header in the data file; the 40-character name comes right before it.</param>
public readonly record struct FozRecord(FozKey Key, long Offset, uint PayloadSize, uint Crc);

/// <summary>Mesa's single-file shader cache: <c>foz_cache.foz</c> + <c>foz_cache_idx.foz</c>, as written by
/// src/util/fossilize_db.c of Mesa 25.2.8. Both start with 16 bytes of magic and version. A data entry is the name
/// (40 hex), a header (payload size, format, crc, uncompressed size) and the payload; an index entry is the name, a
/// header of the same shape and the u64 offset of the data entry's header.</summary>
public static class FozDb
{
    public const string DataName = "foz_cache.foz", IndexName = "foz_cache_idx.foz";
    const int HeaderSize = 16, NameSize = 40, PayloadHeaderSize = 16, IndexRecordSize = NameSize + PayloadHeaderSize + 8;
    static readonly byte[] Magic = [0x81, (byte)'F', (byte)'O', (byte)'S', (byte)'S', (byte)'I', (byte)'L', (byte)'I',
        (byte)'Z', (byte)'E', (byte)'D', (byte)'B', 0, 0, 0];

    public static bool Exists(string dir) => File.Exists(Path.Combine(dir, DataName)) || File.Exists(Path.Combine(dir, IndexName));

    /// <summary>The entries of the pair in <paramref name="dir"/>, in index order. Throws <see cref="FozException"/> when
    /// the header, the version or the index and data don't agree.</summary>
    /// <param name="tolerateTornTail">A compile that was killed leaves a partial last entry: stop there instead.</param>
    public static List<FozRecord> Read(string dir, bool tolerateTornTail = false, bool verifyPayloads = false) =>
        Read(Path.Combine(dir, DataName), Path.Combine(dir, IndexName), tolerateTornTail, verifyPayloads, out _);

    public static List<FozRecord> Read(string dataPath, string indexPath, bool tolerateTornTail, bool verifyPayloads, out long validIndexLength)
    {
        using var data = Open(dataPath);
        using var index = Open(indexPath);
        long dataLength = RandomAccess.GetLength(data), indexLength = RandomAccess.GetLength(index);
        CheckHeader(data, dataPath);
        CheckHeader(index, indexPath);

        long count = (indexLength - HeaderSize) / IndexRecordSize;
        if (!tolerateTornTail && (indexLength - HeaderSize) % IndexRecordSize != 0)
            throw new FozException($"{indexPath} ends in a partial record");
        if (count > int.MaxValue / 2) throw new FozException($"{indexPath} is too large");

        var records = new List<FozRecord>((int)count);
        var block = new byte[IndexRecordSize * 1024];
        var entry = new byte[NameSize + PayloadHeaderSize];
        validIndexLength = HeaderSize;
        for (long i = 0; i < count; i++)
        {
            int inBlock = (int)(i % 1024);
            if (inBlock == 0)
                Fill(index, block.AsSpan(0, (int)Math.Min(1024, count - i) * IndexRecordSize), HeaderSize + i * IndexRecordSize, indexPath);
            var record = block.AsSpan(inBlock * IndexRecordSize, IndexRecordSize);
            string? problem = null;
            long offset = BinaryPrimitives.ReadInt64LittleEndian(record[(NameSize + PayloadHeaderSize)..]);
            uint size = 0, crc = 0;
            if (BinaryPrimitives.ReadUInt32LittleEndian(record[NameSize..]) != 8 || !TryParseKey(record[..NameSize], out var key))
            {
                key = default;
                problem = "an invalid record";
            }
            else if (offset < HeaderSize + NameSize || offset > dataLength - PayloadHeaderSize)
                problem = "a record that points outside the data file";
            else
            {
                Fill(data, entry, offset - NameSize, dataPath);
                size = BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(NameSize));
                uint format = BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(NameSize + 4));
                crc = BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(NameSize + 8));
                if (!entry.AsSpan(0, NameSize).SequenceEqual(record[..NameSize])) problem = "a record whose name differs from the data";
                else if (format != 1) problem = $"an unknown entry format {format}";
                else if (size > dataLength - offset - PayloadHeaderSize) problem = "a truncated entry";
                else if (verifyPayloads && crc != 0)
                {
                    var payload = new byte[size];
                    Fill(data, payload, offset + PayloadHeaderSize, dataPath);
                    if (Crc32(payload) != crc) problem = "an entry that fails its checksum";
                }
            }
            if (problem != null)
            {
                if (tolerateTornTail) break;
                throw new FozException($"{indexPath} has {problem}");
            }
            records.Add(new(key, offset, size, crc));
            validIndexLength += IndexRecordSize;
        }
        return records;
    }

    /// <summary>Writes copies of the pair in <paramref name="targetDir"/> (which may not have one yet) with
    /// <paramref name="add"/>, taken from <paramref name="sourceDir"/>, appended. The existing bytes are kept as they are.</summary>
    public static void WriteAppended(string targetDir, string sourceDir, IReadOnlyList<FozRecord> add, string dataOut, string indexOut)
    {
        string targetData = Path.Combine(targetDir, DataName), targetIndex = Path.Combine(targetDir, IndexName);
        bool exists = File.Exists(targetData);
        if (exists)
        {
            File.Copy(targetData, dataOut);
            File.Copy(targetIndex, indexOut);
        }
        using var source = Open(Path.Combine(sourceDir, DataName));
        using var data = new FileStream(dataOut, exists ? FileMode.Open : FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        using var index = new FileStream(indexOut, exists ? FileMode.Open : FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
        if (!exists)
        {
            var header = new byte[HeaderSize];
            Magic.CopyTo(header, 0);
            header[HeaderSize - 1] = 6;
            data.Write(header);
            index.Write(header);
        }
        data.Seek(0, SeekOrigin.End);
        index.Seek(0, SeekOrigin.End);
        var record = new byte[IndexRecordSize];
        var buffer = new byte[1 << 16];
        foreach (var r in add.OrderBy(r => r.Offset))
        {
            int length = checked(NameSize + PayloadHeaderSize + (int)r.PayloadSize);
            if (buffer.Length < length) buffer = new byte[length];
            var entry = buffer.AsSpan(0, length);
            Fill(source, entry, r.Offset - NameSize, sourceDir);
            if (r.Crc != 0 && Crc32(entry[(NameSize + PayloadHeaderSize)..]) != r.Crc)
                throw new FozException($"an entry of {sourceDir} fails its checksum");
            data.Write(entry);
            entry[..NameSize].CopyTo(record);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(NameSize), 8);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(NameSize + 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(NameSize + 8), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(NameSize + 12), 8);
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(NameSize + PayloadHeaderSize), data.Position - length + NameSize);
            index.Write(record);
        }
        data.Flush(flushToDisk: true);
        index.Flush(flushToDisk: true);
    }

    /// <summary>For Shaderless's own compile folder: drops the partial entry a killed compiler left, so Mesa doesn't
    /// append after it (nothing past it would ever be read).</summary>
    public static void RepairTail(string dir)
    {
        string data = Path.Combine(dir, DataName), index = Path.Combine(dir, IndexName);
        if (!File.Exists(data) || !File.Exists(index))
        {
            File.Delete(data);
            File.Delete(index);
            return;
        }
        try
        {
            Read(data, index, tolerateTornTail: true, verifyPayloads: false, out long valid);
            if (new FileInfo(index).Length > valid)
                using (var f = new FileStream(index, FileMode.Open, FileAccess.Write)) f.SetLength(valid);
        }
        catch (FozException)
        {
            File.Delete(data);
            File.Delete(index);
        }
    }

    /// <summary>Mesa's util_hash_crc32: reflected CRC-32 starting at all ones, without the final inversion.</summary>
    public static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in bytes) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    static readonly uint[] Table = Enumerable.Range(0, 256).Select(i =>
    {
        uint c = (uint)i;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    static SafeFileHandle Open(string path)
    {
        if (!File.Exists(path)) throw new FozException($"{path} is missing");
        return File.OpenHandle(path);
    }

    static void CheckHeader(SafeFileHandle file, string path)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        if (RandomAccess.GetLength(file) < HeaderSize) throw new FozException($"{path} has no header");
        Fill(file, header, 0, path);
        if (!header[..Magic.Length].SequenceEqual(Magic)) throw new FozException($"{path} is not a Fossilize database");
        if (header[HeaderSize - 1] is < 5 or > 6) throw new FozException($"{path} has the unknown version {header[HeaderSize - 1]}");
    }

    static void Fill(SafeFileHandle file, Span<byte> buffer, long offset, string path)
    {
        while (buffer.Length > 0)
        {
            int n = RandomAccess.Read(file, buffer, offset);
            if (n <= 0) throw new FozException($"{path} is truncated");
            buffer = buffer[n..];
            offset += n;
        }
    }

    static bool TryParseKey(ReadOnlySpan<byte> name, out FozKey key)
    {
        Span<byte> raw = stackalloc byte[20];
        for (int i = 0; i < 20; i++)
        {
            int hi = Hex(name[2 * i]), lo = Hex(name[2 * i + 1]);
            if (hi < 0 || lo < 0) { key = default; return false; }
            raw[i] = (byte)(hi << 4 | lo);
        }
        key = new(BinaryPrimitives.ReadUInt64BigEndian(raw), BinaryPrimitives.ReadUInt64BigEndian(raw[8..]),
            BinaryPrimitives.ReadUInt32BigEndian(raw[16..]));
        return true;
    }

    static int Hex(byte c) => c switch
    {
        >= (byte)'0' and <= (byte)'9' => c - '0',
        >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
        _ => -1
    };
}
