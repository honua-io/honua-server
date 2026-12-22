// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.FileImport.Services.FileGdb;

internal sealed class GdbGeometryReader
{
    // FileGDB geometry type codes stored in geometry blobs.
    private const int ShptNull = 0;
    private const int ShptPointZ = 9;
    private const int ShptPointZM = 11;
    private const int ShptPointM = 21;
    private const int ShptMultipoint = 8;
    private const int ShptMultipointZ = 20;
    private const int ShptMultipointZM = 18;
    private const int ShptMultipointM = 28;
    private const int ShptArc = 3;
    private const int ShptArcZ = 10;
    private const int ShptArcZM = 13;
    private const int ShptArcM = 23;
    private const int ShptArea = 5;
    private const int ShptAreaZ = 19;
    private const int ShptAreaZM = 15;
    private const int ShptAreaM = 25;
    private const int ShptMultiPatchM = 31;
    private const int ShptMultiPatch = 32;
    private const int ShptGeneralPolyline = 50;
    private const int ShptGeneralPolygon = 51;
    private const int ShptGeneralPoint = 52;
    private const int ShptGeneralMultipoint = 53;
    private const int ShptGeneralMultiPatch = 54;

    // The low byte of the stored type code is the shape type; the high bits are modifier flags.
    private const ulong ShapeTypeMask = 0xff;
    private const ulong HasZFlag = 0x80000000;
    private const ulong HasMFlag = 0x40000000;
    private const ulong HasCurvesFlag = 0x20000000;

    // An unset measure is stored as -2, below any valid measure. A shape with no measures at all keeps only the
    // first byte of that array.
    private const byte UnsetMeasuresMarker = 66;
    private const long UnsetStoredMeasure = -2;

    private const string MultiPatchGeometryName = "multipatch (3D surface) geometry";
    private const string CurveGeometryName = "true-curve geometry (arc, Bezier or elliptic segments)";

    private readonly GeometryFactory _factory;
    private readonly GdbGeometryDef _geomDef;
    private const string TruncatedShapeReason = "the geometry ends before all of its coordinates";

    private readonly int _maxVertices;
    private readonly int _maxRings;

    public GdbGeometryReader(GeometryFactory factory, GdbGeometryDef geomDef, ImportLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(geomDef);
        ValidateActiveGeometryDef(geomDef);

        _factory = factory;
        _geomDef = geomDef;
        var effectiveLimits = limits ?? ImportLimits.Default;
        _maxVertices = effectiveLimits.MaxVertices > 0 ? effectiveLimits.MaxVertices : ImportLimits.Default.MaxVertices;
        _maxRings = effectiveLimits.MaxRings > 0 ? effectiveLimits.MaxRings : ImportLimits.Default.MaxRings;
    }

    private static void ValidateActiveGeometryDef(GdbGeometryDef geomDef)
    {
        ValidateOriginAndScale(geomDef.XOrigin, geomDef.XYScale, "X");
        ValidateOriginAndScale(geomDef.YOrigin, geomDef.XYScale, "Y");
        if (geomDef.HasZ)
        {
            ValidateOriginAndScale(geomDef.ZOrigin, geomDef.ZScale, "Z");
        }

        if (geomDef.HasM)
        {
            ValidateOriginAndScale(geomDef.MOrigin, geomDef.MScale, "M");
        }
    }

    internal static void ValidateOriginAndScale(double origin, double scale, string axis)
    {
        if (!double.IsFinite(origin))
        {
            throw new InvalidDataException($"FileGDB geometry definition has a non-finite {axis} origin.");
        }

        if (!double.IsFinite(scale) || Math.Abs(scale) <= 0d)
        {
            throw new InvalidDataException($"FileGDB geometry definition has an invalid {axis} scale.");
        }
    }

