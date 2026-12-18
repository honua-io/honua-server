// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;

namespace Honua.Core.Features.FileImport.Services;

internal enum ParquetGeospatialKind
{
    Geometry,
    Geography
}

internal sealed record ParquetGeospatialColumn
{
    public required string Name { get; init; }
    public required ParquetGeospatialKind Kind { get; init; }
    public string? Crs { get; init; }
    public string? EdgeAlgorithm { get; init; }
    public int? PhysicalType { get; init; }
}

// Reads native Parquet GEOMETRY (LogicalType field 17) and GEOGRAPHY (field 18) column annotations
// directly from the Thrift Compact Protocol FileMetaData footer because Parquet.Net 5.6.0 does not
// materialize LogicalType fields past VARIANT (field 16).
internal static class ParquetGeospatialSchemaReader
{
    private const int MagicLength = 4;
    private const int FooterLengthFieldBytes = 4;
    private const int MinimumParquetLength = MagicLength + FooterLengthFieldBytes + MagicLength;
    private const int MaximumFooterBytes = ParquetFooter.MaxFooterBytes;
    private const int MaximumSchemaElements = 10_000;
    private const int MaximumCrsStringBytes = 262_144;

    internal const int ByteArrayPhysicalType = 6;

    internal static IReadOnlyList<ParquetGeospatialColumn> Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek)
        {
            throw new InvalidOperationException("Parquet geospatial schema reader requires a seekable stream.");
        }

        var originalPosition = stream.Position;
        try
        {
            var footer = ReadFooterBytes(stream);
            return ParseTopLevelGeospatialColumns(footer);
        }
        finally
        {
            stream.Position = originalPosition;
        }
    }

    private static byte[] ReadFooterBytes(Stream stream)
    {
        if (stream.Length < MinimumParquetLength)
        {
            throw new InvalidDataException("File is not a valid Parquet file.");
        }

        Span<byte> trailer = stackalloc byte[FooterLengthFieldBytes + MagicLength];
        stream.Position = stream.Length - trailer.Length;
        ReadExact(stream, trailer);
        if (!trailer[FooterLengthFieldBytes..].SequenceEqual("PAR1"u8))
        {
            throw new InvalidDataException("File is not a valid Parquet file.");
        }

        var footerLength = BinaryPrimitives.ReadInt32LittleEndian(trailer[..FooterLengthFieldBytes]);
        if (footerLength <= 0 || footerLength > MaximumFooterBytes || footerLength > stream.Length - MinimumParquetLength)
        {
            throw new InvalidDataException("Parquet file footer length is invalid or exceeds the supported limit.");
        }

        var footer = new byte[footerLength];
        stream.Position = stream.Length - trailer.Length - footerLength;
        ReadExact(stream, footer);
        return footer;
    }

    private static void ReadExact(Stream stream, Span<byte> destination)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = stream.Read(destination[total..]);
            if (read <= 0)
            {
                throw new InvalidDataException("Unexpected end of Parquet file.");
            }

            total += read;
        }
    }

    private static List<ParquetGeospatialColumn> ParseTopLevelGeospatialColumns(byte[] footer)
    {
        var schemaElements = ReadSchemaElementsFromFooter(new CompactThriftReader(footer));
        return schemaElements is { Count: > 0 }
            ? CollectTopLevelGeospatialColumns(schemaElements)
            : [];
    }

    private static List<RawSchemaElement>? ReadSchemaElementsFromFooter(CompactThriftReader reader)
    {
        short lastFieldId = 0;
        while (reader.ReadFieldHeader(lastFieldId) is { } field)
        {
            lastFieldId = field.Id;
            if (field.Id == 2 && field.Type == CompactThriftType.List)
            {
                return ReadSchemaList(reader);
            }

            reader.SkipValue(field.Type, 0);
        }

        return null;
    }

    private static List<ParquetGeospatialColumn> CollectTopLevelGeospatialColumns(List<RawSchemaElement> schemaElements)
    {
        var result = new List<ParquetGeospatialColumn>();
        var rootChildren = schemaElements[0].NumChildren;
        var index = 1;
        for (var child = 0; child < rootChildren && index < schemaElements.Count; child++)
        {
            var element = schemaElements[index++];
            if (element.Geospatial is { } geospatial)
            {
                result.Add(new ParquetGeospatialColumn
                {
                    Name = element.Name,
                    Kind = geospatial.Kind,
                    Crs = geospatial.Crs,
                    EdgeAlgorithm = geospatial.EdgeAlgorithm,
                    PhysicalType = element.PhysicalType
                });
            }

            index = AdvancePastDescendants(schemaElements, index, element);
        }

        return result;
    }

    // GeoParquet geometry is a top-level column; a geospatial leaf inside a struct has no `geo`
    // column entry and no row-level geometry the importer could map, so the file is refused.
    private static int AdvancePastDescendants(List<RawSchemaElement> elements, int index, RawSchemaElement topLevel)
    {
        var pending = topLevel.NumChildren;
        while (pending > 0 && index < elements.Count)
        {
            var descendant = elements[index];
            if (descendant.Geospatial is not null)
            {
                throw new InvalidDataException(
                    $"Parquet geospatial column '{descendant.Name}' is nested inside struct '{topLevel.Name}'; "
                    + "only top-level GEOMETRY or GEOGRAPHY columns can be imported.");
            }

            pending--;
            pending += descendant.NumChildren;
            index++;
        }

        return index;
    }

    private static List<RawSchemaElement> ReadSchemaList(CompactThriftReader reader)
    {
        var (elemType, count) = reader.ReadListHeader();
        if (elemType != CompactThriftType.Struct || count > MaximumSchemaElements)
        {
            throw new InvalidDataException("Parquet schema metadata is malformed or exceeds the supported column count.");
        }

        var elements = new List<RawSchemaElement>(count);
        for (var i = 0; i < count; i++)
        {
            elements.Add(ReadSchemaElement(reader));
        }

        return elements;
    }

    private static RawSchemaElement ReadSchemaElement(CompactThriftReader reader)
    {
        int? physicalType = null;
        var name = string.Empty;
        var numChildren = 0;
        RawGeospatialAnnotation? geospatial = null;

        short lastFieldId = 0;
        while (reader.ReadFieldHeader(lastFieldId) is { } field)
        {
            lastFieldId = field.Id;
            switch (field.Id, field.Type)
            {
                case (1, CompactThriftType.I32): physicalType = reader.ReadZigZagInt32(); break;
                case (4, CompactThriftType.Binary): name = reader.ReadString(MaximumCrsStringBytes); break;
                case (5, CompactThriftType.I32): numChildren = ReadNonNegativeChildCount(reader); break;
                case (10, CompactThriftType.Struct): geospatial = ReadLogicalType(reader); break;
                default: reader.SkipValue(field.Type, 0); break;
            }
        }

        return new RawSchemaElement
        {
            Name = name,
            PhysicalType = physicalType,
            NumChildren = numChildren,
            Geospatial = geospatial
        };
    }

    private static int ReadNonNegativeChildCount(CompactThriftReader reader)
    {
        var count = reader.ReadZigZagInt32();
        return count >= 0
            ? count
            : throw new InvalidDataException("Parquet schema element has a negative child count.");
    }

    private static RawGeospatialAnnotation? ReadLogicalType(CompactThriftReader reader)
    {
        RawGeospatialAnnotation? result = null;
        short lastFieldId = 0;
        while (reader.ReadFieldHeader(lastFieldId) is { } field)
        {
            lastFieldId = field.Id;
            if (field.Id == 17 && field.Type == CompactThriftType.Struct)
            {
                result = ReadGeometryLogicalType(reader);
            }
            else if (field.Id == 18 && field.Type == CompactThriftType.Struct)
            {
                result = ReadGeographyLogicalType(reader);
            }
            else
            {
                reader.SkipValue(field.Type, 0);
            }
        }

        return result;
    }

    private static RawGeospatialAnnotation ReadGeometryLogicalType(CompactThriftReader reader)
    {
        string? crs = null;
        short lastFieldId = 0;
        while (reader.ReadFieldHeader(lastFieldId) is { } field)
        {
            lastFieldId = field.Id;
            if (field.Id == 1 && field.Type == CompactThriftType.Binary)
            {
                crs = reader.ReadString(MaximumCrsStringBytes);
            }
            else
            {
                reader.SkipValue(field.Type, 0);
            }
        }

        return new RawGeospatialAnnotation { Kind = ParquetGeospatialKind.Geometry, Crs = crs };
    }

    private static RawGeospatialAnnotation ReadGeographyLogicalType(CompactThriftReader reader)
    {
        string? crs = null;
        var algorithm = "spherical";
        short lastFieldId = 0;
        while (reader.ReadFieldHeader(lastFieldId) is { } field)
        {
            lastFieldId = field.Id;
            if (field.Id == 1 && field.Type == CompactThriftType.Binary)
            {
                crs = reader.ReadString(MaximumCrsStringBytes);
            }
            else if (field.Id == 2 && field.Type == CompactThriftType.I32)
            {
                algorithm = MapEdgeAlgorithm(reader.ReadZigZagInt32());
            }
            else
            {
                reader.SkipValue(field.Type, 0);
            }
        }

        return new RawGeospatialAnnotation
        {
            Kind = ParquetGeospatialKind.Geography,
            Crs = crs,
            EdgeAlgorithm = algorithm
        };
    }

    private static string MapEdgeAlgorithm(int algorithmCode) => algorithmCode switch
    {
        0 => "spherical",
        1 => "vincenty",
        2 => "thomas",
        3 => "andoyer",
        4 => "karney",
        _ => throw new InvalidDataException($"Parquet GEOGRAPHY edge interpolation algorithm '{algorithmCode}' is not recognized.")
    };

    private sealed record RawGeospatialAnnotation
    {
        public required ParquetGeospatialKind Kind { get; init; }
        public string? Crs { get; init; }
        public string? EdgeAlgorithm { get; init; }
    }

    private sealed record RawSchemaElement
    {
        public required string Name { get; init; }
        public int? PhysicalType { get; init; }
        public int NumChildren { get; init; }
        public RawGeospatialAnnotation? Geospatial { get; init; }
    }
}
