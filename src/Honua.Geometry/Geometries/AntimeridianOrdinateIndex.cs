// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace Honua.Core.Geometries;

[Flags]
internal enum OrdinateAxes
{
    None = 0,
    Z = 1,
    M = 2,
    ZM = Z | M
}

internal static class AntimeridianOrdinateRestorer
{
    private const int MaxCollectionNestingDepth = 32;

    internal static Geometry Restore(Geometry cutGeometry, Geometry shiftedSource, OrdinateAxes axes)
    {
        if (cutGeometry.IsEmpty)
        {
            return cutGeometry;
        }

        var sourceIndex = SourceOrdinateIndex.Build(ExtractLinearCoordinateArrays(shiftedSource));
        return RestoreCore(cutGeometry, (sourceIndex, axes), depth: 0);
    }

    internal static void EnsureDepth(int depth)
    {
        if (depth > MaxCollectionNestingDepth)
        {
            throw new ArgumentException(
                $"Geometry collection exceeds the maximum nesting depth of {MaxCollectionNestingDepth}.");
        }
    }

    private static Geometry RestoreCore(
        Geometry cutGeometry,
        (SourceOrdinateIndex Index, OrdinateAxes Axes) context,
        int depth)
    {
        EnsureDepth(depth);
        return cutGeometry switch
        {
            Point point => RebuildPointWithOrdinates(point, context),
            MultiPoint mpoint => cutGeometry.Factory.CreateMultiPoint(
                Enumerable.Range(0, mpoint.NumGeometries)
                    .Select(i => RebuildPointWithOrdinates((Point)mpoint.GetGeometryN(i), context))
                    .ToArray()),
            Polygon poly => RebuildPolygonWithOrdinates(poly, context),
            LineString line => RebuildLineStringWithOrdinates(line, context),
            MultiPolygon mpoly => cutGeometry.Factory.CreateMultiPolygon(
                Enumerable.Range(0, mpoly.NumGeometries)
                    .Select(i => RebuildPolygonWithOrdinates((Polygon)mpoly.GetGeometryN(i), context))
                    .ToArray()),
            MultiLineString mline => cutGeometry.Factory.CreateMultiLineString(
                Enumerable.Range(0, mline.NumGeometries)
                    .Select(i => RebuildLineStringWithOrdinates((LineString)mline.GetGeometryN(i), context))
                    .ToArray()),
            GeometryCollection coll => cutGeometry.Factory.CreateGeometryCollection(
                Enumerable.Range(0, coll.NumGeometries)
                    .Select(i => RestoreCore(coll.GetGeometryN(i), context, depth + 1))
                    .ToArray()),
            _ => cutGeometry
        };
    }

    private static Point RebuildPointWithOrdinates(
        Point point,
        (SourceOrdinateIndex Index, OrdinateAxes Axes) context)
    {
        if (point.IsEmpty)
        {
            return point;
        }

        return point.Factory.CreatePoint(RebuildCoordinates([point.Coordinate], context)[0]);
    }

    private static List<Coordinate[]> ExtractLinearCoordinateArrays(Geometry geometry)
    {
        var list = new List<Coordinate[]>();
        AppendLinearCoordinateArrays(geometry, list, depth: 0);
        return list;
    }

    private static void AppendLinearCoordinateArrays(Geometry geometry, List<Coordinate[]> list, int depth)
    {
        EnsureDepth(depth);
        switch (geometry)
        {
            case Polygon poly:
                list.Add(poly.ExteriorRing.Coordinates);
                for (var i = 0; i < poly.NumInteriorRings; i++)
                {
                    list.Add(poly.GetInteriorRingN(i).Coordinates);
                }
                break;
            case LineString line:
                list.Add(line.Coordinates);
                break;
            case GeometryCollection coll:
                for (var i = 0; i < coll.NumGeometries; i++)
                {
                    AppendLinearCoordinateArrays(coll.GetGeometryN(i), list, depth + 1);
                }
                break;
            default:
                if (geometry.Coordinates.Length > 0)
                {
                    list.Add(geometry.Coordinates);
                }
                break;
        }
    }

