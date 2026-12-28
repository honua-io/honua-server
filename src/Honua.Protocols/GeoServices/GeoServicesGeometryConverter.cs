// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Protocols.GeoServices;

internal static partial class GeoServicesGeometryConverter
{
    internal const int DefaultMaxCurveVertices = 50_000;

    // A curve-expansion budget above the inclusive maximum is clamped so a caller cannot reintroduce unbounded densification.
    internal const int AbsoluteMaxCurveVertices = 100_000;

    internal readonly record struct FastPointGeometry(
        double X,
        double Y,
        double? Z,
        double? M,
        bool HasZ,
        bool HasM);

    public static GeoServicesGeometry? ConvertWkbToGeoServicesGeometry(
        byte[]? wkbGeometry,
        int? srid = null,
        Honua.Core.Configuration.GeometryLimits? geometryLimits = null,
        bool includeZ = true,
        bool includeM = true)
    {
        if (TryConvertFastPointWkb(wkbGeometry, srid, geometryLimits, includeZ, includeM, out var fastGeometry))
        {
            return fastGeometry;
        }

        if (wkbGeometry == null || wkbGeometry.Length == 0)
            return null;

        var reader = WkbReaderCache.Get();
        Geometry geometry;

        try
        {
            geometry = reader.Read(wkbGeometry);
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            return null;
        }

        if (geometry == null || geometry.IsEmpty)
        {
            return null;
        }

        if (geometryLimits != null)
        {
            geometry = GeometryOutputProcessor.ApplyGeoServicesLimitsInPlace(geometry, geometryLimits) ?? geometry;
        }

        if (!includeZ || !includeM)
        {
            geometry = GeometryOutputProcessor.ApplyDimensionFilterInPlace(geometry, includeZ, includeM);
        }

        if (srid.HasValue)
        {
            geometry.SRID = srid.Value;
        }

        var spatialReference = srid.HasValue && srid.Value > 0
            ? new GeoServicesSpatialReference { Wkid = srid.Value, LatestWkid = srid.Value }
            : null;

        return ConvertGeometryToGeoServicesGeometry(geometry, spatialReference);
    }

    internal static GeoServicesGeometry? ConvertWkbToGeoServicesCentroid(
        byte[]? wkbGeometry,
        int? srid = null,
        Honua.Core.Configuration.GeometryLimits? geometryLimits = null)
    {
        if (wkbGeometry == null || wkbGeometry.Length == 0)
        {
            return null;
        }

        var reader = WkbReaderCache.Get();
        Geometry geometry;

        try
        {
            geometry = reader.Read(wkbGeometry);
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            return null;
        }

        if (geometry is not (Polygon or MultiPolygon) || geometry.IsEmpty)
        {
            return null;
        }

        var centroid = geometry.Centroid;
        if (centroid == null || centroid.IsEmpty)
        {
            return null;
        }

        if (geometryLimits != null &&
            GeometryOutputProcessor.ApplyGeoServicesLimitsInPlace(centroid, geometryLimits) is Point limitedCentroid)
        {
            centroid = limitedCentroid;
        }

        if (srid.HasValue)
        {
            centroid.SRID = srid.Value;
        }

        return ConvertGeometryToGeoServicesGeometry(centroid, CreateSpatialReference(srid));
    }

    internal static bool TryWriteWkbAsGeoServicesGeometry(
        Utf8JsonWriter writer,
        byte[]? wkbGeometry,
        int? srid = null,
        Honua.Core.Configuration.GeometryLimits? geometryLimits = null,
        bool includeZ = true,
        bool includeM = true)
    {
        if (!TryReadFastPointGeometry(wkbGeometry, geometryLimits, includeZ, includeM, out var point))
        {
            return false;
        }

        WritePointGeometry(writer, point, srid);
        return true;
    }

