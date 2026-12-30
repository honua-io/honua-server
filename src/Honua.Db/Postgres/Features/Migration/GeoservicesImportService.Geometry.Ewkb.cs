// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Geometries;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoservicesImportService
{
    internal const string EmptyElevationRefusalMessage =
        "Feature geometry has an empty Z elevation ordinate (null, NaN, or missing), which is not supported.";

    internal readonly struct GeometryDimensions
    {
        public bool HasZ { get; init; }
        public bool HasM { get; init; }
    }

    // Converts a GeoServices JSON geometry to SRID-embedded EWKB matching the layer's Z/M dimensions.
    // Missing, null, or "NaN" M ordinates are stored as IEEE NaN; missing, null, or "NaN" Z
    // ordinates throw InvalidDataException so the caller can refuse the feature with a reason.
    internal static byte[]? ConvertGsrGeometryToEwkb(
        JsonElement geometry,
        GeometryDimensions dimensions,
        int srid)
    {
        var ntsGeometry = ReadGsrGeometryToNts(geometry, dimensions, srid);
        if (ntsGeometry is null)
        {
            return null;
        }

        return new GeometryWkbWriter
        {
            EmbedsSrid = true,
            WritesZ = dimensions.HasZ,
            WritesM = dimensions.HasM
        }.Write(ntsGeometry);
    }

    private static NtsGeometry? ReadGsrGeometryToNts(
        JsonElement geometry,
        GeometryDimensions dimensions,
        int srid)
    {
        try
        {
            if (IsEmptyPointGeometry(geometry))
            {
                return null;
            }

            var factory = new GeometryFactory(new PrecisionModel(), srid);
            return ReadShape(geometry, factory, dimensions);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Malformed/unrecognized geometry JSON returns null so the caller records
            // GeometryConversionFailed instead of aborting the whole import.
            return null;
        }
    }

    internal static bool IsEmptyPointGeometry(JsonElement geometry)
    {
        if (geometry.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var hasX = geometry.TryGetProperty("x", out var x);
        var hasY = geometry.TryGetProperty("y", out var y);
        if (!hasX && !hasY)
        {
            return false;
        }

        if (hasX && TryReadNaNOrNull(x))
        {
            return !hasY || TryReadNaNOrNull(y) || IsFiniteNumber(y);
        }

        return hasY && TryReadNaNOrNull(y) && (!hasX || IsFiniteNumber(x));
    }

    private static bool IsFiniteNumber(JsonElement element)
        => element.ValueKind == JsonValueKind.Number
           && element.TryGetDouble(out var value)
           && double.IsFinite(value);

    private static NtsGeometry? ReadShape(
        JsonElement geometry,
        GeometryFactory factory,
        GeometryDimensions dimensions)
    {
        if (geometry.TryGetProperty("x", out _) && geometry.TryGetProperty("y", out _))
        {
            return factory.CreatePoint(BuildPointCoordinate(geometry, dimensions));
        }

        var hasRings = geometry.TryGetProperty("rings", out var rings);
        var hasCurveRings = geometry.TryGetProperty("curveRings", out var curveRings);
        if (hasRings || hasCurveRings)
        {
            return BuildMultiPolygon(factory, (hasRings ? rings : null, hasCurveRings ? curveRings : null), dimensions);
        }

        if (geometry.TryGetProperty("paths", out var paths))
        {
            return CreateMultiLineString(factory, ReadPathsArray(paths, dimensions), dimensions);
        }

        if (geometry.TryGetProperty("curvePaths", out var curvePaths))
        {
            return CreateMultiLineString(factory, ReadCurveParts(curvePaths, dimensions, minLength: 2), dimensions);
        }

        if (geometry.TryGetProperty("points", out var points))
        {
            var coords = ReadCoordinateArray(points, dimensions);
            return factory.CreateMultiPointFromCoords(
                coords.Select(c => ToCoordinate(c, dimensions)).ToArray());
        }

        return null;
    }

    private static Coordinate BuildPointCoordinate(
        JsonElement geometry,
        GeometryDimensions dimensions)
    {
        var x = geometry.GetProperty("x").GetDouble();
        var y = geometry.GetProperty("y").GetDouble();
        var z = dimensions.HasZ ? ReadRequiredElevationProperty(geometry) : double.NaN;
        var m = dimensions.HasM ? ReadOptionalMeasureProperty(geometry) : double.NaN;
        return (dimensions.HasZ, dimensions.HasM) switch
        {
            (true, true) => new CoordinateZM(x, y, z, m),
            (true, false) => new CoordinateZ(x, y, z),
            (false, true) => new CoordinateM(x, y, m),
            _ => new Coordinate(x, y)
        };
    }

    private static double ReadRequiredElevationProperty(JsonElement geometry)
    {
        if (!geometry.TryGetProperty("z", out var zElement))
        {
            throw new InvalidDataException(EmptyElevationRefusalMessage);
        }

        return ReadRequiredElevation(zElement);
    }

    private static double ReadOptionalMeasureProperty(JsonElement geometry)
    {
        if (!geometry.TryGetProperty("m", out var mElement))
        {
            return double.NaN;
        }

        return ReadOptionalMeasure(mElement);
    }

    private static double ReadRequiredElevation(JsonElement element)
    {
        if (TryReadNaNOrNull(element))
        {
            throw new InvalidDataException(EmptyElevationRefusalMessage);
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value))
        {
            if (double.IsFinite(value))
            {
                return value;
            }

            throw new InvalidDataException(EmptyElevationRefusalMessage);
        }

        throw new FormatException("Non-numeric Z elevation ordinate.");
    }

    private static double ReadOptionalMeasure(JsonElement element)
    {
        if (TryReadNaNOrNull(element))
        {
            return double.NaN;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value) && double.IsFinite(value))
        {
            return value;
        }

        throw new FormatException("Non-numeric or infinite M measure ordinate.");
    }

    private static bool TryReadNaNOrNull(JsonElement element)
        => element.ValueKind == JsonValueKind.Null
           || (element.ValueKind == JsonValueKind.String
               && string.Equals(element.GetString(), "NaN", StringComparison.OrdinalIgnoreCase));

    private static double[] ExtractOrdinates(JsonElement coord, GeometryDimensions dimensions)
    {
        var x = coord[0].GetDouble();
        var y = coord[1].GetDouble();
        var length = 2 + (dimensions.HasZ ? 1 : 0) + (dimensions.HasM ? 1 : 0);
        var values = new double[length];
        values[0] = x;
        values[1] = y;

        var index = 2;
        if (dimensions.HasZ)
        {
            values[index] = coord.GetArrayLength() > index
                ? ReadRequiredElevation(coord[index])
                : throw new InvalidDataException(EmptyElevationRefusalMessage);
            index++;
        }

        if (dimensions.HasM)
        {
            values[index] = coord.GetArrayLength() > index
                ? ReadOptionalMeasure(coord[index])
                : double.NaN;
        }

        return values;
    }

    private static double[][] ReadCoordinateArray(JsonElement array, GeometryDimensions dimensions)
        => array.EnumerateArray()
            .Where(static coord => coord.GetArrayLength() >= 2)
            .Select(coord => ExtractOrdinates(coord, dimensions))
            .ToArray();

    private static double[][][] ReadPathsArray(JsonElement paths, GeometryDimensions dimensions)
        => paths.EnumerateArray()
            .Select(path => ReadCoordinateArray(path, dimensions))
            .Where(static path => path.Length >= 2)
            .ToArray();

    private static double[][][] ReadCurveParts(JsonElement parts, GeometryDimensions dimensions, int minLength)
    {
        var result = new List<double[][]>();
        foreach (var part in parts.EnumerateArray())
        {
            var densified = CurveGeometryConverter.Densify(part.EnumerateArray().ToArray());
            for (var i = 0; i < densified.Length; i++)
            {
                densified[i] = ProjectOrdinates(densified[i], dimensions);
            }

            if (densified.Length >= minLength)
            {
                result.Add(densified);
            }
        }

        return result.ToArray();
    }

    private static double[] ProjectOrdinates(double[] coord, GeometryDimensions dimensions)
    {
        var length = 2 + (dimensions.HasZ ? 1 : 0) + (dimensions.HasM ? 1 : 0);
        var values = new double[length];
        values[0] = coord[0];
        values[1] = coord[1];

        var index = 2;
        if (dimensions.HasZ)
        {
            if (coord.Length <= index || !double.IsFinite(coord[index]))
            {
                throw new InvalidDataException(EmptyElevationRefusalMessage);
            }

            values[index] = coord[index];
            index++;
        }

        if (dimensions.HasM)
        {
            values[index] = coord.Length > index && !double.IsNaN(coord[index])
                ? coord[index]
                : double.NaN;
        }

        return values;
    }

    private static MultiPolygon? BuildMultiPolygon(
        GeometryFactory factory,
        (JsonElement? Rings, JsonElement? CurveRings) sources,
        GeometryDimensions dimensions)
    {
        var extracted = new List<double[][]>();
        if (sources.Rings is { } linearRings)
        {
            foreach (var ring in linearRings.EnumerateArray())
            {
                extracted.Add(EnsureClosedRing(ReadCoordinateArray(ring, dimensions)));
            }
        }

        if (sources.CurveRings is { } curvedRings)
        {
            foreach (var ring in ReadCurveParts(curvedRings, dimensions, minLength: 0))
            {
                extracted.Add(EnsureClosedRing(ring));
            }
        }

        var validRings = extracted.Where(static ring => ring.Length >= 4).ToArray();
        if (validRings.Length == 0)
        {
            return factory.CreateMultiPolygon();
        }

        var polygons = ClassifyPolygonRings(validRings);
        if (polygons.Length == 0)
        {
            return null;
        }

        var ntsPolygons = polygons
            .Select(polygonRings => CreatePolygon(factory, polygonRings, dimensions))
            .ToArray();
        return factory.CreateMultiPolygon(ntsPolygons);
    }

    private static Polygon CreatePolygon(
        GeometryFactory factory,
        double[][][] rings,
        GeometryDimensions dimensions)
    {
        var shell = CreateLinearRing(factory, rings[0], dimensions);
        if (rings.Length == 1)
        {
            return factory.CreatePolygon(shell);
        }

        var holes = new LinearRing[rings.Length - 1];
        for (var i = 1; i < rings.Length; i++)
        {
            holes[i - 1] = CreateLinearRing(factory, rings[i], dimensions);
        }

        return factory.CreatePolygon(shell, holes);
    }

    private static LinearRing CreateLinearRing(
        GeometryFactory factory,
        double[][] ring,
        GeometryDimensions dimensions)
    {
        var coords = ring.Select(c => ToCoordinate(c, dimensions)).ToList();
        if (coords.Count > 0 && !coords[0].Equals2D(coords[^1]))
        {
            coords.Add(coords[0].Copy());
        }

        return factory.CreateLinearRing(coords.ToArray());
    }

    private static MultiLineString CreateMultiLineString(
        GeometryFactory factory,
        double[][][] lines,
        GeometryDimensions dimensions)
    {
        if (lines.Length == 0)
        {
            return factory.CreateMultiLineString();
        }

        return factory.CreateMultiLineString(
            lines.Select(line => factory.CreateLineString(
                line.Select(c => ToCoordinate(c, dimensions)).ToArray())).ToArray());
    }

    private static Coordinate ToCoordinate(double[] values, GeometryDimensions dimensions)
        => (dimensions.HasZ, dimensions.HasM) switch
        {
            (true, true) => new CoordinateZM(values[0], values[1], values[2], values[3]),
            (true, false) => new CoordinateZ(values[0], values[1], values[2]),
            (false, true) => new CoordinateM(values[0], values[1], values[2]),
            _ => new Coordinate(values[0], values[1])
        };
}
