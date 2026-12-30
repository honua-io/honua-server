// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Db.Postgres.Features.FileImport;

// A shapefile marks a ring's role only by its orientation: clockwise rings are shells, counter-clockwise rings
// are holes, in any order. Polygons are assembled from the record's own rings: each hole goes to the smallest
// shell that covers it, a hole whose interior overlaps a shell stays with that shell, and a counter-clockwise ring outside every
// shell is a shell written the wrong way round. The library's own reading is kept when valid, since a misassigned
// hole always leaves it invalid. A valid assembly is stored as read; anything else is repaired by
// the geometry fixer, the same structure rule the rest of file import uses, and reported as repaired. A shape that
// crosses the antimeridian the short way is assembled in unwrapped longitudes, where its shells cover their holes.
internal static class ShapefilePolygons
{
    public static IFeature Normalize(IFeature feature, Func<IReadOnlyList<Coordinate[]>> sourceRings, int? sourceSrid = null)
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

        var crosses = sourceSrid is { } srid && GeographicSridClassifier.IsGeographicSrid(srid)
            && AntimeridianCutter.CrossesAntimeridian(feature.Geometry);
        try
        {
            var rings = sourceRings();
            if (!HasOnlyFiniteCoordinates(feature.Geometry, rings))
            {
                return new RejectedSourceRow(
                    feature.Attributes,
                    ImportRowCategories.InvalidGeometry,
                    "the shape has a coordinate that is NaN or infinite");
            }

            return crosses ? RebuildUnwrapped(feature, rings) : Rebuild(feature, rings);
        }
        catch (RingNestingLimitException ex)
        {
            return new RejectedSourceRow(feature.Attributes, ImportRowCategories.GeometryTooLarge, ex.Message);
        }
    }

    // A ring cannot be left out: without its hole or its shell the shape would cover other ground.
    // The rings carry no M, so the library's reading is checked too.
    private static bool HasOnlyFiniteCoordinates(NtsGeometry read, IReadOnlyList<Coordinate[]> rings)
        => FiniteCoordinateValidator.HasOnlyFiniteCoordinates(read) && rings.All(HasOnlyFiniteCoordinates);

    private enum RingWinding
    {
        Standard,
        Inverted
    }

    private static IFeature RebuildUnwrapped(IFeature feature, IReadOnlyList<Coordinate[]> rings)
    {
        var unwrapped = AntimeridianCutter.UnwrapRings(rings);
        var (written, asWritten) = Assemble(rings, feature.Geometry, RingWinding.Standard);
        if (asWritten && (written.IsValid || (HasHoleInLongPolygon(written) && !FitsWithoutChange(unwrapped, feature.Geometry))))
        {
            return Rebuild(feature, rings);
        }

        var rebuilt = Rebuild(feature, unwrapped);
        if (rebuilt.Geometry is { } geometry)
        {
            if (rebuilt is RepairedSourceGeometryFeature repaired)
            {
                repaired.CrossesAntimeridian = StreamingFileImportService.StraddlesAntimeridian(geometry.EnvelopeInternal);
            }

            AntimeridianCutter.WrapLongitudes(geometry);
        }

        return rebuilt;
    }

    private static bool FitsWithoutChange(IReadOnlyList<Coordinate[]> rings, NtsGeometry read)
        => Assemble(rings, read, RingWinding.Standard).AsWritten;

    private static bool HasHoleInLongPolygon(NtsGeometry written)
        => Enumerable.Range(0, written.NumGeometries).Select(index => (Polygon)written.GetGeometryN(index))
            .Any(static polygon => polygon.NumInteriorRings > 0
                && AntimeridianCutter.HolesLieWithinShell(polygon) && AntimeridianCutter.CrossesAntimeridian(polygon));

    private static IFeature Rebuild(IFeature feature, IReadOnlyList<Coordinate[]> rings)
    {
        var read = feature.Geometry;
        var (assembled, asWritten) = rings.Count > 0 ? Assemble(rings, read, RingWinding.Standard) : (read, false);
        if (assembled.IsEmpty)
        {
            return UnreadableSourceFeature.Unplaced("every ring of the shape has fewer than 4 points");
        }

        if (asWritten && assembled.IsValid)
        {
            feature.Geometry = assembled;
            return feature;
        }

        if (rings.Count > 0 && TryRebuildInverted(feature, rings) is { } inverted)
        {
            return inverted;
        }

        return FixOrReject(feature, assembled);
    }

    private static IFeature? TryRebuildInverted(IFeature feature, IReadOnlyList<Coordinate[]> rings)
    {
        var (inverted, asWritten) = Assemble(rings, feature.Geometry, RingWinding.Inverted);
        if (!asWritten || !inverted.IsValid || inverted.IsEmpty)
        {
            return null;
        }

        return ImportGeometryRepair.LimitReason(inverted) is { } tooComplex
            ? new RejectedSourceRow(feature.Attributes, ImportRowCategories.GeometryTooLarge, tooComplex)
            : new RepairedSourceGeometryFeature(inverted, feature.Attributes);
    }

    private static IFeature FixOrReject(IFeature feature, NtsGeometry assembled)
    {
        if (ImportGeometryRepair.LimitReason(assembled) is { } tooComplex)
        {
            return new RejectedSourceRow(feature.Attributes, ImportRowCategories.GeometryTooLarge, tooComplex);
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

    private static (NtsGeometry Geometry, bool AsWritten) Assemble(
        IReadOnlyList<Coordinate[]> rings,
        NtsGeometry read,
        RingWinding winding)
    {
        var factory = read.Factory;
        var shells = new List<LinearRing>();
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
            var isHole = winding == RingWinding.Standard
                ? Orientation.IsCCW(ring.CoordinateSequence)
                : !Orientation.IsCCW(ring.CoordinateSequence);
            (isHole ? holes : shells).Add(ring);
        }

        var polygons = BuildPolygons(shells, holes);
        asWritten &= polygons.Count == shells.Count;
        NtsGeometry assembled = factory.CreateMultiPolygon([.. polygons]);
        assembled.SRID = read.SRID;
        return (assembled, asWritten);
    }

    // One polygon for each shell, then one for each counter-clockwise ring outside every shell.
    private static List<Polygon> BuildPolygons(List<LinearRing> shells, List<LinearRing> holes)
    {
        var holesByShell = new Dictionary<LinearRing, List<LinearRing>>(ReferenceEqualityComparer.Instance);
        shells.ForEach(shell => holesByShell[shell] = []);
        var outsideEveryShell = AssignHoles(holesByShell, holes);
        return [.. shells.Select(shell => ToPolygon(shell, holesByShell[shell])), .. outsideEveryShell.Select(ring => ToPolygon(ring, []))];
    }

    private static List<LinearRing> AssignHoles(Dictionary<LinearRing, List<LinearRing>> holesByShell, List<LinearRing> holes)
    {
        var outsideEveryShell = new List<LinearRing>();
        if (holes.Count == 0)
        {
            return outsideEveryShell;
        }

        var factory = holes[0].Factory;
        var lookup = new ShellContainmentLookup([.. holesByShell.Keys], factory, new RingCoverageTester(RingCoverageTester.DefaultWorkLimit));
        foreach (var hole in holes)
        {
            var area = factory.CreatePolygon(hole);
            var owner = lookup.FindSmallestShellCovering(area) ?? lookup.FindSmallestShellOverlapping(area);
            (owner is null ? outsideEveryShell : holesByShell[owner]).Add(hole);
        }

        return outsideEveryShell;
    }

    private static Polygon ToPolygon(LinearRing shell, List<LinearRing> holes)
        => shell.Factory.CreatePolygon(CounterClockwise(shell), [.. holes.Select(hole => (LinearRing)CounterClockwise(hole).Reverse())]);

    private static LinearRing CounterClockwise(LinearRing ring)
        => Orientation.IsCCW(ring.CoordinateSequence) ? ring : (LinearRing)ring.Reverse();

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

    private static bool HasOnlyFiniteCoordinates(Coordinate[] ring)
        => ring.All(point => double.IsFinite(point.X) && double.IsFinite(point.Y) && !double.IsInfinity(point.Z));

    private static Coordinate[] Close(Coordinate[] ring)
        => ring.Length >= 3 && !ring[0].Equals2D(ring[^1]) ? [.. ring, ring[0].Copy()] : ring;
}

// A feature whose source geometry was invalid and was rebuilt while reading; the import counts it as repaired.
internal sealed class RepairedSourceGeometryFeature(NtsGeometry geometry, IAttributesTable attributes) : IFeature
{
    public NtsGeometry? Geometry { get; set; } = geometry;

    // The repair can already part the shape at the antimeridian, so the cut that follows adds no part.
    public bool CrossesAntimeridian { get; set; }

    public Envelope? BoundingBox { get; set; }

    public IAttributesTable Attributes { get; set; } = attributes;
}
