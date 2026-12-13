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

    public static byte[] NormalizeToCcwExterior(byte[] wkb)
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
            // Leave malformed/short WKB alone; the geography parser will report a precise error.
            return wkb;
        }

        // Always re-serialize through WKBWriter so EWKB Z/M high-bit type words (e.g. 0xC0000001)
        // are normalized to ISO WKB (e.g. 3001) even for non-polygonal or already-CCW geometries.
        var oriented = RingOrientationNormalizer.Reorient(geometry, wantExteriorCcw: true) ?? geometry;

        var coordinates = oriented.Coordinates;
        var hasZ = coordinates.Any(coordinate => !double.IsNaN(coordinate.Z));
        var hasM = coordinates.Any(coordinate => !double.IsNaN(coordinate.M));
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: hasZ, emitM: hasM);
        return writer.Write(oriented);
    }

    public static byte[] NormalizeToPlainWkb(byte[] wkb)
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
            // Leave malformed/short WKB alone; the geometry parser will report a precise error.
            return wkb;
        }

        var coordinates = geometry.Coordinates;
        var hasZ = coordinates.Any(coordinate => !double.IsNaN(coordinate.Z));
        var hasM = coordinates.Any(coordinate => !double.IsNaN(coordinate.M));
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: hasZ, emitM: hasM);
        return writer.Write(geometry);
    }

    public static byte[] NormalizeTo2dWkb(byte[] wkb, SqlServerGeometryColumnType columnType)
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

        if (columnType == SqlServerGeometryColumnType.Geography)
        {
            geometry = RingOrientationNormalizer.Reorient(geometry, wantExteriorCcw: true) ?? geometry;
        }

        // SQL Server STGeomFromWKB only accepts 2D OGC WKB (type codes 1-7), matching STAsBinary().
        var writer = new WKBWriter(ByteOrder.LittleEndian, handleSRID: false, emitZ: false, emitM: false);
        return writer.Write(geometry);
    }
}
