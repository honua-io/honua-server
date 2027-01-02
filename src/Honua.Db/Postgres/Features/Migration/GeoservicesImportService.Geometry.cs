// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Json;
using Honua.Core.Geometries;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoservicesImportService
{
    private static readonly string[] NestedCoordinatePropertyNames = ["rings", "paths"];

    internal static string? ConvertEsriGeometryToGeoJson(JsonElement geometry)
        => ConvertEsriGeometryToGeoJsonWithLayerDimensions(geometry, null, null);

    private static string? ConvertEsriGeometryToGeoJsonWithLayerDimensions(
        JsonElement geometry,
        bool? layerHasZ,
        bool? layerHasM)
    {
        // GSR JSON geometry format is similar to GeoJSON but not identical
        // This converts common geometry types to GeoJSON
        try
        {
            // GSR geometries carry explicit hasZ/hasM flags. When hasZ is false (or
            // omitted while hasM is true), the third ordinate in each coordinate is M,
            // NOT Z — so we must not promote it to GeoJSON Z. When both flags are absent
            // (older/partial payloads), treat index 2 as Z.
            var hasExplicitZ = geometry.TryGetProperty("hasZ", out var hasZFlag);
            var hasExplicitM = geometry.TryGetProperty("hasM", out var hasMFlag);
            var isExplicitMOnly = hasExplicitM && hasMFlag.ValueKind == JsonValueKind.True &&
                (!hasExplicitZ || hasZFlag.ValueKind != JsonValueKind.True);
            var coordsCarryZ = layerHasZ ?? (!isExplicitMOnly && (!hasExplicitZ || hasZFlag.ValueKind != JsonValueKind.False));
            var coordsCarryM = layerHasM ?? (hasExplicitM && hasMFlag.ValueKind == JsonValueKind.True);
            var retainArrayM = layerHasM == true;

            if (geometry.TryGetProperty("x", out var x) && geometry.TryGetProperty("y", out var y))
            {
                // Point. Carry the optional Z so elevation-enabled GeoServices REST
                // points round-trip instead of being silently flattened to 2D.
                double? z = geometry.TryGetProperty("z", out var zElement)
                    && zElement.ValueKind == JsonValueKind.Number
                    ? zElement.GetDouble()
                    : null;
                double? m = geometry.TryGetProperty("m", out var mElement)
                    && mElement.ValueKind == JsonValueKind.Number
                    ? mElement.GetDouble()
                    : null;
                return BuildPointGeoJson(x.GetDouble(), y.GetDouble(), z, m, coordsCarryZ, coordsCarryM);
            }

            var hasRings = geometry.TryGetProperty("rings", out var rings);
            var hasCurveRings = geometry.TryGetProperty("curveRings", out var curveRings);
            if (hasRings || hasCurveRings)
            {
                // Polygon. Carry the optional Z (coord[2]) through ring extraction,
                // closing, classification, and orientation so elevation-enabled
                // GeoServices REST polygons round-trip instead of flattening to 2-D.
                // The ring math (signed area, point-in-ring, orientation) reads only
                // X/Y (indices 0/1), so longer coordinate arrays pass through intact.
                // GeoJSON consumers interpret a third ordinate as Z, so retain M only
                // for the WKT insertion path, which supplies explicit layer dimensions
                // and writes an M/ZM marker. Geometry flags alone must not turn an M
                // measure into an elevation in the standalone GeoJSON conversion.
                var extractedRings = new List<double[][]>();
                if (hasRings)
                {
                    foreach (var ring in rings.EnumerateArray())
                    {
                        var coords = ring.EnumerateArray()
                            .Where(coord => coord.GetArrayLength() >= 2)
                            .Select(coord => ExtractDimensions(coord, coordsCarryZ, retainArrayM))
                            .ToArray();
                        extractedRings.Add(EnsureClosedRing(coords));
                    }
                }

                if (hasCurveRings)
                {
                    foreach (var curveRing in curveRings.EnumerateArray())
                    {
                        var coords = ReadCurvePart(curveRing, coordsCarryZ, retainArrayM);
                        extractedRings.Add(EnsureClosedRing(coords));
                    }
                }

                var ringCoordinates = extractedRings
                    .Where(ring => ring.Length >= 4)
                    .ToArray();

                if (ringCoordinates.Length == 0)
                    return BuildMultiPolygonGeoJson([]);

                var polygons = ClassifyPolygonRings(ringCoordinates);
                return polygons.Length == 0 ? null : BuildMultiPolygonGeoJson(polygons);
            }

            if (geometry.TryGetProperty("paths", out var paths))
            {
                // Polyline. Carry the optional Z (coord[2]) so elevation-enabled
                // GeoServices REST lines round-trip instead of flattening to 2D.
                var coordinates = paths.EnumerateArray()
                    .Select(path => path.EnumerateArray()
                        .Where(coord => coord.GetArrayLength() >= 2)
                        .Select(coord => ExtractDimensions(coord, coordsCarryZ, retainArrayM))
                        .ToArray())
                    .Where(path => path.Length >= 2)
                    .ToArray();

                if (coordinates.Length == 0)
                    return BuildMultiLineStringGeoJson([]);

                return BuildMultiLineStringGeoJson(coordinates);
            }

            if (geometry.TryGetProperty("curvePaths", out var curvePaths))
            {
                var retainCurveM = layerHasM ?? (coordsCarryZ && coordsCarryM);
                var coordinates = curvePaths.EnumerateArray()
                    .Select(path => ReadCurvePart(path, coordsCarryZ, retainCurveM))
                    .Where(path => path.Length >= 2)
                    .ToArray();

                return BuildMultiLineStringGeoJson(coordinates);
            }

            if (geometry.TryGetProperty("points", out var points))
            {
                // Multipoint. Carry the optional Z (coord[2]) so elevation-enabled
                // GeoServices REST multipoints round-trip instead of flattening to 2D.
                var coordinates = points.EnumerateArray()
                    .Where(p => p.GetArrayLength() >= 2)
                    .Select(coord => ExtractDimensions(coord, coordsCarryZ, retainArrayM))
                    .ToArray();

                if (coordinates.Length == 0)
                    return BuildMultiPointGeoJson([]);

                return BuildMultiPointGeoJson(coordinates);
            }

            return null;
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Intentionally generic: malformed/unrecognized GSR geometry JSON should return null
            // like the "no recognized shape" path above, not crash the import. The caller
            // (InsertFeaturesAsync) already logs GeometryConversionFailed whenever this returns
            // null, so the failure is surfaced without duplicating it here.
            return null;
        }
    }

    internal static string? ConvertEsriGeometryToWkt(JsonElement geometry, bool hasZ, bool hasM)
    {
        var geoJson = ConvertEsriGeometryToGeoJsonWithLayerDimensions(geometry, hasZ, hasM);
        if (geoJson is null)
            return null;

        using var document = JsonDocument.Parse(geoJson);
        var root = document.RootElement;
        var type = root.GetProperty("type").GetString();
        if (type is null || !root.TryGetProperty("coordinates", out var coordinates))
            return null;

        var dimension = hasZ && hasM ? " ZM" : hasZ ? " Z" : hasM ? " M" :
            FindCoordinateLength(coordinates) >= 3 ? " Z" : string.Empty;
        var builder = new StringBuilder(type.ToUpperInvariant()).Append(dimension);
        if (FindCoordinateLength(coordinates) < 2)
            return builder.Append(" EMPTY").ToString();

        builder.Append(' ');
        if (type == "Point")
            builder.Append('(');
        AppendWktCoordinates(builder, coordinates);
        if (type == "Point")
            builder.Append(')');
        return builder.ToString();
    }

    private static int FindCoordinateLength(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            return 0;

        return value[0].ValueKind == JsonValueKind.Number
            ? value.GetArrayLength()
            : FindCoordinateLength(value[0]);
    }

    private static void AppendWktCoordinates(StringBuilder builder, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 &&
            value[0].ValueKind == JsonValueKind.Number)
        {
            for (var i = 0; i < value.GetArrayLength(); i++)
            {
                if (i > 0)
                    builder.Append(' ');
                builder.Append(value[i].GetDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
            return;
        }

        builder.Append('(');
        var first = true;
        foreach (var child in value.EnumerateArray())
        {
            if (!first)
                builder.Append(',');
            first = false;

            AppendWktCoordinates(builder, child);
        }
        builder.Append(')');
    }

    private static bool HasDroppedHigherDimensionCoordinates(
        JsonElement geometry,
        GeometryDimensions target)
    {
        if (target.HasZ && target.HasM)
        {
            return false;
        }

        try
        {
            if (!target.HasZ && (geometry.TryGetProperty("z", out _) || HasTrueProperty(geometry, "hasZ")))
            {
                return true;
            }

            if (!target.HasM && (geometry.TryGetProperty("m", out _) || HasTrueProperty(geometry, "hasM")))
            {
                return true;
            }

            if (HasFalseProperty(geometry, "hasZ") && HasFalseProperty(geometry, "hasM"))
            {
                return false;
            }

            var keptOrdinates = 2 + (target.HasZ ? 1 : 0) + (target.HasM ? 1 : 0);
            return HasCoordinateArrayLongerThan(geometry, keptOrdinates);
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static bool HasHigherDimensionCoordinates(JsonElement geometry)
    {
        try
        {
            if (HasFalseProperty(geometry, "hasZ"))
            {
                return false;
            }

            return geometry.TryGetProperty("z", out _)
                || HasCoordinateArrayLongerThan(geometry, maxAllowedLength: 2);
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Intentionally generic: this only feeds a diagnostic higher-dimension-count statistic,
            // not the actual geometry insert path; malformed geometry JSON here safely degrades to
            // "no Z observed" rather than failing the import (the geometry conversion itself has its
            // own error handling/logging).
            return false;
        }
    }

    private static bool HasTrueProperty(JsonElement geometry, string propertyName)
        => geometry.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool HasFalseProperty(JsonElement geometry, string propertyName)
        => geometry.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.False;

    private static bool HasCoordinateArrayLongerThan(JsonElement geometry, int maxAllowedLength)
    {
        foreach (var propertyName in NestedCoordinatePropertyNames)
        {
            if (geometry.TryGetProperty(propertyName, out var arrays) &&
                arrays.EnumerateArray().Any(array =>
                    array.EnumerateArray().Any(coordinate => coordinate.GetArrayLength() > maxAllowedLength)))
            {
                return true;
            }
        }

        if (geometry.TryGetProperty("curvePaths", out var curvePaths) &&
            curvePaths.EnumerateArray().Any(part => CurvePartHasCoordinateLongerThan(part, maxAllowedLength)))
        {
            return true;
        }

        if (geometry.TryGetProperty("curveRings", out var curveRings) &&
            curveRings.EnumerateArray().Any(part => CurvePartHasCoordinateLongerThan(part, maxAllowedLength)))
        {
            return true;
        }

        return geometry.TryGetProperty("points", out var pts) &&
               pts.EnumerateArray().Any(coord => coord.GetArrayLength() > maxAllowedLength);
    }

    private static bool CurvePartHasCoordinateLongerThan(JsonElement part, int maxAllowedLength)
    {
        if (part.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var element in part.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() > maxAllowedLength)
            {
                return true;
            }

            if (element.ValueKind == JsonValueKind.Object &&
                CurveObjectHasCoordinateLongerThan(element, maxAllowedLength))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CurveObjectHasCoordinateLongerThan(JsonElement element, int maxAllowedLength)
        => element.EnumerateObject().Any(prop =>
            prop.Value.ValueKind == JsonValueKind.Array &&
            prop.Value.EnumerateArray().Any(v =>
                v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > maxAllowedLength));

    private static string BuildPointGeoJson(
        double x,
        double y,
        double? z,
        double? m,
        bool hasZ,
        bool hasM)
        => BuildGeoJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "Point");
            writer.WritePropertyName("coordinates");
            writer.WriteStartArray();
            writer.WriteNumberValue(x);
            writer.WriteNumberValue(y);
            if (hasZ && z.HasValue && !double.IsNaN(z.Value))
            {
                writer.WriteNumberValue(z.Value);
            }
            if (hasM && m.HasValue && !double.IsNaN(m.Value))
            {
                writer.WriteNumberValue(m.Value);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });

    private static double[] ExtractDimensions(JsonElement coord, bool carryZ, bool carryM)
    {
        var x = coord[0].GetDouble();
        var y = coord[1].GetDouble();
        var values = new List<double>(4) { x, y };
        var index = 2;
        if (carryZ && coord.GetArrayLength() > index && coord[index].ValueKind == JsonValueKind.Number)
        {
            values.Add(coord[index].GetDouble());
        }
        index += carryZ ? 1 : 0;
        if (carryM && coord.GetArrayLength() > index && coord[index].ValueKind == JsonValueKind.Number)
            values.Add(coord[index].GetDouble());

        return values.ToArray();
    }

    private static double[][] ReadCurvePart(JsonElement part, bool carryZ, bool carryM)
    {
        var densified = CurveGeometryConverter.Densify(part.EnumerateArray().ToArray());
        for (var i = 0; i < densified.Length; i++)
        {
            densified[i] = ProjectDimensions(densified[i], carryZ, carryM);
        }

        return densified;
    }

    private static double[] ProjectDimensions(double[] coord, bool carryZ, bool carryM)
    {
        if (coord.Length <= 2)
        {
            return coord;
        }

        var values = new List<double>(4) { coord[0], coord[1] };
        var index = 2;
        if (carryZ && coord.Length > index)
        {
            values.Add(coord[index]);
        }
        index += carryZ ? 1 : 0;
        if (carryM && coord.Length > index)
        {
            values.Add(coord[index]);
        }

        return values.ToArray();
    }

    private static void WriteCoordinate(Utf8JsonWriter writer, double[] coord)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(coord[0]);
        writer.WriteNumberValue(coord[1]);
        for (var i = 2; i < coord.Length; i++)
        {
            writer.WriteNumberValue(coord[i]);
        }
        writer.WriteEndArray();
    }

    // GSR JSON coordinates round-trip through text/JSON parsing, so the "same" vertex
    // repeated as the ring's first and last point can differ by a few ULPs. Compare
    // within a tight tolerance rather than exact float equality to avoid appending a
    // near-duplicate closing vertex to an already-closed ring.
    private const double RingClosureTolerance = 1e-9;

    private static double[][] EnsureClosedRing(double[][] ring)
    {
        if (ring.Length == 0)
        {
            return ring;
        }

        var first = ring[0];
        var last = ring[^1];
        if (first.Length >= 2 && last.Length >= 2 &&
            Math.Abs(first[0] - last[0]) < RingClosureTolerance &&
            Math.Abs(first[1] - last[1]) < RingClosureTolerance)
        {
            return ring;
        }

        var closed = new double[ring.Length + 1][];
        Array.Copy(ring, closed, ring.Length);
        // Duplicate the first vertex verbatim (including any Z) to close the ring.
        closed[^1] = first;
        return closed;
    }

    private static double[][][][] ClassifyPolygonRings(double[][][] rings)
    {
        var classified = rings
            .Select(ring => new GeoServicesPolygonRing(ring, SignedRingArea(ring)))
            .Where(ring => ring.AbsArea > 0)
            .ToArray();

        if (classified.Length == 0)
        {
            return [];
        }

        for (var i = 0; i < classified.Length; i++)
        {
            var parentIndex = -1;
            var parentArea = double.PositiveInfinity;

            for (var j = 0; j < classified.Length; j++)
            {
                if (i == j || classified[j].AbsArea <= classified[i].AbsArea)
                {
                    continue;
                }

                if (classified[j].AbsArea < parentArea &&
                    RingContainsPoint(classified[j].Coordinates, classified[i].Coordinates[0]))
                {
                    parentIndex = j;
                    parentArea = classified[j].AbsArea;
                }
            }

            classified[i].ParentIndex = parentIndex;
        }

        for (var i = 0; i < classified.Length; i++)
        {
            var depth = 0;
            var parentIndex = classified[i].ParentIndex;
            while (parentIndex >= 0)
            {
                depth++;
                parentIndex = classified[parentIndex].ParentIndex;
            }

            classified[i].Depth = depth;
        }

        var polygons = new List<double[][][]>();
        var shellIndexes = classified
            .Select((ring, index) => (Ring: ring, Index: index))
            .Where(item => item.Ring.Depth % 2 == 0)
            .OrderBy(item => item.Index)
            .ToArray();

        foreach (var shell in shellIndexes)
        {
            var polygonRings = new List<double[][]>
            {
                EnsureCounterClockwise(shell.Ring.Coordinates)
            };

            for (var i = 0; i < classified.Length; i++)
            {
                if (classified[i].Depth % 2 == 0)
                {
                    continue;
                }

                if (FindNearestEvenDepthAncestor(classified, i) == shell.Index)
                {
                    polygonRings.Add(EnsureClockwise(classified[i].Coordinates));
                }
            }

            polygons.Add(polygonRings.ToArray());
        }

        return polygons.ToArray();
    }

    private static int FindNearestEvenDepthAncestor(GeoServicesPolygonRing[] rings, int ringIndex)
    {
        var parentIndex = rings[ringIndex].ParentIndex;
        while (parentIndex >= 0)
        {
            if (rings[parentIndex].Depth % 2 == 0)
            {
                return parentIndex;
            }

            parentIndex = rings[parentIndex].ParentIndex;
        }

        return -1;
    }

    private static double SignedRingArea(double[][] ring)
    {
        var area = 0d;
        for (var i = 0; i < ring.Length - 1; i++)
        {
            area += (ring[i][0] * ring[i + 1][1]) - (ring[i + 1][0] * ring[i][1]);
        }

        return area / 2d;
    }

    private static bool RingContainsPoint(double[][] ring, double[] point)
    {
        var inside = false;
        var x = point[0];
        var y = point[1];

        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            var xi = ring[i][0];
            var yi = ring[i][1];
            var xj = ring[j][0];
            var yj = ring[j][1];

            if ((yi > y) != (yj > y) &&
                x < ((xj - xi) * (y - yi) / (yj - yi)) + xi)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private static double[][] EnsureCounterClockwise(double[][] ring)
        => SignedRingArea(ring) < 0 ? ReverseRing(ring) : ring;

    private static double[][] EnsureClockwise(double[][] ring)
        => SignedRingArea(ring) > 0 ? ReverseRing(ring) : ring;

    private static double[][] ReverseRing(double[][] ring)
    {
        // Preserve each vertex verbatim (including any Z) while reversing winding,
        // so polygon orientation fixes don't drop the elevation ordinate.
        var reversed = ring.Reverse().ToArray();
        return EnsureClosedRing(reversed);
    }

    private sealed class GeoServicesPolygonRing
    {
        public GeoServicesPolygonRing(double[][] coordinates, double signedArea)
        {
            Coordinates = coordinates;
            SignedArea = signedArea;
            AbsArea = Math.Abs(signedArea);
        }

        public double[][] Coordinates { get; }
        public double SignedArea { get; }
        public double AbsArea { get; }
        public int ParentIndex { get; set; } = -1;
        public int Depth { get; set; }
    }

    private static string BuildMultiPolygonGeoJson(double[][][][] polygons)
        => BuildGeoJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "MultiPolygon");
            writer.WritePropertyName("coordinates");
            writer.WriteStartArray();
            foreach (var polygon in polygons)
            {
                writer.WriteStartArray();
                foreach (var ring in polygon)
                {
                    writer.WriteStartArray();
                    foreach (var coord in ring)
                    {
                        WriteCoordinate(writer, coord);
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });

    private static string BuildMultiLineStringGeoJson(double[][][] lines)
        => BuildGeoJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "MultiLineString");
            writer.WritePropertyName("coordinates");
            writer.WriteStartArray();
            foreach (var line in lines)
            {
                writer.WriteStartArray();
                foreach (var coord in line)
                {
                    WriteCoordinate(writer, coord);
                }
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });

    private static string BuildMultiPointGeoJson(double[][] points)
        => BuildGeoJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "MultiPoint");
            writer.WritePropertyName("coordinates");
            writer.WriteStartArray();
            foreach (var point in points)
            {
                WriteCoordinate(writer, point);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });

    private static string BuildGeoJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        write(writer);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
