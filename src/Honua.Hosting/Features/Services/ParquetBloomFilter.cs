// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;
using Apache.Arrow;
using ParquetSharp.Arrow;

namespace Honua.Infrastructure.Services;

// Adds a split-block Bloom filter (Parquet format 2.10) on one text column of every row group, so a
// reader looking up one key can skip row groups whose min/max statistics span the whole key range.
// The encoder cannot write Bloom filters, so they are appended after the column data and the footer
// is rewritten to point at them; data pages and page indexes keep their offsets.
internal static class ParquetBloomFilter
{
    private const double FalsePositiveRate = 0.01;
    private const int MinimumBytes = 32;
    private const int MaximumBytes = 128 * 1024 * 1024;
    private const int BytesPerBlock = 32;
    private const short FileRowGroups = 4;
    private const short RowGroupColumns = 1;
    private const short ColumnChunkMetaData = 3;
    private const short ColumnPathInSchema = 3;
    private const short ColumnBloomFilterOffset = 14;
    private const short ColumnBloomFilterLength = 15;
    private static readonly byte[] Magic = "PAR1"u8.ToArray();

    private static readonly uint[] Salt =
    [
        0x47b6137bU, 0x44974d91U, 0x8824ad5bU, 0xa2b7289dU,
        0x705495c7U, 0x2df1424bU, 0x9efc4947U, 0x5c6bfb31U
    ];

    public static async Task AddToTextColumnAsync(Stream parquet, string columnName, CancellationToken cancellationToken)
    {
        parquet.Position = 0;
        var filters = await BuildRowGroupFiltersAsync(parquet, columnName, cancellationToken).ConfigureAwait(false);

        var trailer = new byte[8];
        parquet.Seek(-8, SeekOrigin.End);
        await parquet.ReadExactlyAsync(trailer, cancellationToken).ConfigureAwait(false);
        var footerLength = BinaryPrimitives.ReadInt32LittleEndian(trailer.AsSpan(0, 4));
        var footerStart = parquet.Length - 8 - footerLength;
        var footerBytes = new byte[footerLength];
        parquet.Position = footerStart;
        await parquet.ReadExactlyAsync(footerBytes, cancellationToken).ConfigureAwait(false);
        var footer = ThriftCompactStruct.Read(footerBytes);

        parquet.Position = footerStart;
        var rowGroups = footer.ListField(FileRowGroups);
        for (var rowGroup = 0; rowGroup < rowGroups.Count; rowGroup++)
        {
            var metadata = ColumnMetaData((ThriftCompactStruct)rowGroups[rowGroup], columnName);
            metadata.SetI64(ColumnBloomFilterOffset, parquet.Position);
            metadata.SetI32(ColumnBloomFilterLength, filters[rowGroup].Length);
            await parquet.WriteAsync(filters[rowGroup], cancellationToken).ConfigureAwait(false);
        }

        var rewritten = footer.ToArray();
        await parquet.WriteAsync(rewritten, cancellationToken).ConfigureAwait(false);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, rewritten.Length);
        await parquet.WriteAsync(length, cancellationToken).ConfigureAwait(false);
        await parquet.WriteAsync(Magic, cancellationToken).ConfigureAwait(false);
        parquet.SetLength(parquet.Position);
        await parquet.FlushAsync(cancellationToken).ConfigureAwait(false);
        parquet.Position = 0;
    }

    internal static int OptimalByteCount(int distinctValues)
    {
        var bits = -8.0 * Math.Max(distinctValues, 1) / Math.Log(1 - Math.Pow(FalsePositiveRate, 1.0 / 8));
        var bytes = (long)Math.Clamp(bits / 8, MinimumBytes, MaximumBytes);
        var size = MinimumBytes;
        while (size < bytes)
        {
            size <<= 1;
        }

        return size;
    }

    // Header (Thrift BloomFilterHeader: size, BLOCK, XXHASH, UNCOMPRESSED) followed by the bitset.
    internal static byte[] Encode(IReadOnlyCollection<ulong> hashes)
    {
        var size = OptimalByteCount(hashes.Count);
        var words = new uint[size / sizeof(uint)];
        var blockCount = (ulong)(size / BytesPerBlock);
        foreach (var hash in hashes)
        {
            var block = (int)(((hash >> 32) * blockCount) >> 32);
            var key = (uint)hash;
            for (var i = 0; i < Salt.Length; i++)
            {
                words[(block * Salt.Length) + i] |= 1U << (int)((key * Salt[i]) >> 27);
            }
        }

        var header = new ThriftCompactStruct();
        header.SetI32(1, size);
        header.SetStruct(2, ThriftCompactStruct.EmptyUnion(1));
        header.SetStruct(3, ThriftCompactStruct.EmptyUnion(1));
        header.SetStruct(4, ThriftCompactStruct.EmptyUnion(1));
        var headerBytes = header.ToArray();
        var filter = new byte[headerBytes.Length + size];
        headerBytes.CopyTo(filter, 0);
        for (var i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(filter.AsSpan(headerBytes.Length + (i * sizeof(uint))), words[i]);
        }

        return filter;
    }

    private static ThriftCompactStruct ColumnMetaData(ThriftCompactStruct rowGroup, string columnName)
    {
        foreach (ThriftCompactStruct chunk in rowGroup.ListField(RowGroupColumns))
        {
            var metadata = chunk.StructField(ColumnChunkMetaData);
            var path = metadata.ListField(ColumnPathInSchema);
            if (path.Count == 1 && Encoding.UTF8.GetString((byte[])path[0]) == columnName)
            {
                return metadata;
            }
        }

        throw new InvalidDataException($"Parquet row group has no column '{columnName}'.");
    }

    private static async Task<List<byte[]>> BuildRowGroupFiltersAsync(Stream parquet, string columnName, CancellationToken cancellationToken)
    {
        using var properties = ArrowReaderProperties.GetDefault();
        properties.PreBuffer = false;
        properties.UseThreads = false;
        using var reader = new FileReader(parquet, arrowProperties: properties, leaveOpen: true);
        var column = reader.SchemaManifest.SchemaFields
            .FirstOrDefault(field => field.Field.Name == columnName && field.ColumnIndex >= 0)
            ?? throw new InvalidDataException($"Parquet file has no flat column '{columnName}'.");

        var filters = new List<byte[]>(reader.NumRowGroups);
        for (var rowGroup = 0; rowGroup < reader.NumRowGroups; rowGroup++)
        {
            var hashes = new HashSet<ulong>();
            using var batches = reader.GetRecordBatchReader([rowGroup], [column.ColumnIndex]);
            while (await batches.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false) is { } batch)
            {
                using (batch)
                {
                    var values = batch.Column(0) as StringArray
                        ?? throw new InvalidDataException($"Parquet column '{columnName}' is not text.");
                    for (var i = 0; i < values.Length; i++)
                    {
                        if (values.IsValid(i))
                        {
                            hashes.Add(XxHash64.Hash(values.GetBytes(i)));
                        }
                    }
                }
            }

            filters.Add(Encode(hashes));
        }

        return filters;
    }
}
