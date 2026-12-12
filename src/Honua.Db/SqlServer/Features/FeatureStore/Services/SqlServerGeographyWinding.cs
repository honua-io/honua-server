// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO;
using Honua.Core.Geometries;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.SqlServer.Features.FeatureStore.Services;

internal static class SqlServerGeographyWinding
{
    [ThreadStatic]
    private static WKBReader? _reader;

    public static byte[] NormalizeFilterWkb(byte[] wkb, SqlServerGeometryColumnType columnType, int expectedSrid)
        => Normalize(wkb, columnType, expectedSrid, preserveDimensions: true);

    public static byte[] NormalizeTo2dWkb(byte[] wkb, SqlServerGeometryColumnType columnType, int? expectedSrid = null)
        => Normalize(wkb, columnType, expectedSrid, preserveDimensions: false);

    private static byte[] Normalize(
        byte[] wkb, SqlServerGeometryColumnType columnType, int? expectedSrid, bool preserveDimensions)
    {
        ArgumentNullException.ThrowIfNull(wkb);

        Geometry geometry;
        try
        {
            _reader ??= new WKBReader();
            geometry = _reader.Read(wkb);
        }
        catch (Exception ex) when (ex is ParseException or EndOfStreamException or ArgumentException or IndexOutOfRangeException)
        {
            // Leave malformed/short WKB alone; SQL Server will report a precise error.
            return wkb;
        }

        // STGeomFromWKB takes its SRID separately. Check the original value before stripping it.
        if (expectedSrid.HasValue && geometry.SRID > 0 && geometry.SRID != expectedSrid.Value)
        {
            throw new NotSupportedException(
                $"SQL Server cannot transform embedded geometry SRID {geometry.SRID} to layer SRID {expectedSrid.Value}.");
        }

        if (columnType == SqlServerGeometryColumnType.Geography)
        {
            geometry = RingOrientationNormalizer.Reorient(geometry, wantExteriorCcw: true) ?? geometry;
        }

        // Even a point or an already-oriented polygon may carry EWKB high bits. Always
        // re-encode filter dimensions as ISO offsets. Edits retain the 2D STAsBinary contract.
        var coordinates = preserveDimensions ? geometry.Coordinates : [];
        var hasZ = coordinates.Any(coordinate => !double.IsNaN(coordinate.Z));
        var hasM = coordinates.Any(coordinate => !double.IsNaN(coordinate.M));
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: hasZ, emitM: hasM);
        return writer.Write(geometry);
    }
}