    public NtsGeometry? ReadGeometry(ReadOnlySpan<byte> blob)
    {
        if (blob.IsEmpty)
        {
            return null;
        }

        try
        {
            var offset = 0;
            var typeCode = GdbVarInt.ReadVarUInt(blob, ref offset);
            var geomType = (int)(typeCode & ShapeTypeMask);
            RejectUnconvertibleGeometry(geomType, typeCode);
            var hasZ = (typeCode & HasZFlag) != 0;
            var hasM = (typeCode & HasMFlag) != 0;

            var geometry = geomType switch
            {
                ShptNull => null,

                // Point types.
                1 => ReadPoint(blob, ref offset, hasZ: false, hasM: false),
                ShptPointZ => ReadPoint(blob, ref offset, hasZ: true, hasM: false),
                ShptPointM => ReadPoint(blob, ref offset, hasZ: false, hasM: true),
                ShptPointZM => ReadPoint(blob, ref offset, hasZ: true, hasM: true),

                // Polyline types.
                ShptArc => ReadMultiVertexGeometry(blob, ref offset, isPolygon: false, hasZ: false, hasM: false),
                ShptArcZ => ReadMultiVertexGeometry(blob, ref offset, isPolygon: false, hasZ: true, hasM: false),
                ShptArcM => ReadMultiVertexGeometry(blob, ref offset, isPolygon: false, hasZ: false, hasM: true),
                ShptArcZM => ReadMultiVertexGeometry(blob, ref offset, isPolygon: false, hasZ: true, hasM: true),

                // Polygon types.
                ShptArea => ReadMultiVertexGeometry(blob, ref offset, isPolygon: true, hasZ: false, hasM: false),
                ShptAreaZ => ReadMultiVertexGeometry(blob, ref offset, isPolygon: true, hasZ: true, hasM: false),
                ShptAreaM => ReadMultiVertexGeometry(blob, ref offset, isPolygon: true, hasZ: false, hasM: true),
                ShptAreaZM => ReadMultiVertexGeometry(blob, ref offset, isPolygon: true, hasZ: true, hasM: true),

                // Multipoint types.
                ShptMultipoint => ReadMultiPoint(blob, ref offset, hasZ: false, hasM: false),
                ShptMultipointZ => ReadMultiPoint(blob, ref offset, hasZ: true, hasM: false),
                ShptMultipointM => ReadMultiPoint(blob, ref offset, hasZ: false, hasM: true),
                ShptMultipointZM => ReadMultiPoint(blob, ref offset, hasZ: true, hasM: true),

                // General types carry Z and M in the type-code flags.
                ShptGeneralPoint => ReadPoint(blob, ref offset, hasZ, hasM),
                ShptGeneralMultipoint => ReadMultiPoint(blob, ref offset, hasZ, hasM),
                ShptGeneralPolyline => ReadMultiVertexGeometry(blob, ref offset, isPolygon: false, hasZ, hasM),
                ShptGeneralPolygon => ReadMultiVertexGeometry(blob, ref offset, isPolygon: true, hasZ, hasM),

                _ => throw new NotSupportedException($"geometry of unrecognised type code {geomType}"),
            };
            return geometry is null && geomType != ShptNull ? throw new UnreadableGeometryException(TruncatedShapeReason) : geometry;
        }
        catch (InvalidDataException ex)
        {
            throw new UnreadableGeometryException(ex.Message);
        }
    }

    // Multipatch has no simple-feature equivalent, and curve geometries keep only segment
    // endpoints in the vertex list, so reading either would store an empty or altered shape.
    private static void RejectUnconvertibleGeometry(int geomType, ulong typeCode)
    {
        if (geomType is ShptMultiPatchM or ShptMultiPatch or ShptGeneralMultiPatch)
        {
            throw new NotSupportedException(MultiPatchGeometryName);
        }

        if ((typeCode & HasCurvesFlag) != 0)
        {
            throw new NotSupportedException(CurveGeometryName);
        }
    }

