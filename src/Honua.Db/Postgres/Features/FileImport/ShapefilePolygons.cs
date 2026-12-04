// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Index.Strtree;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Db.Postgres.Features.FileImport;

// A shapefile marks a ring's role only by its orientation: clockwise rings are shells, counter-clockwise rings
// are holes, in any order. Polygons are assembled from the record's own rings: each hole goes to the smallest
// shell that covers it, a hole whose interior overlaps a shell stays with that shell, and a counter-clockwise ring outside every
// shell is a shell written the wrong way round. The library's own reading is kept when valid, since a misassigned
// hole always leaves it invalid. A valid assembly is stored as read; anything else is repaired by
// the geometry fixer, the same structure rule the rest of file import uses, and reported as repaired.
internal static class ShapefilePolygons
{
    private const string InteriorsOverlap = "T********";

    public static IFeature Normalize(IFeature feature, Func<IReadOnlyList<Coordinate[]>> sourceRings)
    {
        if (feature.Geometry is not (Polygon or MultiPolygon) || feature.Geometry.IsEmpty)
        {
            return feature;
        }

        if (feature.Geometry.IsValid)
        {
            feature.Geometry = ShellsCounterClockwise(feature.Geometry);
            return feature;
        }

        var rings = sourceRings();
        var (assembled, asWritten) = rings.Count > 0
            ? Assemble(rings, feature.Geometry)
            : (feature.Geometry, false);
        if (assembled.IsEmpty)
        {
            return UnreadableSourceFeature.Unplaced("every ring of the shape has fewer than 4 points");
        }

        if (asWritten && assembled.IsValid)
        {
            feature.Geometry = assembled;
            return feature;
        }

        var repaired = GeometryFixer.Fix(assembled);
        repaired.SRID = feature.Geometry.SRID;
        if (repaired.IsEmpty)
        {
            feature.Geometry = assembled;
            return feature;
        }

        return new RepairedSourceGeometryFeature(repaired, feature.Attributes);
    }

    private static (NtsGeometry Geometry, bool AsWritten) Assemble(IReadOnlyList<Coordinate[]> rings, NtsGeometry read)
    {
        var factory = read.Factory;
        var shells = new List<ShellRing>();
        var holes = new List<LinearRing>();
        var asWritten = true;
        foreach (var written in rings)
        {
            var closed = Close(written);
            asWritten &= closed.Length == written.Length && closed.Length >= 4;
            if (closed.Length < 4)
            {
                continue;
            }

            var ring = factory.CreateLinearRing(closed);
            if (Orientation.IsCCW(ring.CoordinateSequence))
            {
                holes.Add(ring);
            }
            else
            {
                shells.Add(new ShellRing(ring));
            }
        }

        asWritten &= AssignHoles(shells, holes);
        var polygons = shells.Select(shell => shell.ToPolygon()).ToArray();
        NtsGeometry assembled = factory.CreateMultiPolygon(polygons);
        assembled.SRID = read.SRID;
        return (assembled, asWritten);
    }

    // Returns whether every counter-clockwise ring found a shell, so no ring had to change its role.
    private static bool AssignHoles(List<ShellRing> shells, List<LinearRing> holes)
    {
        var index = new STRtree<ShellRing>();
        shells.ForEach(shell => index.Insert(shell.Area.EnvelopeInternal, shell));
        var outsideEveryShell = new List<LinearRing>();
        foreach (var hole in holes)
        {
            var candidates = index.Query(hole.EnvelopeInternal);
            var holeArea = hole.Factory.CreatePolygon(hole);
            var owner = SmallestShell(candidates, shell => shell.Area.Covers(hole))
                ?? SmallestShell(candidates, shell => shell.Area.Relate(holeArea, InteriorsOverlap));
            if (owner is null)
            {
                outsideEveryShell.Add(hole);
            }
            else
            {
                owner.Holes.Add(hole);
            }
        }

        shells.AddRange(outsideEveryShell.Select(ring => new ShellRing(ring)));
        return outsideEveryShell.Count == 0;
    }

    private static ShellRing? SmallestShell(IEnumerable<ShellRing> shells, Func<ShellRing, bool> holds)
        => shells.Where(holds).MinBy(shell => shell.Area.Area);

    private static NtsGeometry ShellsCounterClockwise(NtsGeometry geometry)
    {
        var factory = geometry.Factory;
        var polygons = new Polygon[geometry.NumGeometries];
        for (var index = 0; index < polygons.Length; index++)
        {
            var polygon = (Polygon)geometry.GetGeometryN(index);
            polygons[index] = polygon.Shell.IsCCW ? polygon : factory.CreatePolygon((LinearRing)polygon.Shell.Reverse(), polygon.Holes);
        }

        NtsGeometry oriented = geometry is Polygon ? polygons[0] : factory.CreateMultiPolygon(polygons);
        oriented.SRID = geometry.SRID;
        return oriented;
    }

    private static Coordinate[] Close(Coordinate[] ring)
        => ring.Length >= 3 && !ring[0].Equals2D(ring[^1]) ? [.. ring, ring[0].Copy()] : ring;

    private sealed class ShellRing(LinearRing ring)
    {
        public Polygon Area { get; } = ring.Factory.CreatePolygon(ring);

        public List<LinearRing> Holes { get; } = [];

        public Polygon ToPolygon()
            => ring.Factory.CreatePolygon(CounterClockwise(ring), [.. Holes.Select(hole => (LinearRing)CounterClockwise(hole).Reverse())]);

        private static LinearRing CounterClockwise(LinearRing ring)
            => Orientation.IsCCW(ring.CoordinateSequence) ? ring : (LinearRing)ring.Reverse();
    }
}

// A feature whose source geometry was invalid and was rebuilt while reading; the import counts it as repaired.
internal sealed class RepairedSourceGeometryFeature(NtsGeometry geometry, IAttributesTable attributes) : IFeature
{
    public NtsGeometry? Geometry { get; set; } = geometry;

    public Envelope? BoundingBox { get; set; }

    public IAttributesTable Attributes { get; set; } = attributes;
}
