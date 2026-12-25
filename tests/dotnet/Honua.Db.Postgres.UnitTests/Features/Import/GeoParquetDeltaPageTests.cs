// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

public sealed class GeoParquetDeltaPageTests
{
    private const int Rows = 2_000;
    private const int ValuesPerBlock = 128;
    private const int MiniblocksPerBlock = 4;
    private const byte FullWidth = 32;

    [UnitTest]
    public async Task ReadStreamingAsync_DeltaTextOverMemoryLimitWhenDecoded_IsRefused()
    {
        const int textLength = 28_000;
        await using var stream = await DeltaEncodedFileAsync(textLength);
        var limits = new ImportLimits { MaxMemoryBytes = 10_000_000 };

        var read = () => ReadNotesAsync(stream, limits);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*delta-encoded*MaxMemoryBytes (10,000,000)*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_DeltaTextWithinMemoryLimit_IsReadUnchanged()
    {
        const int textLength = 500;
        await using var stream = await DeltaEncodedFileAsync(textLength);

        var notes = await ReadNotesAsync(stream, ImportLimits.Default);

        notes.Should().HaveCount(Rows).And.OnlyContain(note => note == new string('d', textLength));
    }

    private static async Task<List<string?>> ReadNotesAsync(Stream stream, ImportLimits limits)
    {
        var notes = new List<string?>();
        await foreach (var feature in GeoParquetReader.ReadStreamingAsync(stream, limits, CancellationToken.None))
        {
            notes.Add(feature.Attributes["note"] as string);
        }

        return notes;
    }

    // The Parquet library writes plain pages only, so the plain text page is rewritten in place.
    private static async Task<MemoryStream> DeltaEncodedFileAsync(int textLength)
    {
        const string geo = """{"version":"1.1.0","primary_column":"geometry","columns":{"geometry":{"encoding":"WKB","geometry_types":[]}}}""";
        var note = new DataField<string>("note");
        var geometry = new DataField<byte[]>("geometry");
        var stream = new MemoryStream();
        var options = new ParquetOptions { UseDictionaryEncoding = false };
        using (var writer = await ParquetWriter.CreateAsync(new ParquetSchema(note, geometry), stream, options))
        {
            writer.CompressionMethod = CompressionMethod.None;
            writer.CustomMetadata = new Dictionary<string, string> { ["geo"] = geo };
            using var group = writer.CreateRowGroup();
            await group.WriteColumnAsync(new DataColumn(note, Enumerable.Repeat(new string('p', 20), Rows).ToArray()));
            await group.WriteColumnAsync(new DataColumn(geometry, Enumerable.Repeat(new Point(1, 2).AsBinary(), Rows).ToArray()));
        }

        RewriteFirstPage(stream.GetBuffer().AsSpan(0, (int)stream.Length), DeltaValues(textLength));
        stream.Position = 0;
        return stream;
    }

    private static void RewriteFirstPage(Span<byte> file, byte[] values)
    {
        ReadOnlySpan<byte> plainEncodingThenLevelEncodings = [0x15, 0x00, 0x15, 0x06, 0x15, 0x06];
        const byte deltaByteArrayEncoding = 0x0E;
        GeoParquetReader.TryParsePageHeader(file[4..], out var header).Should().BeTrue();
        var headerBytes = file.Slice(4, header.HeaderByteLength);
        headerBytes[headerBytes.IndexOf(plainEncodingThenLevelEncodings) + 1] = deltaByteArrayEncoding;
        var page = file.Slice(4 + header.HeaderByteLength, header.CompressedPageSize);
        var levelBytes = sizeof(int) + BinaryPrimitives.ReadInt32LittleEndian(page);
        values.CopyTo(page[levelBytes..]);
    }

    // Every value equals the first one: it repeats all of it and adds nothing.
    private static byte[] DeltaValues(int textLength)
    {
        using var values = new MemoryStream();
        using var writer = new BinaryWriter(values);
        WriteLengths(writer, new Lengths(First: 0, Rest: textLength));
        WriteLengths(writer, new Lengths(First: textLength, Rest: 0));
        writer.Write(Enumerable.Repeat((byte)'d', textLength).ToArray());
        writer.Flush();
        return values.ToArray();
    }

    private static void WriteLengths(BinaryWriter writer, Lengths lengths)
    {
        writer.Write7BitEncodedInt(ValuesPerBlock);
        writer.Write7BitEncodedInt(MiniblocksPerBlock);
        writer.Write7BitEncodedInt(Rows);
        WriteSigned(writer, lengths.First);
        var change = lengths.Rest - lengths.First;
        var smallestChange = Math.Min(change, 0);
        WriteSigned(writer, smallestChange);
        writer.Write(Enumerable.Repeat(FullWidth, MiniblocksPerBlock).ToArray());
        writer.Write(change - smallestChange);
        for (var value = 1; value < ValuesPerBlock; value++)
        {
            writer.Write(-smallestChange);
        }

        for (var written = 1 + ValuesPerBlock; written < Rows; written += ValuesPerBlock)
        {
            WriteSigned(writer, 0);
            writer.Write(new byte[MiniblocksPerBlock]);
        }
    }

    private static void WriteSigned(BinaryWriter writer, int value)
        => writer.Write7BitEncodedInt((value << 1) ^ (value >> 31));

    private sealed record Lengths(int First, int Rest);
}
