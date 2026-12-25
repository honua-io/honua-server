// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using Parquet.Meta;
using Parquet.Schema;
using Snappier;

namespace Honua.Core.Features.FileImport.Services;

internal sealed record ParquetRowGroupSource(Stream Stream, ParquetSchema Schema, RowGroup RowGroup)
{
    public required long MaxDecodedBytes { get; init; }
}

// Delta byte array encoding stores only the end of each value and repeats its start from the value before, so the
// decoded size comes from the stored prefix lengths. Runs after the page headers and sizes have been validated.
internal static class ParquetDeltaPageBudget
{
    private const int DeltaByteArray = 7;
    private const int DataPageV1 = 0;
    private const int DataPageV2 = 3;
    private const int Uncompressed = 0;
    private const int SnappyCodec = 1;

    public static async Task EnsureAsync(ParquetRowGroupSource source, CancellationToken cancellationToken)
    {
        var maxBytes = source.MaxDecodedBytes;
        if (maxBytes <= 0)
        {
            return;
        }

        var originalPosition = source.Stream.Position;
        var decodedBytes = 0L;
        foreach (var column in source.RowGroup.Columns.Select(chunk => chunk.MetaData!).Where(column => column.Type is Parquet.Meta.Type.BYTE_ARRAY or Parquet.Meta.Type.FIXED_LEN_BYTE_ARRAY))
        {
            decodedBytes += await CountColumnAsync(source, column, cancellationToken).ConfigureAwait(false);
            if (decodedBytes > maxBytes)
            {
                throw new InvalidDataException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"A GeoParquet row group holds delta-encoded text or binary values of more than ImportLimits.MaxMemoryBytes ({maxBytes:N0}) when decoded. Split the file into smaller row groups or increase the configured memory limit."));
            }
        }

        source.Stream.Position = originalPosition;
    }

    private static async Task<long> CountColumnAsync(ParquetRowGroupSource source, ColumnMetaData column, CancellationToken cancellationToken)
    {
        var start = column.DictionaryPageOffset is > 0 and var dictionaryOffset
            ? Math.Min(dictionaryOffset, column.DataPageOffset)
            : column.DataPageOffset;
        var end = start + column.TotalCompressedSize;
        var decodedBytes = 0L;
        while (start < end && decodedBytes <= source.MaxDecodedBytes)
        {
            var page = await GeoParquetReader.ReadPageHeaderAsync(source.Stream, start, end, cancellationToken).ConfigureAwait(false);
            start += page.HeaderByteLength;
            if (page.PageType is DataPageV1 or DataPageV2 && page.ValueEncoding == DeltaByteArray)
            {
                source.Stream.Position = start;
                var stored = new byte[page.CompressedPageSize];
                await source.Stream.ReadExactlyAsync(stored, cancellationToken).ConfigureAwait(false);
                decodedBytes += SumPrefixLengths(new DeltaPage(page, LeafOf(source.Schema, column), (int)column.Codec), stored);
            }

            start += page.CompressedPageSize;
        }

        return decodedBytes;
    }

    private static DataField LeafOf(ParquetSchema schema, ColumnMetaData column)
        => schema.GetDataFields().FirstOrDefault(field => field.Path.ToList().SequenceEqual(column.PathInSchema))
            ?? throw new InvalidDataException("A GeoParquet column chunk is not in the file schema.");

    // The values follow the repetition and definition levels, which only the first page version compresses.
    private static ReadOnlySpan<byte> ReadValues(DeltaPage deltaPage, byte[] stored)
    {
        var (page, leaf, codec) = deltaPage;
        if (page.PageType == DataPageV2)
        {
            var levelBytes = page.RepetitionLevelsByteLength + page.DefinitionLevelsByteLength;
            var values = stored.AsMemory(levelBytes);
            return page.IsCompressed ? Decompress(values, codec) : values.Span;
        }

        ReadOnlySpan<byte> content = Decompress(stored, codec);
        content = leaf.MaxRepetitionLevel > 0 ? SkipLevels(content) : content;
        return leaf.MaxDefinitionLevel > 0 ? SkipLevels(content) : content;
    }

    private static ReadOnlySpan<byte> SkipLevels(ReadOnlySpan<byte> content)
    {
        if (content.Length < sizeof(int)
            || BinaryPrimitives.ReadInt32LittleEndian(content) is var length && (length < 0 || length > content.Length - sizeof(int)))
        {
            throw Malformed();
        }

        return content[(sizeof(int) + length)..];
    }

    private static ReadOnlySpan<byte> Decompress(ReadOnlyMemory<byte> stored, int codec)
    {
        switch (codec)
        {
            case Uncompressed:
                return stored.Span;
            case SnappyCodec:
                return Snappy.DecompressToArray(stored.Span);
            default:
                using (var compressed = new MemoryStream(stored.ToArray()))
                using (var decompressor = GeoParquetReader.CreateDecompressor(codec, compressed))
                using (var content = new MemoryStream())
                {
                    decompressor.CopyTo(content);
                    return content.ToArray();
                }
        }
    }

    private static long SumPrefixLengths(DeltaPage page, byte[] stored)
    {
        var values = ReadValues(page, stored);
        return values.IsEmpty ? 0 : new DeltaLengths(values).Sum(page.Header.NumValues);
    }

    private static InvalidDataException Malformed() => new("A GeoParquet page holds malformed delta-encoded values.");

    private sealed record DeltaPage(GeoParquetReader.ParsedPageHeader Header, DataField Leaf, int Codec);

    // Lengths in delta binary packed form: blocks of miniblocks, each with its own bit width.
    private ref struct DeltaLengths(ReadOnlySpan<byte> content)
    {
        private const int MaxBlockSize = 1 << 20;
        private const int MaxWidth = 64;

        private ReadOnlySpan<byte> _content = content;
        private long _length;
        private long _remaining;

        public long Sum(int maxCount)
        {
            var blockSize = ReadUnsigned();
            var miniblocks = ReadUnsigned();
            var count = ReadUnsigned();
            _length = ReadSigned();
            if (blockSize is 0 or > MaxBlockSize || miniblocks is 0 || miniblocks > blockSize
                || count > (ulong)maxCount || _length is < 0 or > int.MaxValue)
            {
                throw Malformed();
            }

            if (count == 0)
            {
                return 0;
            }

            var total = _length;
            _remaining = (long)count - 1;
            while (_remaining > 0)
            {
                total += SumBlock((int)miniblocks, (int)(blockSize / miniblocks));
            }

            return total;
        }

        private long SumBlock(int miniblocks, int valuesPerMiniblock)
        {
            var minDelta = ReadSigned();
            var widths = Take(miniblocks);
            var total = 0L;
            for (var miniblock = 0; miniblock < miniblocks && _remaining > 0; miniblock++)
            {
                int width = widths[miniblock];
                if (width > MaxWidth)
                {
                    throw Malformed();
                }

                var packed = Take(((valuesPerMiniblock * width) + 7) / 8);
                var values = (int)Math.Min(valuesPerMiniblock, _remaining);
                for (var index = 0; index < values; index++)
                {
                    _length += minDelta + Unpack(packed, index, width);
                    if (_length is < 0 or > int.MaxValue)
                    {
                        throw Malformed();
                    }

                    total += _length;
                }

                _remaining -= values;
            }

            return total;
        }

        private ulong ReadUnsigned()
        {
            const int maxShift = 63;
            var value = 0UL;
            for (var shift = 0; shift <= maxShift; shift += 7)
            {
                var next = Take(1)[0];
                value |= (ulong)(next & 0x7F) << shift;
                if (next < 0x80)
                {
                    return value;
                }
            }

            throw Malformed();
        }

        private long ReadSigned()
        {
            var value = ReadUnsigned();
            return (long)(value >> 1) ^ -(long)(value & 1);
        }

        private ReadOnlySpan<byte> Take(int length)
        {
            if (length > _content.Length)
            {
                throw Malformed();
            }

            var taken = _content[..length];
            _content = _content[length..];
            return taken;
        }

        private static long Unpack(ReadOnlySpan<byte> packed, int index, int width)
        {
            var value = 0UL;
            for (var bit = 0; bit < width; bit++)
            {
                var position = ((long)index * width) + bit;
                value |= (ulong)((packed[(int)(position / 8)] >> (int)(position % 8)) & 1) << bit;
            }

            return (long)value;
        }
    }
}
