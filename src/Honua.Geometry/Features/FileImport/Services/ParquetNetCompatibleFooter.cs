// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Services;

// Parquet.Net 5.6.0 predates the Parquet geospatial types and mis-skips them: depending on the CRS
// text and statistics bytes, a valid GEOMETRY or GEOGRAPHY column makes it throw or misread the
// footer. ParquetGeospatialSchemaReader reads those annotations directly, so Parquet.Net is handed
// the same file with them removed: the column becomes a plain BYTE_ARRAY of WKB and the data pages
// are read in place.
internal static class ParquetNetCompatibleFooter
{
    private const short FileSchema = 2;
    private const short SchemaElementConvertedType = 6;
    private const short SchemaElementLogicalType = 10;
    private const short LogicalTypeEnum = 4;
    private const short LogicalTypeDecimal = 5;
    private const short LogicalTypeTime = 7;
    private const short LogicalTypeTimestamp = 8;
    private const short LogicalTypeGeometry = 17;
    private const short LogicalTypeGeography = 18;
    private const short ColumnChunkMetadata = 3;
    private const short ColumnGeospatialStatistics = 17;
    // ConvertedType ENUM, DECIMAL, TIME_MILLIS, TIME_MICROS, TIMESTAMP_MILLIS and TIMESTAMP_MICROS.
    private static readonly long[] ValueConvertedTypes = [4, 5, 7, 8, 9, 10];
    private static readonly short[] ValueLogicalTypes = [LogicalTypeEnum, LogicalTypeDecimal, LogicalTypeTime, LogicalTypeTimestamp];

    internal static Stream WithoutGeospatialAnnotations(Stream parquet) => Rewrite(parquet, static _ => { });

    // Parquet.Net converts enum, decimal, time and timestamp values to CLR types that drop raw bytes,
    // decimal digits beyond System.Decimal and sub-tick nanoseconds; without those annotations it
    // returns the physical bytes and integers, which callers format from the original annotations.
    internal static Stream WithPhysicalValues(Stream parquet) => Rewrite(parquet, RemoveValueAnnotations);

    // Parses the footer once to build both the annotated (geospatial-stripped) and physical
    // (value-annotation-stripped) views without decoding the Thrift metadata twice.
    internal static (Stream Annotated, Stream Physical) CreateAnnotatedAndPhysicalStreams(Stream parquet)
    {
        var (metadata, footerStart) = ParquetFooter.Read(parquet);
        StripGeospatialAnnotations(metadata);
        var annotatedFooter = ParquetFooter.Encode(metadata);

        foreach (ThriftCompactStruct element in metadata.ListField(FileSchema))
        {
            RemoveValueAnnotations(element);
        }

        var physicalFooter = ParquetFooter.Encode(metadata);
        parquet.Position = 0;
        return (
            new FooterReplacedStream(parquet, footerStart, annotatedFooter),
            new FooterReplacedStream(parquet, footerStart, physicalFooter));
    }

    private static FooterReplacedStream Rewrite(Stream parquet, Action<ThriftCompactStruct> editSchemaElement)
    {
        var (metadata, footerStart) = ParquetFooter.Read(parquet);
        StripGeospatialAnnotations(metadata);
        foreach (ThriftCompactStruct element in metadata.ListField(FileSchema))
        {
            editSchemaElement(element);
        }

        parquet.Position = 0;
        return new FooterReplacedStream(parquet, footerStart, ParquetFooter.Encode(metadata));
    }

    private static void StripGeospatialAnnotations(ThriftCompactStruct metadata)
    {
        foreach (ThriftCompactStruct element in metadata.ListField(FileSchema))
        {
            if (HasLogicalType(element, LogicalTypeGeometry) || HasLogicalType(element, LogicalTypeGeography))
            {
                element.Remove(SchemaElementLogicalType);
            }
        }

        foreach (var rowGroup in ParquetFooter.RowGroups(metadata))
        {
            foreach (ThriftCompactStruct chunk in ParquetFooter.Columns(rowGroup))
            {
                if (chunk.Has(ColumnChunkMetadata))
                {
                    chunk.StructField(ColumnChunkMetadata).Remove(ColumnGeospatialStatistics);
                }
            }
        }
    }

    private static void RemoveValueAnnotations(ThriftCompactStruct element)
    {
        if (Array.Exists(ValueLogicalTypes, member => HasLogicalType(element, member)))
        {
            element.Remove(SchemaElementLogicalType);
        }

        if (element.IntegerField(SchemaElementConvertedType) is { } convertedType && ValueConvertedTypes.Contains(convertedType))
        {
            element.Remove(SchemaElementConvertedType);
        }
    }

    private static bool HasLogicalType(ThriftCompactStruct element, short member)
        => element.Has(SchemaElementLogicalType) && element.StructField(SchemaElementLogicalType).Has(member);

    // Reads the source up to its original footer, then the replacement footer. The source stays
    // owned by the caller.
    private sealed class FooterReplacedStream(Stream source, long footerStart, byte[] footer) : Stream
    {
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => footerStart + footer.Length;

        public override long Position
        {
            get => _position;
            set => _position = value is >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position < footerStart)
            {
                source.Position = _position;
                var read = source.Read(buffer[..(int)Math.Min(buffer.Length, footerStart - _position)]);
                _position += read;
                return read;
            }

            return ReadFooter(buffer);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < footerStart)
            {
                source.Position = _position;
                var read = await source.ReadAsync(
                    buffer[..(int)Math.Min(buffer.Length, footerStart - _position)], cancellationToken).ConfigureAwait(false);
                _position += read;
                return read;
            }

            return ReadFooter(buffer.Span);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int ReadFooter(Span<byte> buffer)
        {
            if (_position >= Length)
            {
                return 0;
            }

            var available = footer.AsSpan((int)(_position - footerStart));
            var read = Math.Min(buffer.Length, available.Length);
            available[..read].CopyTo(buffer);
            _position += read;
            return read;
        }
    }
}