    private Point? ReadPoint(ReadOnlySpan<byte> blob, ref int offset, bool hasZ, bool hasM)
    {
        if (offset >= blob.Length)
        {
            return null;
        }

        var x = ReadPointOrdinate(blob, ref offset, new OrdinateGrid(_geomDef.XOrigin, _geomDef.XYScale, "X"));
        var y = ReadPointOrdinate(blob, ref offset, new OrdinateGrid(_geomDef.YOrigin, _geomDef.XYScale, "Y"));
        if (x is null || y is null)
        {
            return _factory.CreatePoint();
        }

        var z = hasZ && offset < blob.Length
            ? ReadPointOrdinate(blob, ref offset, new OrdinateGrid(_geomDef.ZOrigin, _geomDef.ZScale, "Z"))
            : null;
        var m = hasM && offset < blob.Length
            ? ReadPointOrdinate(blob, ref offset, new OrdinateGrid(_geomDef.MOrigin, _geomDef.MScale, "M"))
            : null;

        return _factory.CreatePoint(BuildCoordinate(x.Value, y.Value, z, m));
    }

    // Point ordinates are unsigned varints stored one above the scaled value; zero marks an unset ordinate.
    private static double? ReadPointOrdinate(ReadOnlySpan<byte> blob, ref int offset, OrdinateGrid grid)
    {
        var stored = GdbVarInt.ReadVarUInt(blob, ref offset);
        if (stored == 0)
        {
            return null;
        }

        ValidateOriginAndScale(grid.Origin, grid.Scale, grid.Axis);
        var ordinate = (((double)stored - 1) / grid.Scale) + grid.Origin;
        return double.IsFinite(ordinate)
            ? ordinate
            : throw new InvalidDataException($"FileGDB point geometry contains a non-finite {grid.Axis} ordinate.");
    }

    private readonly record struct OrdinateGrid(double Origin, double Scale, string Axis);

    private NtsGeometry? ReadMultiVertexGeometry(
        ReadOnlySpan<byte> blob,
        ref int offset,
        bool isPolygon,
        bool hasZ,
        bool hasM)
    {
        if (offset >= blob.Length)
        {
            return null;
        }

        var numPointsRaw = GdbVarInt.ReadVarUInt(blob, ref offset);
        if (numPointsRaw == 0)
        {
            return isPolygon
                ? _factory.CreatePolygon()
                : _factory.CreateLineString();
        }

        var numPartsRaw = GdbVarInt.ReadVarUInt(blob, ref offset);
        if (numPointsRaw > (ulong)_maxVertices || numPointsRaw > (ulong)blob.Length)
        {
            throw new InvalidDataException("FileGDB geometry exceeds the maximum allowed vertex count.");
        }

        if (numPartsRaw == 0 || numPartsRaw > numPointsRaw || numPartsRaw > (ulong)_maxRings || numPartsRaw > (ulong)blob.Length)
        {
            throw new InvalidDataException("FileGDB geometry contains invalid or excessive part counts.");
        }

        var numPoints = (int)numPointsRaw;
        var numParts = (int)numPartsRaw;

        // Read envelope (xmin, ymin, width, height) as unsigned varints.
        GdbVarInt.ReadVarUInt(blob, ref offset); // xmin
        GdbVarInt.ReadVarUInt(blob, ref offset); // ymin
        GdbVarInt.ReadVarUInt(blob, ref offset); // width
        GdbVarInt.ReadVarUInt(blob, ref offset); // height

        // Read part point counts for multi-part geometries.
        // For numParts > 1: read numParts - 1 varuints.
        // Each value represents the number of points in that part.
        var partPointCounts = new int[numParts];
        if (numParts > 1)
        {
            var remaining = numPoints;
            for (var p = 0; p < numParts - 1; p++)
            {
                var partCountRaw = GdbVarInt.ReadVarUInt(blob, ref offset);
                // Each part count must be positive and must not exceed the
                // remaining points budget; a crafted file can otherwise cause
                // BuildPolygon/BuildPolyline to allocate a multi-GB array.
                if (partCountRaw == 0 || partCountRaw > (ulong)remaining)
                {
                    throw new InvalidDataException(
                        $"FileGDB geometry part {p} has an invalid point count ({partCountRaw}); remaining budget is {remaining}.");
                }

                var partCount = (int)partCountRaw;
                partPointCounts[p] = partCount;
                remaining -= partCount;
            }

            // The last part consumes whatever points are left.  'remaining' is
            // already guaranteed non-negative by the loop above.
            partPointCounts[numParts - 1] = remaining;
        }
        else
        {
            partPointCounts[0] = numPoints;
        }

        // Read XY coordinates: all zigzag-encoded, first absolute, rest delta.
        var coordinates = ReadCoordinates(blob, ref offset, numPoints);
        if (coordinates == null)
        {
            return null;
        }

        // Read Z coordinates if present.
        double[]? zValues = null;
        if (hasZ)
        {
            zValues = ReadZCoordinates(blob, ref offset, numPoints);
        }

        // Read M (measure) coordinates if present. Previously these were skipped,
        // silently dropping measures from XYM/XYZM polylines and polygons.
        double[]? mValues = null;
        if (hasM)
        {
            mValues = ReadMCoordinates(blob, ref offset, numPoints);
        }

        // Apply Z/M values to coordinates, choosing the coordinate type so the
        // resulting geometry's coordinate sequence carries the extra ordinates
        // and the WKB writer can emit them.
        ApplyZm(coordinates, zValues, mValues);

        // Build geometry from parts.
        if (isPolygon)
        {
            return BuildPolygon(coordinates, partPointCounts);
        }

        return BuildPolyline(coordinates, partPointCounts);
    }