    internal static (bool HasZ, bool HasM) DetectWkbDimensions(byte[]? wkbGeometry)
    {
        if (wkbGeometry is not { Length: >= 5 })
        {
            return (false, false);
        }

        var isLittleEndian = wkbGeometry[0] == 1;
        if (!isLittleEndian && wkbGeometry[0] != 0)
        {
            return (false, false);
        }

        var rawType = isLittleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(wkbGeometry.AsSpan(1, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(wkbGeometry.AsSpan(1, 4));
        var hasEwkbZ = (rawType & 0x8000_0000u) != 0;
        var hasEwkbM = (rawType & 0x4000_0000u) != 0;
        var isoRange = (rawType & 0x0FFF_FFFFu) % 10_000u;
        var hasZ = hasEwkbZ || (isoRange is >= 1000u and < 2000u) || isoRange >= 3000u;
        var hasM = hasEwkbM || isoRange >= 2000u;
        return (hasZ, hasM);
    }

    internal static int ResolveCurveVertexBudget(int? configuredVertices)
    {
        if (configuredVertices is null or <= 0)
        {
            return DefaultMaxCurveVertices;
        }

        return Math.Min(configuredVertices.Value, AbsoluteMaxCurveVertices);
    }

    internal static int ResolveEditCurveVertexBudget(int? geometryMaxVertices, int? validationMaxVertices)
    {
        var geometryBudget = ResolveCurveVertexBudget(geometryMaxVertices);
        if (validationMaxVertices is null or <= 0)
        {
            return geometryBudget;
        }

        return Math.Min(geometryBudget, validationMaxVertices.Value);
    }

    internal static int ResolveConfiguredCurveVertexBudget(IServiceProvider? services)
        => ResolveCurveVertexBudget(
            services?.GetService<IOptions<LimitsOptions>>()?.Value.Geometry.MaxVerticesPerGeometry);

    internal static int ResolveConfiguredEditCurveVertexBudget(IServiceProvider? services)
    {
        var limits = services?.GetService<IOptions<LimitsOptions>>()?.Value;
        if (limits is null)
        {
            return DefaultMaxCurveVertices;
        }

        return ResolveEditCurveVertexBudget(
            limits.Geometry.MaxVerticesPerGeometry,
            limits.Validation.MaxVertices);
    }

    public static byte[] ConvertGeoServicesGeometryToWkb(
        GeoServicesGeometry geometry,
        int? srid = null,
        int? maxCurveVertices = null)
        => WriteWkb(ConvertGeoServicesGeometryToNts(geometry, srid, maxCurveVertices));

    public static Geometry ConvertGeoServicesGeometryToNts(
        GeoServicesGeometry geometry,
        int? srid = null,
        int? maxCurveVertices = null)
        => ConvertWithinBudget(geometry, srid, new GeometryConversionBudget(maxCurveVertices));

    internal static Geometry ConvertWithinBudget(GeoServicesGeometry geometry, int? srid, GeometryConversionBudget budget)
    {
        ArgumentNullException.ThrowIfNull(geometry);

        // True curves (curvePaths/curveRings) are densified into linear paths/rings up front so the
        // rest of the pipeline only ever deals with linear geometry. NTS/WKB cannot represent a true
        // curve, so densification is the storage representation (storage-linearization
        // limitation documented on CurveGeometryConverter). The budget is the caller-supplied
        // configured limit, not a second hard-coded cap below that limit.
        if (HasTrueCurves(geometry))
        {
            geometry = DensifyCurves(geometry, ResolveCurveVertexBudget(budget.MaxCurveVertices));
        }

        if (IsEmptyGeometry(geometry))
        {
            throw new ArgumentException(UnsupportedGeometryMessage);
        }

        var targetSrid = srid
            ?? geometry.SpatialReference?.Wkid
            ?? geometry.SpatialReference?.LatestWkid;

        var factory = NtsGeometryServices.Instance.CreateGeometryFactory(targetSrid ?? 0);
        var ntsGeometry = CreateGeometryFromGeoServices(geometry, factory, budget.RingCoverage)
            ?? throw new ArgumentException(UnsupportedGeometryMessage);

        ValidateFiniteCoordinates(ntsGeometry);

        if (targetSrid.HasValue)
        {
            ntsGeometry.SRID = targetSrid.Value;
            if (IsGeographicSrid(targetSrid.Value))
            {
                ValidateGeographicCoordinateRange(ntsGeometry, targetSrid.Value);
            }
        }

        return ntsGeometry;
    }

    public static byte[] WriteWkb(Geometry ntsGeometry)
    {
        ArgumentNullException.ThrowIfNull(ntsGeometry);
        ValidateFiniteCoordinates(ntsGeometry);
        if (ntsGeometry.SRID > 0 && IsGeographicSrid(ntsGeometry.SRID))
        {
            ValidateGeographicCoordinateRange(ntsGeometry, ntsGeometry.SRID);
        }

        var (hasZ, hasM) = GetHasZandM(ntsGeometry);
        var writer = new GeometryWkbWriter { EmbedsSrid = ntsGeometry.SRID > 0, WritesZ = hasZ, WritesM = hasM };
        return writer.Write(ntsGeometry);
    }

    private static Geometry? CreateGeometryFromGeoServices(
        GeoServicesGeometry geometry,
        GeometryFactory factory,
        RingCoverageTester ringCoverage)
    {
        if (geometry.Xmin.HasValue && geometry.Ymin.HasValue &&
            geometry.Xmax.HasValue && geometry.Ymax.HasValue)
        {
            return CreateEnvelopeGeometry(
                factory,
                geometry.Xmin.Value,
                geometry.Ymin.Value,
                geometry.Xmax.Value,
                geometry.Ymax.Value);
        }

        if (geometry.X.HasValue && geometry.Y.HasValue)
        {
            var ordinates = new List<double>(4) { geometry.X.Value, geometry.Y.Value };
            var hasZ = geometry.HasZ || geometry.Z.HasValue;
            var hasM = geometry.HasM || geometry.M.HasValue;

            if (hasZ && geometry.Z.HasValue)
            {
                ordinates.Add(geometry.Z.Value);
            }

            if (hasM && geometry.M.HasValue)
            {
                ordinates.Add(geometry.M.Value);
            }

            return factory.CreatePoint(CreateCoordinate(ordinates.ToArray(), hasZ, hasM));
        }

        if (geometry.Points is not null)
        {
            if (geometry.Points.Length == 0)
            {
                throw new ArgumentException("No valid points found in multipoint geometry");
            }

            var points = geometry.Points
                .Where(point => point is { Length: >= 2 })
                .Select(point => factory.CreatePoint(CreateCoordinate(point, geometry.HasZ, geometry.HasM)))
                .ToArray();

            if (points.Length == 0)
            {
                throw new ArgumentException("No valid points found in multipoint geometry");
            }

            return factory.CreateMultiPoint(points);
        }

        if (geometry.Paths is not null)
        {
            if (geometry.Paths.Length == 0)
            {
                throw new ArgumentException("No valid paths found in linestring geometry");
            }

            var lineStrings = geometry.Paths
                .Select(path => FilterValidPoints(path))
                .Select(path => CreateCoordinates(path, geometry.HasZ, geometry.HasM))
                .Where(coords => coords.Length >= 2)
                .Select(coords => factory.CreateLineString(coords))
                .ToArray();

            if (lineStrings.Length == 0)
            {
                throw new ArgumentException("No valid paths found in linestring geometry");
            }

            return lineStrings.Length == 1 ? lineStrings[0] : factory.CreateMultiLineString(lineStrings);
        }

        if (geometry.Rings is not null)
        {
            if (geometry.Rings.Length == 0)
            {
                throw new ArgumentException("No valid rings found in polygon geometry");
            }

            return CreatePolygonalGeometry(geometry, factory, ringCoverage);
        }

        return null;
    }

    private static Geometry CreateEnvelopeGeometry(
        GeometryFactory factory,
        double minX,
        double minY,
        double maxX,
        double maxY)
    {
        if (!double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY))
        {
            throw new ArgumentException("Envelope coordinates must be finite.");
        }

        if (IsGeographicSrid(factory.SRID)
            && GeographicEnvelope.TryNormalize(minX, minY, maxX, maxY, out var parts, out _))
        {
            if (parts.CrossesAntimeridian)
            {
                var eastHemisphere = CreateEnvelopePolygon(factory, parts.West, parts.South, 180.0, parts.North);
                var westHemisphere = CreateEnvelopePolygon(factory, -180.0, parts.South, parts.East, parts.North);
                return factory.CreateMultiPolygon([eastHemisphere, westHemisphere]);
            }

            return CreateEnvelopePolygon(factory, parts.West, parts.South, parts.East, parts.North);
        }

        return factory.ToGeometry(new Envelope(minX, maxX, minY, maxY));
    }

    private static Polygon CreateEnvelopePolygon(
        GeometryFactory factory,
        double minX,
        double minY,
        double maxX,
        double maxY)
    {
        return factory.CreatePolygon(
            [
                new Coordinate(minX, minY),
                new Coordinate(maxX, minY),
                new Coordinate(maxX, maxY),
                new Coordinate(minX, maxY),
                new Coordinate(minX, minY)
            ]);
    }

    private static bool IsGeographicSrid(int srid)
        => SpatialReference.Create(srid).IsGeographic;

    private static void ValidateFiniteCoordinates(Geometry geometry)
    {
        if (!FiniteCoordinateValidator.HasOnlyFiniteCoordinates(geometry))
        {
            throw new ArgumentException("Geometry contains non-finite coordinates.");
        }
    }

    // Rejects geographic geometries with coordinates outside the WGS84/geodetic bounds.
    // PostGIS silently normalizes out-of-range values which masks client bugs and can
    // produce topologically invalid geometries after downstream transformation.
    private static void ValidateGeographicCoordinateRange(Geometry geometry, int srid)
    {
        var outOfRange = geometry.Coordinates.FirstOrDefault(coord =>
            !(coord.X >= -180.0 && coord.X <= 180.0 && coord.Y >= -90.0 && coord.Y <= 90.0));
        if (outOfRange != null)
        {
            throw new ArgumentException(
                $"Coordinate ({outOfRange.X.ToString("G17", System.Globalization.CultureInfo.InvariantCulture)}, "
                + $"{outOfRange.Y.ToString("G17", System.Globalization.CultureInfo.InvariantCulture)}) "
                + $"is outside the valid range for geographic CRS EPSG:{srid} "
                + "(longitude -180..180, latitude -90..90).");
        }
    }

    private static Coordinate CreateCoordinate(double[] ordinates, bool? hasZ = null, bool? hasM = null)
    {
        if (!double.IsFinite(ordinates[0]) || !double.IsFinite(ordinates[1]))
        {
            throw new ArgumentException("Geometry contains non-finite coordinates.");
        }

        for (var i = 2; i < ordinates.Length && i < 4; i++)
        {
            if (double.IsInfinity(ordinates[i]))
            {
                throw new ArgumentException("Geometry contains non-finite coordinates.");
            }
        }

        if (hasZ == true && hasM == true)
        {
            if (ordinates.Length >= 4)
            {
                return new CoordinateZM(ordinates[0], ordinates[1], ordinates[2], ordinates[3]);
            }

            if (ordinates.Length >= 3)
            {
                return new CoordinateZ(ordinates[0], ordinates[1], ordinates[2]);
            }
        }

        if (hasZ == true && hasM != true)
        {
            if (ordinates.Length >= 3)
            {
                return new CoordinateZ(ordinates[0], ordinates[1], ordinates[2]);
            }

            return new Coordinate(ordinates[0], ordinates[1]);
        }

        if (hasM == true && hasZ != true)
        {
            if (ordinates.Length >= 3)
            {
                return new CoordinateM(ordinates[0], ordinates[1], ordinates[2]);
            }

            return new Coordinate(ordinates[0], ordinates[1]);
        }

        if (ordinates.Length > 3)
        {
            return new CoordinateZM(ordinates[0], ordinates[1], ordinates[2], ordinates[3]);
        }

        if (ordinates.Length > 2)
        {
            return new CoordinateZ(ordinates[0], ordinates[1], ordinates[2]);
        }

        return new Coordinate(ordinates[0], ordinates[1]);
    }

    private static Coordinate[] CreateCoordinates(double[][] points, bool? hasZ = null, bool? hasM = null)
    {
        var coords = new Coordinate[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            coords[i] = CreateCoordinate(points[i], hasZ, hasM);
        }

        return coords;
    }

    private static Geometry CreatePolygonalGeometry(
        GeoServicesGeometry geometry,
        GeometryFactory factory,
        RingCoverageTester ringCoverage)
    {
        var shells = new List<LinearRing>();
        var holes = new List<LinearRing>();
        var maxShellArea = 0.0;
        var maxHoleArea = 0.0;
        var validRingCount = 0;

        foreach (var validRing in geometry.Rings!.Select(ring => FilterValidPoints(ring)))
        {
            if (validRing.Length < 3)
            {
                continue;
            }

            var coords = CreateCoordinates(RingClosure.Close(validRing), geometry.HasZ, geometry.HasM);
            if (coords.Length < 4)
            {
                continue;
            }

            var linearRing = factory.CreateLinearRing(coords);
            var ringArea = Area.OfRing(coords);
            validRingCount++;

            if (Orientation.IsCCW(coords))
            {
                holes.Add(linearRing);
                maxHoleArea = Math.Max(maxHoleArea, ringArea);
            }
            else
            {
                shells.Add(linearRing);
                maxShellArea = Math.Max(maxShellArea, ringArea);
            }
        }

        if (validRingCount == 0)
        {
            throw new ArgumentException("No valid rings found in polygon geometry");
        }

        if (shells.Count == 0)
        {
            shells.AddRange(holes);
            holes.Clear();
        }

        var (resolvedShells, holeAssignments) = AssignPolygonRings(
            (shells, holes),
            (maxShellArea, maxHoleArea),
            (factory, ringCoverage));

        var polygons = resolvedShells.Select(shell =>
        {
            holeAssignments.TryGetValue(shell, out var assigned);
            return factory.CreatePolygon(shell, assigned?.ToArray() ?? Array.Empty<LinearRing>());
        }).ToArray();

        return polygons.Length == 1 ? polygons[0] : factory.CreateMultiPolygon(polygons);
    }

    private static (List<LinearRing> Shells, Dictionary<LinearRing, List<LinearRing>> HoleAssignments) AssignPolygonRings(
        (List<LinearRing> Shells, List<LinearRing> Holes) rings,
        (double MaxShellArea, double MaxHoleArea) maxAreas,
        (GeometryFactory Factory, RingCoverageTester RingCoverage) context)
    {
        if (rings.Holes.Count == 0 && rings.Shells.Count <= 1)
        {
            return (rings.Shells, new Dictionary<LinearRing, List<LinearRing>>(ReferenceEqualityComparer.Instance));
        }

        if (rings.Holes.Count > 0 && maxAreas.MaxHoleArea > maxAreas.MaxShellArea)
        {
            var reversedLookup = new ShellContainmentLookup(rings.Holes, context.Factory, context.RingCoverage);
            if (reversedLookup.CoversAnySmallerRing(rings.Shells))
            {
                reversedLookup.AssignHoles(rings.Shells);
                return (rings.Holes, reversedLookup.Assignments);
            }
        }

        var lookup = new ShellContainmentLookup(rings.Shells, context.Factory, context.RingCoverage);
        lookup.AssignHoles(rings.Holes);
        if (rings.Holes.Count == 0 && rings.Shells.Count > 1)
        {
            lookup.NestSameOrientationShells();
        }

        return (rings.Shells, lookup.Assignments);
    }

    private static double[][] FilterValidPoints(double[][]? points)
    {
        if (points == null || points.Length == 0)
        {
            return Array.Empty<double[]>();
        }

        var valid = points.Where(static point => point is { Length: >= 2 }).ToArray();
        return valid.Length == points.Length ? points : valid;
    }

    private static GeoServicesGeometry? ConvertGeometryToGeoServicesGeometry(Geometry geometry, GeoServicesSpatialReference? spatialReference)
    {
        return geometry switch
        {
            Point point => ConvertPoint(point, spatialReference),
            MultiPoint multiPoint => ConvertMultiPoint(multiPoint, spatialReference),
            LineString lineString => ConvertLineString(lineString, spatialReference),
            MultiLineString multiLineString => ConvertMultiLineString(multiLineString, spatialReference),
            Polygon polygon => ConvertPolygon(polygon, spatialReference),
            MultiPolygon multiPolygon => ConvertMultiPolygon(multiPolygon, spatialReference),
            GeometryCollection collection => ConvertGeometryCollection(collection, spatialReference),
            _ => null
        };
    }

    private static GeoServicesGeometry ConvertPoint(Point point, GeoServicesSpatialReference? spatialReference)
    {
        var sequence = point.CoordinateSequence;
        var (hasZ, hasM) = GetHasZandM(point);
        var (z, m) = GetZandM(sequence, 0);

        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            X = point.X,
            Y = point.Y,
            Z = z,
            M = m,
            SpatialReference = spatialReference
        };
    }

