// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.Distance;

namespace Honua.Core.Geometries;

// The planar distance NTS's DistanceOp returns, found with an index, a work budget and cancellation.
public static class GeometryDistance
{
    // Comparing two runs of up to seven segments costs about as much as this many vertices.
    private const int VerticesPerRunComparison = 100;

    // Looking a point up in a polygon costs about as much as this many vertices, besides those of the polygon.
    private const int VerticesPerLookup = 20;

    public static double Between(Geometry first, Geometry second, GeometryWorkBudget budget)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ArgumentNullException.ThrowIfNull(budget);

        if (first.IsEmpty || second.IsEmpty || HasPartInside(first, second, budget) || HasPartInside(second, first, budget))
        {
            return 0d;
        }

        var measure = new RunDistance(budget);
        var nearest = FacetSequenceTreeBuilder.BuildSTRtree(first)
            .NearestNeighbour(FacetSequenceTreeBuilder.BuildSTRtree(second), measure);
        return nearest is null ? double.MaxValue : nearest[0].Distance(nearest[1]);
    }

    // Without crossing boundaries, a part lies inside an area when any one of its points does.
    private static bool HasPartInside(Geometry area, Geometry other, GeometryWorkBudget budget)
    {
        var polygons = new STRtree<Polygon>();
        foreach (var polygon in PolygonExtracter.GetPolygons(area).Cast<Polygon>())
        {
            polygons.Insert(polygon.EnvelopeInternal, polygon);
        }

        return !polygons.IsEmpty && ConnectedElementLocationFilter.GetLocations(other)
            .Any(part => polygons.Query(new Envelope(part.Coordinate)).Any(polygon => Covers(polygon, part.Coordinate, budget)));
    }

    private static bool Covers(Polygon polygon, Coordinate point, GeometryWorkBudget budget)
    {
        budget.Take(VerticesPerLookup + (long)polygon.NumPoints);
        return new PointLocator().Locate(point, polygon) != Location.Exterior;
    }

    private sealed class RunDistance(GeometryWorkBudget budget) : IItemDistance<Envelope, FacetSequence>
    {
        public double Distance(IBoundable<Envelope, FacetSequence> first, IBoundable<Envelope, FacetSequence> second)
        {
            budget.Take(VerticesPerRunComparison);
            return first.Item.Distance(second.Item);
        }
    }
}
