// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Geometries;

// Writes the same bytes as the library's writer. A polygon with more rings than RingsWrittenByLibrary is
// put together from its rings, each written as a line.
public sealed class GeometryWkbWriter : WKBWriter
{
    private const int RingsWrittenByLibrary = 100;
    private const int LineHeaderLength = 5;

    public GeometryWkbWriter()
    {
    }

    public GeometryWkbWriter(ByteOrder encodingType)
        : base(encodingType)
    {
    }

    public bool EmbedsSrid
    {
        get => HandleSRID;
        init
        {
            Strict = !value;
            HandleSRID = value;
        }
    }

    public bool WritesZ
    {
        get => HandleOrdinates.HasFlag(Ordinates.Z);
        init => HandleOrdinates = value ? HandleOrdinates | Ordinates.Z : HandleOrdinates & ~Ordinates.Z;
    }

    public bool WritesM
    {
        get => HandleOrdinates.HasFlag(Ordinates.M);
        init => HandleOrdinates = value ? HandleOrdinates | Ordinates.M : HandleOrdinates & ~Ordinates.M;
    }

    private WKBWriter WithoutSrid => new(EncodingType, handleSRID: false) { Strict = Strict, HandleOrdinates = HandleOrdinates };

    public override void Write(Geometry geometry, Stream stream)
    {
        if (!HasLargePolygon(geometry))
        {
            base.Write(geometry, stream);
            return;
        }

        using (stream)
        {
            WriteParts(geometry, this, stream);
        }
    }

    private void WriteParts(Geometry geometry, WKBWriter writer, Stream stream)
    {
        if (geometry is GeometryCollection collection)
        {
            WriteMembers(collection, writer, stream);
        }
        else if (geometry is Polygon polygon && HasLargePolygon(polygon))
        {
            WriteRings(polygon, writer, stream);
        }
        else
        {
            stream.Write(writer.Write(geometry));
        }
    }

    // Members carry their SRID only where it differs from that of the collection.
    private void WriteMembers(GeometryCollection collection, WKBWriter writer, Stream stream)
    {
        var writerWithoutSrid = WithoutSrid;
        stream.Write(Header(collection, collection.NumGeometries, writer));
        foreach (var member in collection.Geometries)
        {
            WriteParts(member, member.SRID == collection.SRID ? writerWithoutSrid : this, stream);
        }
    }

    private void WriteRings(Polygon polygon, WKBWriter writer, Stream stream)
    {
        var lineWriter = WithoutSrid;
        stream.Write(Header(polygon, polygon.NumInteriorRings + 1, writer));
        foreach (var ring in polygon.InteriorRings.Prepend(polygon.ExteriorRing))
        {
            stream.Write(lineWriter.Write(ring).AsSpan(LineHeaderLength));
        }
    }

    // An empty geometry is its header followed by a count of zero.
    private static byte[] Header(Geometry geometry, int count, WKBWriter writer)
    {
        var factory = geometry.Factory;
        Geometry empty = geometry switch
        {
            Polygon => factory.CreatePolygon(),
            MultiPolygon => factory.CreateMultiPolygon(),
            MultiLineString => factory.CreateMultiLineString(),
            MultiPoint => factory.CreateMultiPoint(),
            _ => factory.CreateGeometryCollection(),
        };
        empty.SRID = geometry.SRID;
        var header = writer.Write(empty);
        var countSpan = header.AsSpan(header.Length - sizeof(int));
        if (writer.EncodingType == ByteOrder.BigEndian)
        {
            BinaryPrimitives.WriteInt32BigEndian(countSpan, count);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(countSpan, count);
        }

        return header;
    }

    private static bool HasLargePolygon(Geometry geometry) => geometry switch
    {
        Polygon polygon => !polygon.IsEmpty && polygon.NumInteriorRings >= RingsWrittenByLibrary,
        MultiPoint or MultiLineString => false,
        GeometryCollection collection => collection.Geometries.Any(HasLargePolygon),
        _ => false,
    };
}
