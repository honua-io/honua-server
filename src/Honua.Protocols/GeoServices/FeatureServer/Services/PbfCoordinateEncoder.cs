// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// The schema calls coords delta-encoded without naming the ordinates. Published decoders accumulate x and y within
// a part and read z and m as they stand at each vertex, so only x and y are written as deltas.
internal sealed class PbfCoordinateEncoder(QuantizationTransform transform, Ordinates ordinates)
{
    internal const double ZmScale = 1e6;

    private readonly bool _includeZ = ordinates.HasFlag(Ordinates.Z);
    private readonly bool _includeM = ordinates.HasFlag(Ordinates.M);
    private long _previousX;
    private long _previousY;

    public List<uint> Lengths { get; } = [];

    public List<long> Coordinates { get; } = [];

    public void Encode(Geometry geometry)
    {
        Coordinates.EnsureCapacity(geometry.NumPoints * (2 + (_includeZ ? 1 : 0) + (_includeM ? 1 : 0)));
        switch (geometry)
        {
            case Point point:
                AppendVertices(point.CoordinateSequence);
                break;

            case MultiPoint points:
                Lengths.Add((uint)points.NumGeometries);
                foreach (var point in points.Geometries.Cast<Point>())
                {
                    AppendVertices(point.CoordinateSequence);
                }

                break;

            case LineString line:
                AppendPart(line);
                break;

            case Polygon polygon:
                AppendPolygon(polygon);
                break;

            case MultiLineString or MultiPolygon:
                foreach (var part in ((GeometryCollection)geometry).Geometries)
                {
                    Encode(part);
                }

                break;
        }
    }

    // Decoders tell exterior rings from holes by winding alone: exteriors clockwise in map space, holes the
    // other way. Stored counter-clockwise exteriors would otherwise be drawn as holes or dropped.
    private void AppendPolygon(Polygon polygon)
    {
        AppendPart(IsCounterClockwise(polygon.ExteriorRing) is true ? polygon.ExteriorRing.Reverse() : polygon.ExteriorRing);
        foreach (var hole in polygon.InteriorRings)
        {
            AppendPart(IsCounterClockwise(hole) is false ? hole.Reverse() : hole);
        }
    }

    // Null for a ring too short to have a direction.
    private static bool? IsCounterClockwise(LineString ring)
        => ring.NumPoints >= 4 ? Orientation.IsCCW(ring.CoordinateSequence) : null;

    private void AppendPart(Geometry line)
    {
        Lengths.Add((uint)line.NumPoints);
        _previousX = 0;
        _previousY = 0;
        AppendVertices(((LineString)line).CoordinateSequence);
    }

    private void AppendVertices(CoordinateSequence sequence)
    {
        for (var i = 0; i < sequence.Count; i++)
        {
            var x = transform.QuantizeX(sequence.GetX(i));
            var y = transform.QuantizeY(sequence.GetY(i));
            Coordinates.Add(x - _previousX);
            Coordinates.Add(y - _previousY);
            _previousX = x;
            _previousY = y;

            // hasZ and hasM fix the number of values per vertex, so a vertex without the ordinate writes zero.
            if (_includeZ)
            {
                Coordinates.Add(QuantizeZm(sequence.HasZ ? sequence.GetZ(i) : double.NaN));
            }

            if (_includeM)
            {
                Coordinates.Add(QuantizeZm(sequence.HasM ? sequence.GetM(i) : double.NaN));
            }
        }
    }

    private static long QuantizeZm(double value)
        => double.IsNaN(value) ? 0 : (long)Math.Round(value * ZmScale);
}
