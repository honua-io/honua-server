// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Numerics;

namespace Honua.Core.Features.FileImport.Services.FileGdb;

// A .gdbtablx file stores row offsets in blocks of 1,024 ObjectIDs and leaves out a block whose rows are all
// deleted. Its trailer maps the stored blocks to their place in the ObjectID sequence.
internal sealed class GdbRowIndex
{
    internal const int HeaderLength = 16;
    internal const int RowsPerBlock = 1024;

    private const int BitsPerByte = 8;
    private const int MaxBlocks = int.MaxValue / RowsPerBlock;
    private const int Version3TrailerLength = 16;
    private const int Version4TrailerLength = 12;
    private const int Version4MapPrefixLength = 22;
    private const int Version4MapLength = 32768;
    private const int Version4MapSuffixLength = 52;
    private const int Version4MapSectionLength = Version4MapPrefixLength + Version4MapLength + Version4MapSuffixLength;

    // The only version 4 map layout whose meaning is known starts and ends with these bytes.
    private static ReadOnlySpan<byte> Version4MapPrefix => [1, 0, 1, 0, 0, 0];

    private static ReadOnlySpan<byte> Version4MapSuffix => [1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    private readonly int _storedBlocks;
    private readonly byte[]? _blockMap;

    private GdbRowIndex(Header header, byte[]? blockMap)
    {
        OffsetSize = header.OffsetSize;
        _storedBlocks = header.StoredBlocks;
        _blockMap = blockMap;
    }

    public int OffsetSize { get; }

    public static GdbRowIndex Read(Stream index, int tableVersion, int? maxEntries)
    {
        var header = ReadHeader(index, tableVersion);
        if (header.StoredBlocks == 0)
        {
            return new GdbRowIndex(header, blockMap: null);
        }

        var entryCount = (long)header.StoredBlocks * RowsPerBlock;
        if (entryCount > maxEntries)
        {
            throw new InvalidDataException(
                $"FileGDB table index entry count ({entryCount}) exceeds the supported limit ({maxEntries}).");
        }

        index.Seek(HeaderLength + (entryCount * header.OffsetSize), SeekOrigin.Begin);
        return new GdbRowIndex(header, tableVersion == 4 ? ReadVersion4Map(index, header) : ReadVersion3Map(index, header));
    }

    // The ObjectID of each stored entry, in file order.
    public IEnumerable<int> StoredObjectIds()
    {
        foreach (var block in StoredBlockPositions())
        {
            var objectIdBeforeBlock = block * RowsPerBlock;
            for (var slot = 1; slot <= RowsPerBlock; slot++)
            {
                yield return objectIdBeforeBlock + slot;
            }
        }
    }

    private IEnumerable<int> StoredBlockPositions()
        => _blockMap is null
            ? Enumerable.Range(0, _storedBlocks)
            : Enumerable.Range(0, _blockMap.Length * BitsPerByte).Where(block => IsStored(_blockMap, block));

    private static bool IsStored(byte[] map, int block) => (map[block / BitsPerByte] & (1 << (block % BitsPerByte))) != 0;

    private static Header ReadHeader(Stream index, int tableVersion)
    {
        Span<byte> bytes = stackalloc byte[HeaderLength];
        index.Seek(0, SeekOrigin.Begin);
        ReadExactly(index, bytes);
        if (ReadInt32(bytes, 0) != tableVersion)
        {
            throw Malformed("its version differs from its table's");
        }

        var storedBlocks = tableVersion == 4 ? BinaryPrimitives.ReadInt64LittleEndian(bytes[4..]) : ReadInt32(bytes, 4);
        if (storedBlocks is < 0 or > MaxBlocks)
        {
            throw Malformed("it declares an unsupported number of row blocks");
        }

        var highestObjectId = tableVersion == 4 ? 0 : ReadInt32(bytes, 8);
        if (highestObjectId < 0 || (storedBlocks == 0 && highestObjectId != 0))
        {
            throw Malformed("its row count contradicts its row blocks");
        }

        var offsetSize = ReadInt32(bytes, 12);
        return offsetSize is >= 4 and <= 6
            ? new Header((int)storedBlocks, highestObjectId, offsetSize)
            : throw Malformed("it declares an unsupported row offset size");
    }

    private static byte[]? ReadVersion3Map(Stream index, Header header)
    {
        Span<byte> trailer = stackalloc byte[Version3TrailerLength];
        ReadExactly(index, trailer);
        var mapWords = ReadInt32(trailer, 0);
        var totalBlocks = ReadInt32(trailer, 4);
        if (ReadInt32(trailer, 8) != header.StoredBlocks || totalBlocks < header.StoredBlocks || totalBlocks > MaxBlocks)
        {
            throw Malformed("its trailer contradicts its row blocks");
        }

        RequireBlocksCoverRows(totalBlocks, header.HighestObjectId);
        if (mapWords == 0)
        {
            return totalBlocks == header.StoredBlocks ? null : throw Malformed("it omits row blocks without a block map");
        }

        var mapLength = (long)mapWords * sizeof(int);
        if (mapLength * BitsPerByte < totalBlocks || mapLength > index.Length - index.Position)
        {
            throw Malformed("its block map has the wrong length");
        }

        return ReadMap(index, totalBlocks, header.StoredBlocks);
    }

    private static byte[]? ReadVersion4Map(Stream index, Header header)
    {
        Span<byte> trailer = stackalloc byte[Version4TrailerLength];
        ReadExactly(index, trailer);
        var highestObjectId = BinaryPrimitives.ReadInt64LittleEndian(trailer);
        var mapSectionLength = ReadInt32(trailer, 8);
        if (mapSectionLength == 0)
        {
            RequireBlocksCoverRows(header.StoredBlocks, highestObjectId);
            return null;
        }

        if (mapSectionLength != Version4MapSectionLength)
        {
            throw UnknownMapLayout();
        }

        var section = new byte[Version4MapSectionLength];
        ReadExactly(index, section);
        if (!section.AsSpan().StartsWith(Version4MapPrefix)
            || !section.AsSpan(Version4MapPrefixLength + Version4MapLength).StartsWith(Version4MapSuffix))
        {
            throw UnknownMapLayout();
        }

        RequireBlocksCoverRows(Version4MapLength * BitsPerByte, highestObjectId);
        var map = section.AsSpan(Version4MapPrefixLength, Version4MapLength).ToArray();
        RequireMapMatchesBlocks(map, header.StoredBlocks);
        var lastStoredBlock = Enumerable.Range(0, map.Length * BitsPerByte).Last(block => IsStored(map, block));
        return lastStoredBlock < BlocksFor(highestObjectId) ? map : throw Malformed("its block map goes past its last row");
    }

    private static byte[] ReadMap(Stream index, int totalBlocks, int storedBlocks)
    {
        var map = new byte[(totalBlocks + BitsPerByte - 1) / BitsPerByte];
        ReadExactly(index, map);
        var unusedBits = (map.Length * BitsPerByte) - totalBlocks;
        map[^1] &= (byte)(byte.MaxValue >> unusedBits);
        RequireMapMatchesBlocks(map, storedBlocks);
        return map;
    }

    private static void RequireMapMatchesBlocks(byte[] map, int storedBlocks)
    {
        if (map.Sum(static bits => BitOperations.PopCount(bits)) != storedBlocks)
        {
            throw Malformed("its block map does not match its row blocks");
        }
    }

    private static void RequireBlocksCoverRows(int totalBlocks, long highestObjectId)
    {
        if (highestObjectId < 0 || BlocksFor(highestObjectId) > totalBlocks)
        {
            throw Malformed("its row count contradicts its row blocks");
        }
    }

    private static long BlocksFor(long highestObjectId)
        => (highestObjectId / RowsPerBlock) + (highestObjectId % RowsPerBlock == 0 ? 0 : 1);

    private static void ReadExactly(Stream index, Span<byte> buffer)
    {
        if (index.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) < buffer.Length)
        {
            throw Malformed("it ends too early");
        }
    }

    private static int ReadInt32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

    private static InvalidDataException Malformed(string reason)
        => new($"FileGDB table index cannot be read because {reason}. The file is malformed.");

    internal static InvalidDataException Missing() => Malformed("it is missing");

    internal static InvalidDataException EndsTooEarly() => Malformed("it ends too early");

    private static InvalidDataException UnknownMapLayout()
        => new("FileGDB table index lists its omitted row blocks in an unsupported layout, so the rows' OBJECTIDs cannot be determined.");

    private readonly record struct Header(int StoredBlocks, int HighestObjectId, int OffsetSize);
}