    private static Polygon RebuildPolygonWithOrdinates(
        Polygon polygon,
        (SourceOrdinateIndex Index, OrdinateAxes Axes) context)
    {
        var shell = RebuildLinearRingWithOrdinates((LinearRing)polygon.ExteriorRing, context);
        var holes = new LinearRing[polygon.NumInteriorRings];
        for (var i = 0; i < polygon.NumInteriorRings; i++)
        {
            holes[i] = RebuildLinearRingWithOrdinates((LinearRing)polygon.GetInteriorRingN(i), context);
        }

        return polygon.Factory.CreatePolygon(shell, holes);
    }

    private static LinearRing RebuildLinearRingWithOrdinates(
        LinearRing ring,
        (SourceOrdinateIndex Index, OrdinateAxes Axes) context)
        => ring.Factory.CreateLinearRing(RebuildCoordinates(ring.Coordinates, context));

    private static LineString RebuildLineStringWithOrdinates(
        LineString line,
        (SourceOrdinateIndex Index, OrdinateAxes Axes) context)
        => line.Factory.CreateLineString(RebuildCoordinates(line.Coordinates, context));

    private static Coordinate[] RebuildCoordinates(
        Coordinate[] coords,
        (SourceOrdinateIndex Index, OrdinateAxes Axes) context)
    {
        var result = new Coordinate[coords.Length];
        for (var i = 0; i < coords.Length; i++)
        {
            var (z, m) = context.Index.Interpolate(coords[i], context.Axes);
            result[i] = context.Axes switch
            {
                OrdinateAxes.ZM => new CoordinateZM(coords[i].X, coords[i].Y, z, m),
                OrdinateAxes.Z => new CoordinateZ(coords[i].X, coords[i].Y, z),
                OrdinateAxes.M => new CoordinateM(coords[i].X, coords[i].Y, m),
                _ => new Coordinate(coords[i].X, coords[i].Y)
            };
        }

        return result;
    }

    private readonly record struct SourceSegment(Coordinate A, Coordinate B, double LenSq)
    {
        public (double DistSq, double T) Project(Coordinate target)
        {
            var dx = B.X - A.X;
            var dy = B.Y - A.Y;
            var t = Math.Clamp((((target.X - A.X) * dx) + ((target.Y - A.Y) * dy)) / LenSq, 0d, 1d);
            var projX = A.X + (t * dx);
            var projY = A.Y + (t * dy);
            var distSq = ((target.X - projX) * (target.X - projX)) + ((target.Y - projY) * (target.Y - projY));
            return (distSq, t);
        }

        public double InterpolateZ(double t)
            => !double.IsNaN(A.Z) && !double.IsNaN(B.Z) ? A.Z + (t * (B.Z - A.Z)) : (!double.IsNaN(A.Z) ? A.Z : B.Z);

        public double InterpolateM(double t)
            => !double.IsNaN(A.M) && !double.IsNaN(B.M) ? A.M + (t * (B.M - A.M)) : (!double.IsNaN(A.M) ? A.M : B.M);
    }

    private sealed class SourceOrdinateIndex
    {
        private const double ExactTolerance = 1e-9;
        private readonly STRtree<Coordinate> _vertexTree;
        private readonly STRtree<SourceSegment> _segmentTree;
        private static readonly IItemDistance<Envelope, SourceSegment> _segmentDistance = new SegmentItemDistance();

        private SourceOrdinateIndex(STRtree<Coordinate> vertexTree, STRtree<SourceSegment> segmentTree)
        {
            _vertexTree = vertexTree;
            _segmentTree = segmentTree;
        }

