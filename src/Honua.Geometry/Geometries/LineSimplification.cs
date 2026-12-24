// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;

namespace Honua.Core.Geometries;

// Work allowed for one request: each unit is one distance from a vertex to a candidate segment.
public sealed class LineSimplificationBudget(long distanceChecks, CancellationToken cancellationToken)
{
    private long _remaining = distanceChecks;

    public bool IsSpent => _remaining < 0;

    internal bool TryTake(int checks)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _remaining -= checks;
        return !IsSpent;
    }
}

public sealed class LineSimplificationLimitException()
    : InvalidOperationException("Simplifying the geometry needs more work than one request may use.");

// Douglas-Peucker line simplification with a distance-check budget and cancellation.
public static class LineSimplification
{
    public static Geometry Simplify(Geometry geometry, double tolerance, LineSimplificationBudget budget)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(budget);

        return geometry.IsEmpty
            ? geometry.Copy()
            : new SimplifyingTransformer(tolerance, budget).Transform(geometry);
    }

    private static Coordinate[] SimplifyLine(Coordinate[] vertices, double tolerance, LineSimplificationBudget budget)
    {
        var kept = new bool[vertices.Length];
        kept[0] = kept[^1] = true;
        var openSections = new Stack<(int First, int Last)>();
        openSections.Push((0, vertices.Length - 1));
        while (openSections.TryPop(out var section))
        {
            if (section.Last - section.First < 2)
            {
                continue;
            }

            if (!budget.TryTake(section.Last - section.First - 1))
            {
                throw new LineSimplificationLimitException();
            }

            var (farthest, distance) = FarthestVertex(vertices, section);
            if (distance > tolerance)
            {
                kept[farthest] = true;
                openSections.Push((farthest, section.Last));
                openSections.Push((section.First, farthest));
            }
        }

        return vertices.Where((_, i) => kept[i]).Select(static vertex => vertex.Copy()).ToArray();
    }

    private static (int Index, double Distance) FarthestVertex(Coordinate[] vertices, (int First, int Last) section)
    {
        var chord = new LineSegment(vertices[section.First], vertices[section.Last]);
        var farthest = section.First;
        var maxDistance = -1d;
        for (var i = section.First + 1; i < section.Last; i++)
        {
            var distance = chord.Distance(vertices[i]);
            if (distance > maxDistance)
            {
                (farthest, maxDistance) = (i, distance);
            }
        }

        return (farthest, maxDistance);
    }

    // A ring starts at an arbitrary vertex, so that vertex is also dropped when its neighbours cover it.
    private static Coordinate[] SimplifyRingStart(Coordinate[] ring, double tolerance)
        => ring.Length >= 4 && new LineSegment(ring[1], ring[^2]).Distance(ring[0]) <= tolerance
            ? [.. ring[1..^1], ring[1].Copy()]
            : ring;

    private sealed class SimplifyingTransformer(double tolerance, LineSimplificationBudget budget) : GeometryTransformer
    {
        protected override CoordinateSequence TransformCoordinates(CoordinateSequence coords, Geometry parent)
        {
            var vertices = coords.ToCoordinateArray();
            if (vertices.Length > 0)
            {
                vertices = SimplifyLine(vertices, tolerance, budget);
                if (parent is LinearRing)
                {
                    vertices = SimplifyRingStart(vertices, tolerance);
                }
            }

            return Factory.CoordinateSequenceFactory.Create(vertices);
        }

        protected override Geometry? TransformPolygon(Polygon geom, Geometry parent)
        {
            if (geom.IsEmpty)
            {
                return null;
            }

            var simplified = base.TransformPolygon(geom, parent);
            return parent is MultiPolygon ? simplified : RepairArea(simplified);
        }

        // A hole or shell that collapses to a line is dropped.
        protected override Geometry? TransformLinearRing(LinearRing geom, Geometry parent)
        {
            var simplified = base.TransformLinearRing(geom, parent);
            return parent is Polygon && simplified is not LinearRing ? null : simplified;
        }

        protected override Geometry TransformMultiPolygon(MultiPolygon geom, Geometry parent)
            => RepairArea(base.TransformMultiPolygon(geom, parent));

        private static Geometry RepairArea(Geometry area)
            => area is { Dimension: Dimension.Surface, IsValid: true } ? area : area.Buffer(0d);
    }
}
