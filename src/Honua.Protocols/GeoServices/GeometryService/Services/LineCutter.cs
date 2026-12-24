// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Noding;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

// Splits each path of a polyline at the points where the cutter meets it. A path is not split
// where it crosses itself or another path.
internal static class LineCutter
{
    // Returns no pieces when the cutter splits no path.
    public static Geometry[] Cut(Geometry target, Geometry cutter)
    {
        var paths = SegmentStrings(target);
        new MCIndexSegmentSetMutualIntersector(SegmentStrings(cutter))
            .Process(paths, new IntersectionAdder(new RobustLineIntersector()));

        var sliverLength = (target.Length * 1e-9) + 1e-12;
        var pieces = paths
            .SelectMany(path => Split(path, sliverLength))
            .Select(piece => (Geometry)target.Factory.CreateLineString([.. piece]))
            .ToArray();
        return pieces.Length > paths.Length ? pieces : [];
    }

    private static NodedSegmentString[] SegmentStrings(Geometry geometry)
        => LinearComponentExtracter.GetLines(geometry)
            .Select(static line => CoordinateArrays.RemoveRepeatedPoints(line.Coordinates))
            .Where(static coordinates => coordinates.Length > 1)
            .Select(static coordinates => new NodedSegmentString(coordinates, null))
            .ToArray();

    private static List<List<Coordinate>> Split(NodedSegmentString path, double sliverLength)
    {
        var vertices = path.Coordinates;
        var pieces = new List<List<Coordinate>> { new() { vertices[0] } };
        var next = 1;
        foreach (var cut in path.NodeList.Cast<SegmentNode>())
        {
            for (; next <= cut.SegmentIndex; next++)
            {
                AppendDistinct(pieces[^1], vertices[next]);
            }

            AppendDistinct(pieces[^1], cut.Coord);
            if (!IsSliver(pieces[^1], sliverLength))
            {
                pieces.Add([cut.Coord]);
            }
        }

        for (; next < vertices.Length; next++)
        {
            AppendDistinct(pieces[^1], vertices[next]);
        }

        if (pieces.Count > 1 && IsSliver(pieces[^1], sliverLength))
        {
            pieces[^2].AddRange(pieces[^1].Skip(1));
            pieces.RemoveAt(pieces.Count - 1);
        }

        // The start of a closed path is not a cut unless the cutter passes through it.
        var isCutAtStart = path.NodeList.Cast<SegmentNode>().Any(cut => cut.Coord.Distance(vertices[0]) <= sliverLength);
        if (path.IsClosed && !isCutAtStart && pieces.Count > 1)
        {
            pieces[^1].AddRange(pieces[0].Skip(1));
            pieces.RemoveAt(0);
        }

        return pieces;
    }

    private static void AppendDistinct(List<Coordinate> piece, Coordinate next)
    {
        if (!piece[^1].Equals2D(next))
        {
            piece.Add(next);
        }
    }

    // Rounding can put a crossing next to the vertex it belongs to.
    private static bool IsSliver(List<Coordinate> piece, double sliverLength)
        => piece.Count == 1 || (piece.Count == 2 && piece[0].Distance(piece[1]) <= sliverLength);
}
