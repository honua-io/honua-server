// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text;

namespace Honua.Core.Features.FileImport.Services;

// A Parquet file ends with its Thrift FileMetaData, the metadata length and "PAR1". Footer editors
// rewrite that tail in place, so the data pages and page indexes before it keep their offsets.
internal static class ParquetFooter
{
    private const short FileRowGroups = 4;
    private const short RowGroupColumns = 1;
    private const short ColumnChunkMetadata = 3;
    private const short ColumnPathInSchema = 3;
    private const int LengthBytes = sizeof(int);
    private const int TrailerBytes = LengthBytes + 4;
    private static readonly byte[] Magic = "PAR1"u8.ToArray();

    public static (ThriftCompactStruct Metadata, long Start) Read(Stream parquet)
    {
        Span<byte> trailer = stackalloc byte[TrailerBytes];
        parquet.Seek(-TrailerBytes, SeekOrigin.End);
        parquet.ReadExactly(trailer);
        var length = BinaryPrimitives.ReadInt32LittleEndian(trailer[..LengthBytes]);
        if (!trailer[LengthBytes..].SequenceEqual(Magic) || length <= 0 || length > parquet.Length - TrailerBytes)
        {
            throw new InvalidDataException("The Parquet file has no valid footer.");
        }

        var start = parquet.Length - TrailerBytes - length;
        var metadata = new byte[length];
        parquet.Position = start;
        parquet.ReadExactly(metadata);
        return (ThriftCompactStruct.Read(metadata), start);
    }

    public static IReadOnlyList<ThriftCompactStruct> RowGroups(ThriftCompactStruct metadata)
        => [.. metadata.ListField(FileRowGroups).Cast<ThriftCompactStruct>()];

    public static IReadOnlyList<object> Columns(ThriftCompactStruct rowGroup) => rowGroup.ListField(RowGroupColumns);

    public static ThriftCompactStruct ColumnMetadata(ThriftCompactStruct rowGroup, string columnName)
    {
        foreach (ThriftCompactStruct chunk in Columns(rowGroup))
        {
            var metadata = chunk.StructField(ColumnChunkMetadata);
            var path = metadata.ListField(ColumnPathInSchema);
            if (path.Count == 1 && Encoding.UTF8.GetString((byte[])path[0]) == columnName)
            {
                return metadata;
            }
        }

        throw new InvalidDataException($"Parquet row group has no column '{columnName}'.");
    }

    public static byte[] Encode(ThriftCompactStruct metadata)
    {
        var body = metadata.ToArray();
        var tail = new byte[body.Length + TrailerBytes];
        body.CopyTo(tail, 0);
        BinaryPrimitives.WriteInt32LittleEndian(tail.AsSpan(body.Length, LengthBytes), body.Length);
        Magic.CopyTo(tail, body.Length + LengthBytes);
        return tail;
    }

    public static void Replace(Stream parquet, long start, ThriftCompactStruct metadata)
    {
        parquet.Position = start;
        parquet.Write(Encode(metadata));
        parquet.SetLength(parquet.Position);
        parquet.Flush();
    }
}