        public static SourceOrdinateIndex Build(List<Coordinate[]> sourceRings)
        {
            var vertexTree = new STRtree<Coordinate>();
            var segmentTree = new STRtree<SourceSegment>();
            foreach (var ring in sourceRings)
            {
                AddRing(ring, vertexTree, segmentTree);
            }

            vertexTree.Build();
            segmentTree.Build();
            return new SourceOrdinateIndex(vertexTree, segmentTree);
        }

        public (double Z, double M) Interpolate(Coordinate target, OrdinateAxes axes)
        {
            var z = target.Z;
            var m = target.M;
            var needZ = axes.HasFlag(OrdinateAxes.Z) && double.IsNaN(z);
            var needM = axes.HasFlag(OrdinateAxes.M) && double.IsNaN(m);
            if (!needZ && !needM)
            {
                return (z, m);
            }

            if (TryMatchVertex(target) is { } matched)
            {
                if (needZ) z = matched.Z;
                if (needM) m = matched.M;
                return (z, m);
            }

            return InterpolateFromNearestSegment(target, (z, m), axes);
        }

        private Coordinate? TryMatchVertex(Coordinate target)
        {
            if (_vertexTree.IsEmpty)
            {
                return null;
            }

            var env = new Envelope(target.X - ExactTolerance, target.X + ExactTolerance, target.Y - ExactTolerance, target.Y + ExactTolerance);
            foreach (var src in _vertexTree.Query(env))
            {
                if (Math.Abs(src.X - target.X) <= ExactTolerance && Math.Abs(src.Y - target.Y) <= ExactTolerance)
                {
                    return src;
                }
            }

            return null;
        }

        private (double Z, double M) InterpolateFromNearestSegment(
            Coordinate target,
            (double Z, double M) current,
            OrdinateAxes axes)
        {
            if (_segmentTree.IsEmpty)
            {
                return current;
            }

            var queryEnv = new Envelope(target.X, target.X, target.Y, target.Y);
            var queryItem = new SourceSegment(target, target, 0d);
            var nearest = _segmentTree.NearestNeighbour(queryEnv, queryItem, _segmentDistance);
            var (_, t) = nearest.Project(target);
            var z = axes.HasFlag(OrdinateAxes.Z) && double.IsNaN(current.Z) ? nearest.InterpolateZ(t) : current.Z;
            var m = axes.HasFlag(OrdinateAxes.M) && double.IsNaN(current.M) ? nearest.InterpolateM(t) : current.M;
            return (z, m);
        }

        private static void AddRing(Coordinate[] ring, STRtree<Coordinate> vertexTree, STRtree<SourceSegment> segmentTree)
        {
            for (var i = 0; i < ring.Length; i++)
            {
                var c = ring[i];
                vertexTree.Insert(new Envelope(c.X, c.X, c.Y, c.Y), c);
                if (i + 1 >= ring.Length)
                {
                    continue;
                }

                var next = ring[i + 1];
                var dx = next.X - c.X;
                var dy = next.Y - c.Y;
                var lenSq = (dx * dx) + (dy * dy);
                if (lenSq > double.Epsilon)
                {
                    segmentTree.Insert(new Envelope(c.X, next.X, c.Y, next.Y), new SourceSegment(c, next, lenSq));
                }
            }
        }

        private sealed class SegmentItemDistance : IItemDistance<Envelope, SourceSegment>
        {
            public double Distance(IBoundable<Envelope, SourceSegment> item1, IBoundable<Envelope, SourceSegment> item2)
            {
                if (item1.Item is { LenSq: > 0 } seg1 && item2.Item is { LenSq: 0 } q1)
                {
                    return Math.Sqrt(seg1.Project(q1.A).DistSq);
                }

                if (item2.Item is { LenSq: > 0 } seg2 && item1.Item is { LenSq: 0 } q2)
                {
                    return Math.Sqrt(seg2.Project(q2.A).DistSq);
                }

                return item1.Bounds.Distance(item2.Bounds);
            }
        }
    }
}
