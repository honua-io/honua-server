// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Linq;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.GeoServicesRest.Features.FeatureStore.Services;

internal static class GeoServicesJsonWkbWriter
{
    private const byte LittleEndian = 0x01;

    private const uint WkbPoint = 1;
    private const uint WkbLineString = 2;
    private const uint WkbPolygon = 3;
    private const uint WkbMultiPoint = 4;
    private const uint WkbMultiLineString = 5;
    private const uint WkbMultiPolygon = 6;

    // Upper bound on a single WKB buffer (256 MiB). Coordinate counts come straight
    // from JsonElement.GetArrayLength() on an untrusted response; computing buffer
    // sizes in long and validating against this cap turns an Int32 multiplication
    // overflow (which would silently produce a wrong-sized/negative allocation)
    // into a clear, fail-fast error. In practice the response-size cap enforced by
    // GeoServicesRestFeatureClient (LengthLimitedStream, MaxResponseContentBytes) keeps
    // real payloads far below this bound.
    internal const long MaxHoleToShellCandidates = 200_000;
    private const long MaxWkbBufferBytes = 256L * 1024 * 1024;

    public static byte[]? Write(JsonElement? geometry, MetadataV2GeometryType declaredGeometryType)
    {
        if (geometry is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("ArcGIS REST geometry must be a JSON object.");
        }

        if (element.TryGetProperty("x", out var xProp))
        {
            return WritePointElement(element, xProp);
        }

        if (element.TryGetProperty("points", out var pointsArray))
        {
            return WriteMultiPoint(pointsArray);
        }

        if (element.TryGetProperty("paths", out var pathsArray))
        {
            return declaredGeometryType == MetadataV2GeometryType.LineString
                ? WriteLineStringFromPaths(pathsArray)
                : WriteMultiLineString(pathsArray);
        }

        if (element.TryGetProperty("rings", out var ringsArray))
        {
            return declaredGeometryType == MetadataV2GeometryType.Polygon
                ? WriteSinglePolygon(ringsArray)
                : WriteMultiPolygon(ringsArray);
        }

        throw new InvalidOperationException(
            "ArcGIS REST geometry payload did not contain a recognised x/y, points, paths, or rings field.");
    }

    private static byte[]? WritePointElement(JsonElement element, JsonElement xProp)
    {
        // GeoServices REST represents empty points as {"x":null} or {"x":"NaN"} (often without "y").
        // Treat either form as a null geometry (feature retained with attributes).
        if (!TryReadPointOrdinate(xProp, out var x))
        {
            return null;
        }

        if (!element.TryGetProperty("y", out var yProp))
        {
            throw new InvalidOperationException("GeoServices REST point geometry with 'x' is missing 'y'.");
        }

        if (!TryReadPointOrdinate(yProp, out var y))
        {
            return null;
        }

        return WritePoint(x, y);
    }

    private static byte[] WritePoint(double x, double y)
    {
        var buffer = new byte[1 + 4 + 16];
        var span = buffer.AsSpan();
        WriteHeader(span[..5], WkbPoint);
        WriteDouble(span.Slice(5, 8), x);
        WriteDouble(span.Slice(13, 8), y);
        return buffer;
    }

    private static byte[] WriteMultiPoint(JsonElement points)
    {
        if (points.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("ArcGIS multipoint 'points' must be a JSON array.");
        }

        var count = points.GetArrayLength();
        var pointWkbSize = 1 + 4 + 16;
        var buffer = new byte[CheckedBufferSize(1 + 4 + 4, count, pointWkbSize)];
        var span = buffer.AsSpan();

        WriteHeader(span[..5], WkbMultiPoint);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(5, 4), (uint)count);

        var offset = 9;
        foreach (var point in points.EnumerateArray())
        {
            ReadXy(point, out var x, out var y);
            WriteHeader(span.Slice(offset, 5), WkbPoint);
            WriteDouble(span.Slice(offset + 5, 8), x);
            WriteDouble(span.Slice(offset + 13, 8), y);
            offset += pointWkbSize;
        }