    private Coordinate[]? ReadCoordinates(ReadOnlySpan<byte> blob, ref int offset, int numPoints)
    {
        if (numPoints <= 0)
        {
            return null;
        }

        var coords = new Coordinate[numPoints];
        long xAcc = 0;
        long yAcc = 0;

        for (var i = 0; i < numPoints; i++)
        {
            if (offset >= blob.Length)
            {
                return null;
            }

            // All coordinates use zigzag-encoded signed varints.
            // First coordinate is absolute, subsequent are deltas from previous.
            var dx = GdbVarInt.ReadVarInt(blob, ref offset);
            var dy = GdbVarInt.ReadVarInt(blob, ref offset);

            xAcc += dx;
            yAcc += dy;

            var x = (double)xAcc / _geomDef.XYScale + _geomDef.XOrigin;
            var y = (double)yAcc / _geomDef.XYScale + _geomDef.YOrigin;
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                throw new InvalidDataException("FileGDB geometry contains non-finite coordinates.");
            }

            coords[i] = new Coordinate(x, y);
        }

        return coords;
    }

    private double[]? ReadZCoordinates(ReadOnlySpan<byte> blob, ref int offset, int numPoints)
    {
        if (numPoints <= 0 || offset >= blob.Length)
        {
            return null;
        }

        ValidateOriginAndScale(_geomDef.ZOrigin, _geomDef.ZScale, "Z");
        var zValues = new double[numPoints];
        long zAcc = 0;

        for (var i = 0; i < numPoints; i++)
        {
            if (offset >= blob.Length)
            {
                throw new InvalidDataException("the geometry ends before all of its Z values");
            }

            var dz = GdbVarInt.ReadVarInt(blob, ref offset);
            zAcc += dz;
            var z = (double)zAcc / _geomDef.ZScale + _geomDef.ZOrigin;
            if (!double.IsFinite(z))
            {
                throw new InvalidDataException("FileGDB geometry contains a non-finite Z ordinate.");
            }

            zValues[i] = z;
        }

        return zValues;
    }

    private double[]? ReadMCoordinates(ReadOnlySpan<byte> blob, ref int offset, int numPoints)
    {
        if (numPoints <= 0 || offset >= blob.Length)
        {
            return null;
        }

        if (blob[offset] == UnsetMeasuresMarker && blob.Length - offset < numPoints)
        {
            return null;
        }

        ValidateOriginAndScale(_geomDef.MOrigin, _geomDef.MScale, "M");
        // M values use the same zigzag-encoded signed varints as coordinates:
        // first absolute, subsequent delta-encoded, then descaled with the M
        // origin/scale from the geometry definition.
        var mValues = new double[numPoints];
        long mAcc = 0;

        for (var i = 0; i < numPoints; i++)
        {
            if (offset >= blob.Length)
            {
                throw new InvalidDataException("the geometry ends before all of its M values");
            }

            var dm = GdbVarInt.ReadVarInt(blob, ref offset);
            mAcc += dm;
            if (mAcc == UnsetStoredMeasure)
            {
                mValues[i] = double.NaN;
                continue;
            }

            var m = (double)mAcc / _geomDef.MScale + _geomDef.MOrigin;
            if (!double.IsFinite(m))
            {
                throw new InvalidDataException("FileGDB geometry contains a non-finite M ordinate.");
            }

            mValues[i] = m;
        }

        return mValues;
    }

    private static void ApplyZm(Coordinate[] coordinates, double[]? zValues, double[]? mValues)
    {
        if (zValues == null && mValues == null)
        {
            return;
        }

        for (var i = 0; i < coordinates.Length; i++)
        {
            var z = zValues != null && i < zValues.Length ? zValues[i] : (double?)null;
            var m = mValues != null && i < mValues.Length ? mValues[i] : (double?)null;
            coordinates[i] = BuildCoordinate(coordinates[i].X, coordinates[i].Y, z, m);
        }
    }

    private static Coordinate BuildCoordinate(double x, double y, double? z, double? m)
    {
        if (z.HasValue && m.HasValue)
        {
            return new CoordinateZM(x, y, z.Value, m.Value);
        }

        if (m.HasValue)
        {
            return new CoordinateM(x, y, m.Value);
        }

        if (z.HasValue)
        {
            return new CoordinateZ(x, y, z.Value);
        }

        return new Coordinate(x, y);
    }

    private MultiPoint? ReadMultiPoint(
        ReadOnlySpan<byte> blob,
        ref int offset,
        bool hasZ,
        bool hasM)
    {
        if (offset >= blob.Length)
        {
            return null;
        }

        var numPointsRaw = GdbVarInt.ReadVarUInt(blob, ref offset);
        if (numPointsRaw == 0)
        {
            return _factory.CreateMultiPoint();
        }

        if (numPointsRaw > (ulong)_maxVertices || numPointsRaw > (ulong)blob.Length)
        {
            throw new InvalidDataException("FileGDB geometry exceeds the maximum allowed vertex count.");
        }

        var numPoints = (int)numPointsRaw;

        // Read envelope.
        GdbVarInt.ReadVarUInt(blob, ref offset); // xmin
        GdbVarInt.ReadVarUInt(blob, ref offset); // ymin
        GdbVarInt.ReadVarUInt(blob, ref offset); // width
        GdbVarInt.ReadVarUInt(blob, ref offset); // height

        // Read coordinates (zigzag, delta-encoded).
        var coords = ReadCoordinates(blob, ref offset, numPoints);
        if (coords == null)
        {
            return null;
        }

        // Read Z if present.
        double[]? zValues = hasZ ? ReadZCoordinates(blob, ref offset, numPoints) : null;

        // Read M (measure) if present instead of skipping it, so XYM/XYZM
        // multipoints round-trip their measures.
        double[]? mValues = hasM ? ReadMCoordinates(blob, ref offset, numPoints) : null;

        ApplyZm(coords, zValues, mValues);

        var points = new Point[numPoints];
        for (var i = 0; i < numPoints; i++)
        {
            points[i] = _factory.CreatePoint(coords[i]);
        }

        return _factory.CreateMultiPoint(points);
    }

    private NtsGeometry BuildPolygon(Coordinate[] allCoords, int[] partPointCounts)
    {
        var rings = new List<LinearRing>();
        var coordIndex = 0;

        for (var p = 0; p < partPointCounts.Length; p++)
        {
            var count = partPointCounts[p];
            if (count < 3)
            {
                coordIndex += count;
                continue;
            }

            var ringCoords = new Coordinate[count];
            Array.Copy(allCoords, coordIndex, ringCoords, 0, Math.Min(count, allCoords.Length - coordIndex));
            coordIndex += count;

            // Ensure ring is closed.
            if (!ringCoords[0].Equals2D(ringCoords[^1]))
            {
                var closed = new Coordinate[count + 1];
                Array.Copy(ringCoords, closed, count);
                closed[count] = ringCoords[0].Copy();
                ringCoords = closed;
            }

            if (ringCoords.Length >= 4)
            {
                rings.Add(_factory.CreateLinearRing(ringCoords));
            }
        }

        if (rings.Count == 0)
        {
            return _factory.CreatePolygon();
        }

        if (rings.Count == 1)
        {
            return _factory.CreatePolygon(rings[0]);
        }

        // GSR/FileGDB convention: clockwise rings are exterior shells, counter-clockwise
        // are holes. Rings may appear in any order, so classify all rings first and then
        // assign each hole to the smallest-area containing shell.
        // NTS IsCCW uses the signed-area test; GSR CW = !IsCCW = shell.
        var shells = new List<(LinearRing Ring, Polygon Poly, double Area, List<LinearRing> Holes)>();
        var holes = new List<LinearRing>();

        foreach (var ring in rings)
        {
            var isCcw = NetTopologySuite.Algorithm.Orientation.IsCCW(ring.Coordinates);
            if (!isCcw)
            {
                var poly = _factory.CreatePolygon(ring);
                shells.Add((ring, poly, poly.Area, new List<LinearRing>()));
            }
            else
            {
                holes.Add(ring);
            }
        }

        if (shells.Count == 0)
        {
            // Fallback: if no CW exterior shell was detected, preserve all rings as shells
            // rather than silently erasing the geometry to MULTIPOLYGON EMPTY.
            var fallbackPolygons = holes.Select(ring => _factory.CreatePolygon(ring)).ToArray();
            return fallbackPolygons.Length == 1
                ? fallbackPolygons[0]
                : _factory.CreateMultiPolygon(fallbackPolygons);
        }

        foreach (var hole in holes)
        {
            var holePoly = _factory.CreatePolygon(hole);
            var holeEnv = hole.EnvelopeInternal;
            var bestIndex = -1;
            var bestArea = double.PositiveInfinity;

            for (var i = 0; i < shells.Count; i++)
            {
                var candidate = shells[i];
                if (candidate.Area >= bestArea || !candidate.Poly.EnvelopeInternal.Contains(holeEnv))
                {
                    continue;
                }

                if (candidate.Poly.Covers(holePoly))
                {
                    bestIndex = i;
                    bestArea = candidate.Area;
                }
            }

            if (bestIndex < 0)
            {
                var holePoint = holePoly.InteriorPoint;
                for (var i = 0; i < shells.Count; i++)
                {
                    var candidate = shells[i];
                    if (candidate.Area < bestArea && candidate.Poly.Covers(holePoint))
                    {
                        bestIndex = i;
                        bestArea = candidate.Area;
                    }
                }
            }

            if (bestIndex >= 0)
            {
                shells[bestIndex].Holes.Add(hole);
            }
            else
            {
                shells.Add((hole, holePoly, holePoly.Area, new List<LinearRing>()));
            }
        }

        var polygons = new Polygon[shells.Count];
        for (var i = 0; i < shells.Count; i++)
        {
            polygons[i] = _factory.CreatePolygon(shells[i].Ring, shells[i].Holes.ToArray());
        }

        if (polygons.Length == 1)
        {
            return polygons[0];
        }

        return _factory.CreateMultiPolygon(polygons);
    }

    private NtsGeometry BuildPolyline(Coordinate[] allCoords, int[] partPointCounts)
    {
        var lines = new List<LineString>();
        var coordIndex = 0;

        for (var p = 0; p < partPointCounts.Length; p++)
        {
            var count = partPointCounts[p];
            if (count < 2)
            {
                coordIndex += count;
                continue;
            }

            var lineCoords = new Coordinate[count];
            Array.Copy(allCoords, coordIndex, lineCoords, 0, Math.Min(count, allCoords.Length - coordIndex));
            coordIndex += count;

            lines.Add(_factory.CreateLineString(lineCoords));
        }

        if (lines.Count == 0)
        {
            return _factory.CreateLineString();
        }

        if (lines.Count == 1)
        {
            return lines[0];
        }

        return _factory.CreateMultiLineString(lines.ToArray());
    }
}
