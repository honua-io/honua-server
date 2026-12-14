// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.IO;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
[SecurityTest]
public sealed class GeoParquetMemoryGuardWave4Tests
{
    private const short RowGroupTotalByteSizeField = 2;
    private const short RowGroupNumRowsField = 3;
    private const short ColumnChunkMetaDataField = 3;
    private const short ColumnTotalUncompressedSizeField = 6;
    private const short ColumnTotalCompressedSizeField = 7;
    private const short ColumnDataPageOffsetField = 9;
    private const short ColumnDictionaryPageOffsetField = 11;
    private const short PageHeaderUncompressedSizeField = 2;
    private const short PageHeaderCompressedSizeField = 3;

    [UnitTest]
    public async Task ReadStreamingAsync_SpoofedSmallRowGroupTotalByteSize_EnforcesColumnChunkUncompressedBudget()
    {
        await using var stream = await GeoParquetTestFactory.CreateStreamAsync(rowCount: 100);
        RewriteFooter(stream, rowGroup => rowGroup.SetI64(RowGroupTotalByteSizeField, 1));

        var limits = new ImportLimits { MaxMemoryBytes = 128 };
        var act = async () =>
        {
            var count = 0;
            await foreach (var _ in GeoParquetReader.ReadStreamingAsync(stream, limits, CancellationToken.None))
            {
                count++;
            }

            return count;
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*ImportLimits.MaxMemoryBytes*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_NegativeRowGroupTotalByteSize_ThrowsInvalidDataException()
    {
        await using var stream = await GeoParquetTestFactory.CreateStreamAsync(rowCount: 5);
        RewriteFooter(stream, rowGroup => rowGroup.SetI64(RowGroupTotalByteSizeField, -1));

        var act = async () =>
        {
            var count = 0;
            await foreach (var _ in GeoParquetReader.ReadStreamingAsync(stream, ImportLimits.Default, CancellationToken.None))
            {
                count++;
            }

            return count;
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*negative TotalByteSize*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_SpoofedColumnChunkUncompressedSize_EnforcesPageHeaderBudget()
    {
        await using var stream = await GeoParquetTestFactory.CreateStreamAsync(rowCount: 100);
        RewriteFooter(stream, rowGroup =>
        {
            rowGroup.SetI64(RowGroupTotalByteSizeField, 1);
            foreach (ThriftCompactStruct chunk in ParquetFooter.Columns(rowGroup))
            {
                chunk.StructField(ColumnChunkMetaDataField).SetI64(ColumnTotalUncompressedSizeField, 1);
            }
        });

        // Page headers still carry the real >128 byte uncompressed page size.
        var limits = new ImportLimits { MaxMemoryBytes = 128 };
        var act = async () =>
        {
            var count = 0;
            await foreach (var _ in GeoParquetReader.ReadStreamingAsync(stream, limits, CancellationToken.None))
            {
                count++;
            }

            return count;
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*ImportLimits.MaxMemoryBytes*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_SpoofedHugeNumRows_EnforcesDecodedArrayBudget()
    {
        await using var stream = await GeoParquetTestFactory.CreateStreamAsync(rowCount: 5);
        RewriteFooter(stream, rowGroup =>
        {
            rowGroup.SetI64(RowGroupTotalByteSizeField, 1);
            rowGroup.SetI64(RowGroupNumRowsField, 50_000_000);
            foreach (ThriftCompactStruct chunk in ParquetFooter.Columns(rowGroup))
            {
                chunk.StructField(ColumnChunkMetaDataField).SetI64(ColumnTotalUncompressedSizeField, 1);
            }
        });

        var act = async () =>
        {
            var count = 0;
            await foreach (var _ in GeoParquetReader.ReadStreamingAsync(stream, ImportLimits.Default, CancellationToken.None))
            {
                count++;
            }

            return count;
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*ImportLimits.MaxMemoryBytes*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_GzipPageWithSpoofedUncompressedPageSize_CaughtByBoundedDecompressionProbe()
    {
        await using var original = await CreateCompressedGeoParquetAsync(CompressionMethod.Gzip, rowCount: 64, payloadLengthPerRow: 512);
        await using var tampered = SpoofAllSizesIncludingPageHeaders(original);

        // Actual GZIP-decompressed bytes for the 64x512 string column exceed 32 KiB, while all footer
        // and page-header uncompressed size fields have been spoofed down to 1.
        var limits = new ImportLimits { MaxMemoryBytes = 4 * 1024 };
        var act = async () =>
        {
            var count = 0;
            await foreach (var _ in GeoParquetReader.ReadStreamingAsync(tampered, limits, CancellationToken.None))
            {
                count++;
            }

            return count;
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*ImportLimits.MaxMemoryBytes*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_ZstdStreamingFrameWithoutContentSizeAndSpoofedHeaders_CaughtByBoundedDecompressionProbe()
    {
        await using var original = await CreateCompressedGeoParquetAsync(CompressionMethod.Zstd, rowCount: 64, payloadLengthPerRow: 512);
        await using var tampered = SpoofAllSizesIncludingPageHeaders(original, RecompressAsStreamingZstdWithoutContentSize);

        // Streaming ZSTD frames omit Frame_Content_Size in the frame header; bounded stream probing must
        // still measure actual decompressed bytes and reject before ReadColumnAsync allocates.
        var limits = new ImportLimits { MaxMemoryBytes = 4 * 1024 };
        var act = async () =>
        {
            var count = 0;
            await foreach (var _ in GeoParquetReader.ReadStreamingAsync(tampered, limits, CancellationToken.None))
            {
                count++;
            }

            return count;
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*ImportLimits.MaxMemoryBytes*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_ZstdConcatenatedMultiFrameBombWithSpoofedHeaders_CaughtByBoundedDecompressionProbe()
    {
        await using var original = await CreateCompressedGeoParquetAsync(CompressionMethod.Zstd, rowCount: 64, payloadLengthPerRow: 512);
        await using var tampered = SpoofAllSizesIncludingPageHeaders(original, WrapInConcatenatedZstdFrames);

        // Frame 1 declares a 1-byte Frame_Content_Size while Frame 2 expands past the 4 KiB budget.
        var limits = new ImportLimits { MaxMemoryBytes = 4 * 1024 };
        var act = async () =>
        {
            var count = 0;
            await foreach (var _ in GeoParquetReader.ReadStreamingAsync(tampered, limits, CancellationToken.None))
            {
                count++;
            }

            return count;
        };

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*ImportLimits.MaxMemoryBytes*");
    }

    private static void RewriteFooter(MemoryStream stream, Action<ThriftCompactStruct> mutateRowGroup)
    {
        stream.Position = 0;
        var (metadata, footerStart) = ParquetFooter.Read(stream);
        foreach (var rowGroup in ParquetFooter.RowGroups(metadata))
        {
            mutateRowGroup(rowGroup);
        }

        ParquetFooter.Replace(stream, footerStart, metadata);
        stream.Position = 0;
    }

    private static async Task<MemoryStream> CreateCompressedGeoParquetAsync(
        CompressionMethod compressionMethod,
        int rowCount,
        int payloadLengthPerRow)
    {
        var nameField = new DataField<string>("name", true);
        var geomField = new DataField<byte[]>("geometry", true);
        var schema = new ParquetSchema(nameField, geomField);

        var wkbPoint = new Point(-122.4, 37.8).AsBinary();
        var repeatedText = new string('Z', payloadLengthPerRow);
        var names = Enumerable.Range(0, rowCount)
            .Select(i => $"row-{i:D4}-{repeatedText}")
            .ToArray();
        var geometries = Enumerable.Repeat(wkbPoint, rowCount).ToArray();

        using var ms = new MemoryStream();
        await using (var writer = await ParquetWriter.CreateAsync(schema, ms))
        {
            writer.CompressionMethod = compressionMethod;
            writer.CustomMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["geo"] = JsonSerializer.Serialize(new
                {
                    version = "1.1.0",
                    primary_column = "geometry",
                    columns = new
                    {
                        geometry = new
                        {
                            encoding = "WKB",
                            geometry_types = new[] { "Point" }
                        }
                    }
                })
            };

            using var group = writer.CreateRowGroup();
            await group.WriteColumnAsync(new DataColumn(nameField, names));
            await group.WriteColumnAsync(new DataColumn(geomField, geometries));
        }

        return new MemoryStream(ms.ToArray());
    }

    private static byte[] RecompressAsStreamingZstdWithoutContentSize(byte[] originalCompressedPayload)
    {
        using var input = new MemoryStream(originalCompressedPayload);
        using var decompressor = ZstdCodec.CreateDecompressionStream(input);
        using var raw = new MemoryStream();
        decompressor.CopyTo(raw);

        using var output = new MemoryStream();
        using (var zstd = ZstdCodec.CreateCompressionStream(output, CompressionLevel.Optimal))
        {
            zstd.Write(raw.GetBuffer(), 0, (int)raw.Length);
        }

        return output.ToArray();
    }

    private static byte[] WrapInConcatenatedZstdFrames(byte[] originalCompressedPayload)
    {
        var tinyPrefixFrame = ZstdCodec.Compress([0x41], CompressionLevel.Optimal);
        var combined = new byte[tinyPrefixFrame.Length + originalCompressedPayload.Length];
        tinyPrefixFrame.CopyTo(combined, 0);
        originalCompressedPayload.CopyTo(combined, tinyPrefixFrame.Length);
        return combined;
    }

    private static MemoryStream SpoofAllSizesIncludingPageHeaders(
        MemoryStream source,
        Func<byte[], byte[]>? transformPagePayload = null)
    {
        var bytes = source.ToArray();
        source.Position = 0;
        var (metadata, _) = ParquetFooter.Read(source);

        using var output = new MemoryStream();
        output.Write("PAR1"u8);

        foreach (var rowGroup in ParquetFooter.RowGroups(metadata))
        {
            rowGroup.SetI64(RowGroupTotalByteSizeField, 1);
            foreach (ThriftCompactStruct chunk in ParquetFooter.Columns(rowGroup))
            {
                var colMeta = chunk.StructField(ColumnChunkMetaDataField);
                var dataOffset = colMeta.IntegerField(ColumnDataPageOffsetField)!.Value;
                var dictOffset = colMeta.IntegerField(ColumnDictionaryPageOffsetField);
                var oldStart = dictOffset is > 0 and var d ? Math.Min(d, dataOffset) : dataOffset;
                var oldCompressedSize = colMeta.IntegerField(ColumnTotalCompressedSizeField)!.Value;
                var oldEnd = oldStart + oldCompressedSize;

                var newChunkStart = output.Position;
                long? newDictOffset = null;
                long? newDataOffset = null;

                var cursor = oldStart;
                while (cursor < oldEnd)
                {
                    if (dictOffset.HasValue && cursor == dictOffset.Value)
                    {
                        newDictOffset = output.Position;
                    }

                    if (cursor == dataOffset)
                    {
                        newDataOffset = output.Position;
                    }

                    var pageHeader = ThriftCompactStruct.Read(bytes.AsSpan((int)cursor));
                    var oldHeaderBytes = pageHeader.ToArray();
                    var compressedPageSize = (int)pageHeader.IntegerField(PageHeaderCompressedSizeField)!.Value;
                    var payload = bytes.AsSpan((int)(cursor + oldHeaderBytes.Length), compressedPageSize).ToArray();
                    if (transformPagePayload is not null)
                    {
                        payload = transformPagePayload(payload);
                        pageHeader.SetI32(PageHeaderCompressedSizeField, payload.Length);
                    }

                    // Spoof PageHeader.uncompressed_page_size down to 1 byte.
                    pageHeader.SetI32(PageHeaderUncompressedSizeField, 1);
                    var newHeaderBytes = pageHeader.ToArray();

                    output.Write(newHeaderBytes);
                    output.Write(payload);
                    cursor += oldHeaderBytes.Length + compressedPageSize;
                }

                var newCompressedSize = output.Position - newChunkStart;
                colMeta.SetI64(ColumnTotalUncompressedSizeField, 1);
                colMeta.SetI64(ColumnTotalCompressedSizeField, newCompressedSize);
                if (newDataOffset.HasValue)
                {
                    colMeta.SetI64(ColumnDataPageOffsetField, newDataOffset.Value);
                }

                if (newDictOffset.HasValue)
                {
                    colMeta.SetI64(ColumnDictionaryPageOffsetField, newDictOffset.Value);
                }
            }
        }

        output.Write(ParquetFooter.Encode(metadata));
        return new MemoryStream(output.ToArray());
    }
}