        return buffer;
    }

    private static byte[]? WriteLineStringFromPaths(JsonElement paths)
    {
        if (paths.ValueKind == JsonValueKind.Array && paths.GetArrayLength() == 0)
        {
            return null;
        }

        EnsurePathsShape(paths);
        if (paths.GetArrayLength() != 1)
        {
            throw new InvalidOperationException(
                "Declared linestring geometry but ArcGIS payload contained multiple paths; expected exactly one.");
        }

        var path = paths[0];
        return WriteSingleLineString(path);
    }

    private static byte[] WriteSingleLineString(JsonElement path)
    {
        var count = path.GetArrayLength();
        var buffer = new byte[CheckedBufferSize(1 + 4 + 4, count, 16)];
        var span = buffer.AsSpan();

        WriteHeader(span[..5], WkbLineString);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(5, 4), (uint)count);

        var offset = 9;
        foreach (var point in path.EnumerateArray())
        {
            ReadXy(point, out var x, out var y);
            WriteDouble(span.Slice(offset, 8), x);
            WriteDouble(span.Slice(offset + 8, 8), y);
            offset += 16;
        }

        return buffer;
    }

    private static byte[]? WriteMultiLineString(JsonElement paths)
    {
        if (paths.ValueKind == JsonValueKind.Array && paths.GetArrayLength() == 0)
        {
            return null;
        }

        EnsurePathsShape(paths);

        var lineBuffers = paths.EnumerateArray().Select(WriteSingleLineString).ToList();
        long total = 1 + 4 + 4 + lineBuffers.Sum(line => (long)line.Length);

        var buffer = new byte[CheckedTotalSize(total)];
        var span = buffer.AsSpan();

        WriteHeader(span[..5], WkbMultiLineString);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(5, 4), (uint)lineBuffers.Count);

        var offset = 9;
        foreach (var line in lineBuffers)
        {
            line.CopyTo(span.Slice(offset, line.Length));
            offset += line.Length;
        }

        return buffer;
    }

    private static byte[]? WriteSinglePolygon(JsonElement rings)
    {
        if (rings.ValueKind == JsonValueKind.Array && rings.GetArrayLength() == 0)
        {
            return null;
        }

        EnsureRingsShape(rings);
        // Use the same classified writer so hole-vs-shell ordering is always correct.
        return WritePolygonRingsClassified(rings);
    }

    private static byte[]? WriteMultiPolygon(JsonElement rings)
    {
        if (rings.ValueKind == JsonValueKind.Array && rings.GetArrayLength() == 0)
        {
            return null;
        }

        EnsureRingsShape(rings);

        // GSR encodes all parts of a multi-part polygon in one rings[] array:
        // exterior (shell) rings have clockwise winding; hole rings are counter-clockwise.
        // Classify by signed area, assign holes to their containing shell via a
        // point-in-polygon test, then emit WKB Polygon when only one shell is present
        // and WKB MultiPolygon when two or more shells are detected.
        return WritePolygonRingsClassified(rings);
    }

    // Reads all rings from the GSR rings[] array into flat coordinate arrays.
    // Returns a parallel array of (coords, ringBuffer) tuples together with
    // a pre-computed signed area for each ring.
    private readonly record struct AxisBounds(double Min, double Max);

    private readonly record struct RingBounds(AxisBounds X, AxisBounds Y)
    {
        public static RingBounds From(ReadOnlySpan<(double X, double Y)> coords)
        {
            if (coords.Length == 0)
            {
                return default;
            }

            var (minX, maxX) = (coords[0].X, coords[0].X);
            var (minY, maxY) = (coords[0].Y, coords[0].Y);
            for (var i = 1; i < coords.Length; i++)
            {
                minX = Math.Min(minX, coords[i].X);
                maxX = Math.Max(maxX, coords[i].X);
                minY = Math.Min(minY, coords[i].Y);
                maxY = Math.Max(maxY, coords[i].Y);
            }

            return new RingBounds(new AxisBounds(minX, maxX), new AxisBounds(minY, maxY));
        }

        public bool Contains(RingBounds inner)
        {
            var scale = Math.Max(
                Math.Max(Math.Abs(X.Min), Math.Abs(X.Max)),
                Math.Max(Math.Abs(Y.Min), Math.Abs(Y.Max)));
            var eps = 1e-12 * scale;
            return inner.X.Min >= X.Min - eps && inner.X.Max <= X.Max + eps
                && inner.Y.Min >= Y.Min - eps && inner.Y.Max <= Y.Max + eps;
        }
    }

    private sealed class CandidateBudget(long remaining)
    {
        private long _remaining = remaining;

        public void Consume()
        {
            if (--_remaining < 0)
            {
                throw new InvalidOperationException(
                    $"Polygon hole-to-shell assignment exceeded the limit of {MaxHoleToShellCandidates} candidate checks.");
            }
        }
    }

    private readonly struct RingData
    {
        public readonly (double X, double Y)[] Coords; // always set via constructor; default() is never used
        public readonly byte[] WkbBuffer; // [pointCount:uint32][x0:f64][y0:f64]...
        public readonly RingBounds Bounds;

        public RingData((double X, double Y)[] coords, byte[] wkbBuffer)
        {
            Coords = coords;
            WkbBuffer = wkbBuffer;
            Bounds = RingBounds.From(coords);
        }
    }

    private static List<RingData> ReadAllRings(JsonElement rings)
    {
        var result = new List<RingData>(rings.GetArrayLength());
        foreach (var ring in rings.EnumerateArray())
        {
            var count = ring.GetArrayLength();
            var coords = new (double X, double Y)[count];
            var ringBuffer = new byte[CheckedBufferSize(4, count, 16)];
            var ringSpan = ringBuffer.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(ringSpan[..4], (uint)count);
            var offset = 4;
            var j = 0;
            foreach (var point in ring.EnumerateArray())
            {
                ReadXy(point, out var x, out var y);
                coords[j++] = (x, y);
                WriteDouble(ringSpan.Slice(offset, 8), x);
                WriteDouble(ringSpan.Slice(offset + 8, 8), y);
                offset += 16;
            }

            result.Add(new RingData(coords, ringBuffer));
        }

        return result;
    }

    // GSR convention: clockwise winding = exterior shell (negative signed area in
    // standard math convention where Y increases upward). Counter-clockwise = hole.
    // The signed shoelace area gives the right sign regardless of CRS orientation.
    private static double SignedArea(ReadOnlySpan<(double X, double Y)> coords)
    {
        if (coords.Length < 3)
        {
            return 0.0;
        }

        var area = 0.0;
        var n = coords.Length;
        for (var i = 0; i < n; i++)
        {
            var j = (i + 1) % n;
            area += coords[i].X * coords[j].Y;
            area -= coords[j].X * coords[i].Y;
        }

        return area / 2.0;
    }

    private enum PointLocation
    {
        Outside = -1,
        Boundary = 0,
        Inside = 1,
    }

    // Classifies a point relative to a ring, distinguishing boundary hits from strict
    // interior/exterior so holes touching a shell boundary are not misassigned.
    private static PointLocation ClassifyPointInRing(double px, double py, ReadOnlySpan<(double X, double Y)> ring)
    {
        var inside = false;
        var n = ring.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var (xi, yi) = ring[i];
            var (xj, yj) = ring[j];
            if (IsPointOnSegment((px, py), ring[i], ring[j]))
            {
                return PointLocation.Boundary;
            }

            if ((yi > py) != (yj > py) &&
                px < (xj - xi) * (py - yi) / (yj - yi) + xi)
            {
                inside = !inside;
            }
        }

        return inside ? PointLocation.Inside : PointLocation.Outside;
    }

    private static bool IsPointOnSegment(
        (double X, double Y) point,
        (double X, double Y) start,
        (double X, double Y) end)
    {
        var (px, py) = point;
        var (x1, y1) = start;
        var (x2, y2) = end;
        var minX = Math.Min(x1, x2);
        var maxX = Math.Max(x1, x2);
        var minY = Math.Min(y1, y2);
        var maxY = Math.Max(y1, y2);
        var scale = Math.Max(Math.Max(Math.Abs(x1), Math.Abs(x2)), Math.Max(Math.Abs(y1), Math.Abs(y2)));
        var eps = 1e-12 * scale;
        if ((Math.Abs(px - x1) <= eps && Math.Abs(py - y1) <= eps)
            || (Math.Abs(px - x2) <= eps && Math.Abs(py - y2) <= eps))
        {
            return true;
        }

        if (px < minX - eps || px > maxX + eps || py < minY - eps || py > maxY + eps)
        {
            return false;
        }

        var dx = x2 - x1;
        var dy = y2 - y1;
        var len = Math.Sqrt((dx * dx) + (dy * dy));
        if (len <= 0.0)
        {
            return false;
        }

        var cross = Math.Abs(((px - x1) * dy) - ((py - y1) * dx));
        return cross <= eps * len;
    }

    private static bool IsRingInShell(ReadOnlySpan<(double X, double Y)> hole, ReadOnlySpan<(double X, double Y)> shell)
    {
        if (hole.Length == 0 || shell.Length < 3)
        {
            return false;
        }

        var vertexResult = ClassifyHoleVertices(hole, shell);
        if (vertexResult != PointLocation.Boundary)
        {
            return vertexResult == PointLocation.Inside;
        }

        // All hole vertices lie on the shell boundary (e.g. an inscribed hole);
        // test edge midpoints to find a strictly interior point.
        return ClassifyHoleEdgeMidpoints(hole, shell) == PointLocation.Inside;
    }

    private static PointLocation ClassifyHoleVertices(
        ReadOnlySpan<(double X, double Y)> hole,
        ReadOnlySpan<(double X, double Y)> shell)
    {
        for (var i = 0; i < hole.Length; i++)
        {
            var status = ClassifyPointInRing(hole[i].X, hole[i].Y, shell);
            if (status != PointLocation.Boundary)
            {
                return status;
            }
        }

        return PointLocation.Boundary;
    }

    private static PointLocation ClassifyHoleEdgeMidpoints(
        ReadOnlySpan<(double X, double Y)> hole,
        ReadOnlySpan<(double X, double Y)> shell)
    {
        for (var i = 0; i < hole.Length; i++)
        {
            var next = (i + 1) % hole.Length;
            var mx = (hole[i].X + hole[next].X) * 0.5;
            var my = (hole[i].Y + hole[next].Y) * 0.5;
            var status = ClassifyPointInRing(mx, my, shell);
            if (status != PointLocation.Boundary)
            {
                return status;
            }
        }

        return PointLocation.Boundary;
    }

    private static byte[] BuildPolygonWkb(List<byte[]> ringBuffers)
    {
        long total = 1 + 4 + 4;
        foreach (var rb in ringBuffers)
        {
            total += rb.Length;
        }

        var buffer = new byte[CheckedTotalSize(total)];
        var span = buffer.AsSpan();
        WriteHeader(span[..5], WkbPolygon);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(5, 4), (uint)ringBuffers.Count);
        var copyOffset = 9;
        foreach (var rb in ringBuffers)
        {
            rb.CopyTo(span.Slice(copyOffset, rb.Length));
            copyOffset += rb.Length;
        }

        return buffer;
    }

    private static byte[] WritePolygonRingsClassified(JsonElement rings)
    {
        var allRings = ReadAllRings(rings);

        // Separate non-degenerate CW/CCW rings from zero-area degenerate rings so
        // degenerate rings never suppress the CCW fallback or act as hole containers.
        var cwRings = new List<(int Index, RingData Ring, double AbsArea)>();
        var ccwRings = new List<(int Index, RingData Ring, double AbsArea)>();
        var degenerateRings = new List<(int Index, RingData Ring, double AbsArea)>();
        for (var i = 0; i < allRings.Count; i++)
        {
            var ring = allRings[i];
            var area = SignedArea(ring.Coords);
            if (area < 0.0)
            {
                cwRings.Add((i, ring, -area));
            }
            else if (area > 0.0)
            {
                ccwRings.Add((i, ring, area));
            }
            else
            {
                degenerateRings.Add((i, ring, 0.0));
            }
        }

        var budget = new CandidateBudget(MaxHoleToShellCandidates);
        var (shells, holes) = PartitionShellsAndHoles(cwRings, ccwRings, degenerateRings, budget);
        var (holeAssignments, orphanShells) = AssignHolesToShells(shells, holes, budget);

        // Build one WKB Polygon per shell.
        var polygonBuffers = new List<byte[]>(shells.Count + orphanShells.Count);
        foreach (var (shellIdx, shellRing, _) in shells)
        {
            holeAssignments.TryGetValue(shellIdx, out var assignedHoles);
            var ringBuffers = new List<byte[]>(1 + (assignedHoles?.Count ?? 0));
            ringBuffers.Add(shellRing.WkbBuffer);
            if (assignedHoles is not null)
            {
                ringBuffers.AddRange(assignedHoles);
            }

            polygonBuffers.Add(BuildPolygonWkb(ringBuffers));
        }

        foreach (var orphanShell in orphanShells)
        {
            polygonBuffers.Add(BuildPolygonWkb([orphanShell.WkbBuffer]));
        }

        if (polygonBuffers.Count == 1)
        {
            return polygonBuffers[0];
        }

        // Multiple shells → emit WKB MultiPolygon.
        long multiTotal = 1 + 4 + 4;
        foreach (var poly in polygonBuffers)
        {
            multiTotal += poly.Length;
        }

        var multiBuffer = new byte[CheckedTotalSize(multiTotal)];
        var multiSpan = multiBuffer.AsSpan();
        WriteHeader(multiSpan[..5], WkbMultiPolygon);
        BinaryPrimitives.WriteUInt32LittleEndian(multiSpan.Slice(5, 4), (uint)polygonBuffers.Count);
        var multiOffset = 9;
        foreach (var poly in polygonBuffers)
        {
            poly.CopyTo(multiSpan.Slice(multiOffset, poly.Length));
            multiOffset += poly.Length;
        }

        return multiBuffer;
    }

    private static (Dictionary<int, List<byte[]>> Assignments, List<RingData> OrphanShells) AssignHolesToShells(
        List<(int Index, RingData Ring, double AbsArea)> shells,
        List<(int Index, RingData Ring)> holes,
        CandidateBudget budget)
    {
        var assignments = new Dictionary<int, List<byte[]>>();
        var orphanShells = new List<RingData>();
        if (holes.Count == 0)
        {
            return (assignments, orphanShells);
        }

        var sortedShells = shells.Where(static s => s.AbsArea > 0.0).OrderBy(static s => s.AbsArea).ToList();
        foreach (var (_, holeRing) in holes)
        {
            var assigned = FindContainingShell(holeRing, sortedShells, budget);
            if (assigned < 0)
            {
                orphanShells.Add(holeRing);
                continue;
            }

            if (!assignments.TryGetValue(assigned, out var list))
            {
                list = [];
                assignments[assigned] = list;
            }

            list.Add(holeRing.WkbBuffer);
        }

        return (assignments, orphanShells);
    }

    private static int FindContainingShell(
        RingData holeRing,
        List<(int Index, RingData Ring, double AbsArea)> sortedShells,
        CandidateBudget budget)
    {
        foreach (var (shellIdx, shellRing, _) in sortedShells)
        {
            if (!shellRing.Bounds.Contains(holeRing.Bounds))
            {
                continue;
            }

            budget.Consume();
            if (IsRingInShell(holeRing.Coords, shellRing.Coords))
            {
                return shellIdx;
            }
        }

        return -1;
    }

    private static (List<(int Index, RingData Ring, double AbsArea)> Shells, List<(int Index, RingData Ring)> Holes)
        PartitionShellsAndHoles(
            List<(int Index, RingData Ring, double AbsArea)> cwRings,
            List<(int Index, RingData Ring, double AbsArea)> ccwRings,
            List<(int Index, RingData Ring, double AbsArea)> degenerateRings,
            CandidateBudget budget)
    {
        if (cwRings.Count == 0 && ccwRings.Count == 0)
        {
            return (new List<(int, RingData, double)>(degenerateRings), []);
        }

        if (cwRings.Count == 0)
        {
            // Non-conformant CCW-only input (possibly alongside degenerate rings):
            // treat non-degenerate rings as shells so degenerate rings never wrap them.
            var ccwShells = new List<(int, RingData, double)>(ccwRings);
            ccwShells.AddRange(degenerateRings);
            return (ccwShells, []);
        }

        if (ccwRings.Count == 0)
        {
            var cwShells = new List<(int, RingData, double)>(cwRings);
            cwShells.AddRange(degenerateRings);
            return (cwShells, []);
        }

        // In any valid polygon or multipolygon the largest-area non-degenerate ring must be
        // an exterior shell. If it is CCW and contains a CW ring, the input uses inverted
        // (CCW-outer, CW-hole) winding rather than the standard GSR convention.
        var maxCwArea = cwRings.Max(r => r.AbsArea);
        var maxCcwArea = ccwRings.Max(r => r.AbsArea);
        var invertWinding = maxCcwArea > maxCwArea && HasInvertedWinding(cwRings, ccwRings, budget);

        var shells = invertWinding
            ? new List<(int, RingData, double)>(ccwRings)
            : new List<(int, RingData, double)>(cwRings);
        var holes = invertWinding
            ? cwRings.Select(r => (r.Index, r.Ring)).ToList()
            : ccwRings.Select(r => (r.Index, r.Ring)).ToList();

        // Preserve degenerate rings as trailing standalone shells; hole assignment ignores them.
        shells.AddRange(degenerateRings);
        return (shells, holes);
    }

    private static bool HasInvertedWinding(
        List<(int Index, RingData Ring, double AbsArea)> cwRings,
        List<(int Index, RingData Ring, double AbsArea)> ccwRings,
        CandidateBudget budget)
    {
        foreach (var cw in cwRings)
        {
            foreach (var ccw in ccwRings)
            {
                if (ccw.AbsArea <= cw.AbsArea || !ccw.Ring.Bounds.Contains(cw.Ring.Bounds))
                {
                    continue;
                }

                budget.Consume();
                if (IsRingInShell(cw.Ring.Coords, ccw.Ring.Coords))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Reads an x or y ordinate from a top-level point property.
    // Returns false (empty geometry) when the value is JSON null, the string "NaN",
    // or a non-finite double — matching how GeoServices REST encodes empty points.
    private static bool TryReadPointOrdinate(JsonElement prop, out double value)
    {
        value = 0.0;

        if (prop.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString();
            if (string.Equals(s, "NaN", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out value))
            {
                return false;
            }

            return double.IsFinite(value);
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetDouble(out value))
        {
            throw new InvalidOperationException(
                "Point coordinate must be a finite JSON number.");
        }

        return double.IsFinite(value);
    }

    private static void ReadXy(JsonElement point, out double x, out double y)
    {
        if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() < 2)
        {
            throw new InvalidOperationException(
                "ArcGIS coordinate tuple must be an array of at least two numbers ([x, y]).");
        }

        x = ReadCoordinate(point[0], "x");
        y = ReadCoordinate(point[1], "y");
    }

    private static double ReadCoordinate(JsonElement value, string axis)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var result) || !double.IsFinite(result))
        {
            throw new InvalidOperationException(
                $"ArcGIS coordinate '{axis}' must be a finite JSON number.");
        }

        return result;
    }

    private static void EnsurePathsShape(JsonElement paths)
    {
        if (paths.ValueKind != JsonValueKind.Array || paths.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("ArcGIS polyline 'paths' must be a non-empty JSON array.");
        }
    }

    private static void EnsureRingsShape(JsonElement rings)
    {
        if (rings.ValueKind != JsonValueKind.Array || rings.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("ArcGIS polygon 'rings' must be a non-empty JSON array.");
        }
    }

    internal static int CheckedBufferSize(int headerBytes, int count, int elementSize)
    {
        var total = headerBytes + ((long)count * elementSize);
        if (count < 0 || total > MaxWkbBufferBytes)
        {
            throw new InvalidOperationException(
                $"ArcGIS geometry has {count} coordinates, exceeding the supported WKB buffer size.");
        }

        return (int)total;
    }

    internal static int CheckedTotalSize(long total)
    {
        if (total < 0 || total > MaxWkbBufferBytes)
        {
            throw new InvalidOperationException(
                "ArcGIS multi-part geometry exceeds the supported WKB buffer size.");
        }

        return (int)total;
    }

    private static void WriteHeader(Span<byte> destination, uint wkbType)
    {
        destination[0] = LittleEndian;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[1..], wkbType);
    }

    private static void WriteDouble(Span<byte> destination, double value)
        => BinaryPrimitives.WriteDoubleLittleEndian(destination, value);
}
