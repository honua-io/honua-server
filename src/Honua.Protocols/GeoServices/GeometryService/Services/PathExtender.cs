// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

[Flags]
internal enum PathEnds
{
    None = 0,
    From = 1,
    To = 2,
    Both = From | To
}

// Extends the first and last segment of a path in a straight line to the nearest point of another line.
internal static class PathExtender
{
    // Returns the same path when neither end reaches the line.
    public static Geometry Extend(Geometry path, Geometry line, PathEnds ends)
    {
        var coordinates = CoordinateArrays.RemoveRepeatedPoints(path.Coordinates);
        if (coordinates.Length < 2)
        {
            return path;
        }

        var start = ends.HasFlag(PathEnds.From) ? Reach((coordinates[1], coordinates[0]), line) : [];
        var end = ends.HasFlag(PathEnds.To) ? Reach((coordinates[^2], coordinates[^1]), line) : [];
        return start.Length + end.Length == 0
            ? path
            : path.Factory.CreateLineString([.. start, .. path.Coordinates, .. end]);
    }

    private static Coordinate[] Reach((Coordinate Previous, Coordinate End) segment, Geometry line)
    {
        if (Direction(segment.Previous, segment.End) is not { } direction)
        {
            return [];
        }

        var origin = segment.End;
        var combined = new Envelope(origin);
        combined.ExpandToInclude(line.EnvelopeInternal);
        var reach = 2d * (combined.Width + combined.Height);
        var far = new Coordinate(origin.X + (direction.X * reach), origin.Y + (direction.Y * reach));
        if (!far.IsValid)
        {
            return [];
        }

        return Hits(new LineSegment(origin, far), line).MinBy(hit => hit.Distance(origin)) is { } nearest ? [nearest] : [];
    }

    // Halves the ordinates first, so the difference of two extreme coordinates stays finite.
    private static Coordinate? Direction(Coordinate from, Coordinate to)
    {
        var dx = (to.X * 0.5d) - (from.X * 0.5d);
        var dy = (to.Y * 0.5d) - (from.Y * 0.5d);
        var scale = Math.Max(Math.Abs(dx), Math.Abs(dy));
        if (!double.IsFinite(scale) || NumericTolerance.IsEffectivelyZero(scale))
        {
            return null;
        }

        var norm = double.Hypot(dx / scale, dy / scale);
        return new Coordinate(dx / scale / norm, dy / scale / norm);
    }

    private static IEnumerable<LineSegment> Segments(Geometry line)
        => LinearComponentExtracter.GetLines(line)
            .Select(static part => part.Coordinates)
            .SelectMany(static coordinates => coordinates.Zip(coordinates.Skip(1), static (from, to) => new LineSegment(from, to)));

    private static List<Coordinate> Hits(LineSegment ray, Geometry line)
    {
        var intersector = new RobustLineIntersector();
        var hits = new List<Coordinate>();
        foreach (var segment in Segments(line))
        {
            intersector.ComputeIntersection(ray.P0, ray.P1, segment.P0, segment.P1);
            for (var i = 0; i < intersector.IntersectionNum; i++)
            {
                hits.Add(new Coordinate(intersector.GetIntersection(i).X, intersector.GetIntersection(i).Y));
            }
        }

        return hits;
    }
}