    private static bool TryConvertFastPointWkb(
        byte[]? wkbGeometry,
        int? srid,
        Honua.Core.Configuration.GeometryLimits? geometryLimits,
        bool includeZ,
        bool includeM,
        out GeoServicesGeometry? geometry)
    {
        geometry = null;
        if (!TryReadFastPointGeometry(wkbGeometry, geometryLimits, includeZ, includeM, out var point))
        {
            return false;
        }

        geometry = new GeoServicesGeometry
        {
            HasZ = point.HasZ,
            HasM = point.HasM,
            X = point.X,
            Y = point.Y,
            Z = point.Z,
            M = point.M,
            SpatialReference = CreateSpatialReference(srid)
        };
        return true;
    }

    internal static bool TryReadFastPointGeometry(
        byte[]? wkbGeometry,
        Honua.Core.Configuration.GeometryLimits? geometryLimits,
        bool includeZ,
        bool includeM,
        out FastPointGeometry point)
    {
        point = default;

        if (wkbGeometry is null || wkbGeometry.Length < 1 + 4 + 16)
        {
            return false;
        }

        var span = wkbGeometry.AsSpan();
        var byteOrder = span[0];
        if (byteOrder is not 0 and not 1)
        {
            return false;
        }

        var littleEndian = byteOrder == 1;
        var rawType = ReadInt32(span.Slice(1, 4), littleEndian);

        var hasSrid = (rawType & 0x20000000) != 0;
        var hasZ = (rawType & unchecked((int)0x80000000)) != 0;
        var hasM = (rawType & 0x40000000) != 0;

        var geometryType = rawType & 0xFFFF;
        if (geometryType >= 3000 && geometryType < 4000)
        {
            hasZ = true;
            hasM = true;
            geometryType -= 3000;
        }
        else if (geometryType >= 2000 && geometryType < 3000)
        {
            hasM = true;
            geometryType -= 2000;
        }
        else if (geometryType >= 1000 && geometryType < 2000)
        {
            hasZ = true;
            geometryType -= 1000;
        }

        if (geometryType != 1)
        {
            return false;
        }

        var offset = 5;
        if (hasSrid)
        {
            if (span.Length < offset + 4)
            {
                return false;
            }

            offset += 4;
        }

        var dimensions = 2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0);
        if (span.Length < offset + dimensions * 8)
        {
            return false;
        }

