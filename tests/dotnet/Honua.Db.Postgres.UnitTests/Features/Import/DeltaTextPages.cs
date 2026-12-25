// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Parquet.Meta;
using Parquet.Schema;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

// Pages of delta-encoded text, which the Parquet library reads but does not write. Every value equals the first one:
// it repeats all of it and adds nothing.
internal static class DeltaTextPages
{
    public const int Rows = 2_000;

    private const int ValuesPerBlock = 128;
    private const int MiniblocksPerBlock = 4;
    private const byte FullWidth = 32;
    private const byte StructField = 0x0C;
    private const byte Int32Field = 0x05;
    private const byte TrueField = 0x01;
    private const byte FalseField = 0x02;

    public static byte[] Values(int textLength)
    {
        using var values = new MemoryStream();
        using var writer = new BinaryWriter(values);
        WriteLengths(writer, new Lengths(First: 0, Rest: textLength));
        WriteLengths(writer, new Lengths(First: textLength, Rest: 0));
        writer.Write(Enumerable.Repeat((byte)'d', textLength).ToArray());
        writer.Flush();
        return values.ToArray();
    }

    public static byte[] Header(StoredPage page)
    {
        using var header = new MemoryStream();
        using var writer = new BinaryWriter(header);
        WriteIntegers(writer, page.PageType, page.UncompressedLength, page.StoredLength);
        if (page.Version1Encoding is { } version1Encoding)
        {
            writer.Write((byte)((5 - 3) << 4 | StructField));
            WriteIntegers(writer, Rows, version1Encoding);
            writer.Write((byte)0);
        }

        if (page.Version2Encoding is { } version2Encoding)
        {
            var previousField = page.Version1Encoding is null ? 3 : 5;
            writer.Write((byte)((8 - previousField) << 4 | StructField));
            WriteIntegers(writer, Rows, 0, Rows, version2Encoding, page.DefinitionLevelsLength, 0);
            writer.Write((byte)(1 << 4 | (page.HasCompressedValues ? TrueField : FalseField)));
            writer.Write((byte)0);
        }

        writer.Write((byte)0);
        writer.Flush();
        return header.ToArray();
    }

    // A row group with one required text column that holds one page.
    public static ParquetRowGroupSource RowGroup(Stream stream, CompressionCodec codec)
    {
        var metadata = new ColumnMetaData
        {
            Type = Parquet.Meta.Type.BYTE_ARRAY,
            PathInSchema = ["note"],
            Codec = codec,
            NumValues = Rows,
            TotalCompressedSize = stream.Length,
        };
        return new(
            stream,
            new ParquetSchema(new DataField<string>("note", nullable: false)),
            new RowGroup { Columns = [new ColumnChunk { MetaData = metadata }] })
        {
            MaxDecodedBytes = 10_000_000
        };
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

    private static void WriteIntegers(BinaryWriter writer, params int[] values)
    {
        foreach (var value in values)
        {
            writer.Write((byte)(1 << 4 | Int32Field));
            WriteSigned(writer, value);
        }
    }

    private static void WriteSigned(BinaryWriter writer, int value)
        => writer.Write7BitEncodedInt((value << 1) ^ (value >> 31));

    private sealed record Lengths(int First, int Rest);

    internal sealed record StoredPage(int UncompressedLength, int StoredLength)
    {
        public int PageType { get; init; }

        public int? Version1Encoding { get; init; }

        public int? Version2Encoding { get; init; }

        public int DefinitionLevelsLength { get; init; }

        public bool HasCompressedValues { get; init; }
    }
}