        var x = ReadDouble(span.Slice(offset, 8), littleEndian);
        var y = ReadDouble(span.Slice(offset + 8, 8), littleEndian);
        offset += 16;

        if (double.IsNaN(x) || double.IsNaN(y))
        {
            return false;
        }

        double? z = null;
        if (hasZ)
        {
            var zValue = ReadDouble(span.Slice(offset, 8), littleEndian);
            offset += 8;
            if (!double.IsNaN(zValue))
            {
                z = zValue;
            }
        }

        double? m = null;
        if (hasM)
        {
            var mValue = ReadDouble(span.Slice(offset, 8), littleEndian);
            if (!double.IsNaN(mValue))
            {
                m = mValue;
            }
        }

        if (!includeZ)
        {
            z = null;
        }

        if (!includeM)
        {
            m = null;
        }

        if (geometryLimits?.MaxCoordinatePrecision is >= 0 and var precision)
        {
            x = RoundCoordinate(x, precision);
            y = RoundCoordinate(y, precision);
        }

        point = new FastPointGeometry(
            x,
            y,
            z,
            m,
            z.HasValue,
            m.HasValue);
        return true;
    }

    private static void WritePointGeometry(Utf8JsonWriter writer, FastPointGeometry point, int? srid)
    {
        writer.WriteStartObject();

        if (point.HasZ)
        {
            writer.WriteBoolean("hasZ", true);
        }

        if (point.HasM)
        {
            writer.WriteBoolean("hasM", true);
        }

        writer.WriteNumber("x", point.X);
        writer.WriteNumber("y", point.Y);

        if (point.Z.HasValue)
        {
            writer.WriteNumber("z", point.Z.Value);
        }

        if (point.M.HasValue)
        {
            writer.WriteNumber("m", point.M.Value);
        }

        if (CreateSpatialReference(srid) is { } spatialReference)
        {
            writer.WriteStartObject("spatialReference");
            writer.WriteNumber("wkid", spatialReference.Wkid!.Value);
            writer.WriteNumber("latestWkid", (spatialReference.LatestWkid ?? spatialReference.Wkid)!.Value);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    internal static GeoServicesSpatialReference? CreateSpatialReference(int? srid)
        => srid.HasValue && srid.Value > 0
            ? new GeoServicesSpatialReference { Wkid = srid.Value, LatestWkid = srid.Value }
            : null;

    private static int ReadInt32(ReadOnlySpan<byte> span, bool littleEndian)
        => littleEndian
            ? BinaryPrimitives.ReadInt32LittleEndian(span)
            : BinaryPrimitives.ReadInt32BigEndian(span);

    private static double ReadDouble(ReadOnlySpan<byte> span, bool littleEndian)
        => littleEndian
            ? BinaryPrimitives.ReadDoubleLittleEndian(span)
            : BinaryPrimitives.ReadDoubleBigEndian(span);

    private static double RoundCoordinate(double value, int precision)
        => Math.Round(value, Math.Clamp(precision, 0, 15), MidpointRounding.AwayFromZero);

    private static GeoServicesGeometry ConvertMultiPoint(MultiPoint multiPoint, GeoServicesSpatialReference? spatialReference)
    {
        var (hasZ, hasM) = GetHasZandM(multiPoint);
        var points = new double[multiPoint.NumGeometries][];
        for (var i = 0; i < multiPoint.NumGeometries; i++)
        {
            var point = (Point)multiPoint.GetGeometryN(i);
            points[i] = BuildCoordinateArray(point.CoordinateSequence, 0, hasZ, hasM);
        }

        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            Points = points,
            SpatialReference = spatialReference
        };
    }

    private static GeoServicesGeometry ConvertLineString(LineString lineString, GeoServicesSpatialReference? spatialReference)
    {
        var (hasZ, hasM) = GetHasZandM(lineString);
        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            Paths = [BuildLineCoordinates(lineString, hasZ, hasM)],
            SpatialReference = spatialReference
        };
    }

    private static GeoServicesGeometry ConvertMultiLineString(MultiLineString multiLineString, GeoServicesSpatialReference? spatialReference)
    {
        var (hasZ, hasM) = GetHasZandM(multiLineString);
        var paths = new double[multiLineString.NumGeometries][][];
        for (var i = 0; i < multiLineString.NumGeometries; i++)
        {
            paths[i] = BuildLineCoordinates((LineString)multiLineString.GetGeometryN(i), hasZ, hasM);
        }

        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            Paths = paths,
            SpatialReference = spatialReference
        };
    }

    private static GeoServicesGeometry ConvertPolygon(Polygon polygon, GeoServicesSpatialReference? spatialReference)
    {
        var (hasZ, hasM) = GetHasZandM(polygon);
        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            Rings = BuildPolygonRings(polygon, hasZ, hasM),
            SpatialReference = spatialReference
        };
    }

    private static GeoServicesGeometry ConvertMultiPolygon(MultiPolygon multiPolygon, GeoServicesSpatialReference? spatialReference)
    {
        var (hasZ, hasM) = GetHasZandM(multiPolygon);
        var rings = new List<double[][]>();
        for (var i = 0; i < multiPolygon.NumGeometries; i++)
        {
            var polygon = (Polygon)multiPolygon.GetGeometryN(i);
            rings.AddRange(BuildPolygonRings(polygon, hasZ, hasM));
        }

        return new GeoServicesGeometry
        {
            HasZ = hasZ,
            HasM = hasM,
            Rings = rings.ToArray(),
            SpatialReference = spatialReference
        };
    }

    // Mixed geometry types cannot be represented in GeoServices JSON; the null leaves the
    // feature its attributes without a geometry.
    private static GeoServicesGeometry? ConvertGeometryCollection(GeometryCollection collection, GeoServicesSpatialReference? spatialReference)
        => HomogeneousCollection.Collapse(collection) switch
        {
            MultiPolygon multiPolygon => ConvertMultiPolygon(multiPolygon, spatialReference),
            MultiLineString multiLineString => ConvertMultiLineString(multiLineString, spatialReference),
            MultiPoint multiPoint => ConvertMultiPoint(multiPoint, spatialReference),
            _ => null
        };

    private static double[][][] BuildPolygonRings(Polygon polygon, bool hasZ, bool hasM)
    {
        var rings = new double[1 + polygon.NumInteriorRings][][];
        var count = 0;

        if (polygon.ExteriorRing != null && !polygon.ExteriorRing.IsEmpty)
        {
            rings[count++] = BuildRingCoordinates(polygon.ExteriorRing, clockwise: true, hasZ, hasM);
        }

        for (var i = 0; i < polygon.NumInteriorRings; i++)
        {
            var interiorRing = polygon.GetInteriorRingN(i);
            if (interiorRing != null && !interiorRing.IsEmpty)
            {
                rings[count++] = BuildRingCoordinates(interiorRing, clockwise: false, hasZ, hasM);
            }
        }

        return count == rings.Length ? rings : rings[..count];
    }

    private static double[][] BuildRingCoordinates(LineString ring, bool clockwise, bool hasZ, bool hasM)
    {
        var coords = BuildLineCoordinates(ring, hasZ, hasM);
        if (coords.Length < 4)
        {
            return coords;
        }

        var isCcw = Orientation.IsCCW(ring.CoordinateSequence);
        if (clockwise == isCcw)
        {
            Array.Reverse(coords);
        }

        return coords;
    }

    private static double[][] BuildLineCoordinates(LineString lineString, bool hasZ, bool hasM)
    {
        var sequence = lineString.CoordinateSequence;
        var coords = new double[sequence.Count][];
        for (var i = 0; i < sequence.Count; i++)
        {
            coords[i] = BuildCoordinateArray(sequence, i, hasZ, hasM);
        }

        return coords;
    }

    private static (double? z, double? m) GetZandM(CoordinateSequence sequence, int index)
    {
        double? z = null;
        double? m = null;

        var zValue = sequence.GetOrdinate(index, Ordinate.Z);
        if (!double.IsNaN(zValue))
        {
            z = zValue;
        }

        var mValue = sequence.GetOrdinate(index, Ordinate.M);
        if (!double.IsNaN(mValue))
        {
            m = mValue;
        }

        return (z, m);
    }

    private static (bool hasZ, bool hasM) GetHasZandM(Geometry geometry)
    {
        return Honua.Infrastructure.Services.GeometryService.DetectZMFromGeometry(geometry);
    }

    private static bool IsEmptyGeometry(GeoServicesGeometry geometry)
    {
        return !geometry.X.HasValue &&
            !geometry.Y.HasValue &&
            !geometry.Xmin.HasValue &&
            !geometry.Ymin.HasValue &&
            !geometry.Xmax.HasValue &&
            !geometry.Ymax.HasValue &&
            geometry.Points is null &&
            geometry.Paths is null &&
            geometry.Rings is null;
    }

    private const string UnsupportedGeometryMessage =
        "Invalid GeoServices JSON geometry format. Supported types: Point (x, y), Polygon (rings), LineString (paths), MultiPoint (points), Envelope (xmin, ymin, xmax, ymax)";

    // Z and M slots follow hasZ and hasM, so a ZM vertex whose Z is NaN keeps that slot and its M is not read back as the elevation.
    private static double[] BuildCoordinateArray(CoordinateSequence sequence, int index, bool hasZ, bool hasM)
    {
        var values = new double[2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0)];
        values[0] = sequence.GetX(index);
        values[1] = sequence.GetY(index);
        if (hasZ)
        {
            values[2] = sequence.GetOrdinate(index, Ordinate.Z);
        }

        if (hasM)
        {
            values[hasZ ? 3 : 2] = sequence.GetOrdinate(index, Ordinate.M);
        }

        return values;
    }

}
