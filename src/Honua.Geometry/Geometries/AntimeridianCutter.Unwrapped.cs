// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;

namespace Honua.Core.Geometries;

// A polygon that crosses the antimeridian reads as its wide complement in longitudes of -180 to 180. In unwrapped
// longitudes, such as 170 to 190, its rings can be judged, assembled and repaired by their real area.
public static partial class AntimeridianCutter
{
    // Null when no polygon crosses. A polygon with a ring that cannot be unwrapped, such as one around a pole, is kept as it is.
    internal static Geometry? UnwrapStoredGeometry(Geometry geometry, int targetSrid)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return AsGeographic(geometry, targetSrid) is { } geographic && HasLongEdge(geographic)
            ? UnwrapPolygons(geographic, geographic.SRID, depth: 0)
            : null;
    }

    // Null when a polygon cannot be cut, because its unwrapped longitudes would then be out of range.
    internal static Geometry? CutUnwrapped(Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return CutUnwrapped(geometry, geometry.SRID, depth: 0);
    }

    // Each ring in unwrapped longitudes, all within one turn, so a hole lies inside the shell that holds it unless the rings cover every longitude.
    internal static IReadOnlyList<Coordinate[]> UnwrapRings(IReadOnlyList<Coordinate[]> rings)
    {
        ArgumentNullException.ThrowIfNull(rings);
        var unwrapped = rings.Select(static ring => TryUnwrapRing(ring) ?? [.. ring.Select(static coordinate => coordinate.Copy())]).ToArray();
        var spans = unwrapped.Where(static ring => ring.Length > 0)
            .Select(static ring => (West: ring.Min(static c => c.X), East: ring.Max(static c => c.X)))
            .ToArray();
        if (spans.Length == 0)
        {
            return unwrapped;
        }

        var seam = FindUncoveredLongitude(spans) ?? spans.MaxBy(static span => span.East - span.West).West;
        foreach (var ring in unwrapped.Where(static ring => ring.Length > 0))
        {
            var shift = 360d * Math.Ceiling((seam - ring.Min(static c => c.X)) / 360d);
            Array.ForEach(ring, coordinate => coordinate.X += shift);
        }

        return unwrapped;
    }

    // The same positions in longitudes of -180 to 180.
    internal static void WrapLongitudes(Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        geometry.Apply(new WrapLongitudeFilter());
        geometry.GeometryChanged();
    }

    private static double? FindUncoveredLongitude(IEnumerable<(double West, double East)> spans)
    {
        var turned = spans
            .Select(static span => (West: span.West - (360d * Math.Floor(span.West / 360d)), Width: span.East - span.West))
            .OrderBy(static span => span.West)
            .ToArray();
        var coveredTo = turned.Max(static span => span.West + span.Width) - 360d;
        foreach (var (west, width) in turned)
        {
            if (west > coveredTo)
            {
                return (west + coveredTo) / 2d;
            }

            coveredTo = Math.Max(coveredTo, west + width);
        }

        return null;
    }

    private static Geometry? UnwrapPolygons(Geometry geometry, int srid, int depth)
    {
        EnsureDepth(depth);
        Geometry unwrapped;
        switch (geometry)
        {
            case Polygon polygon:
                unwrapped = UnwrapIfCrossing(polygon);
                break;
            case MultiPolygon multiPolygon:
                unwrapped = multiPolygon.Factory.CreateMultiPolygon([.. multiPolygon.Geometries.Cast<Polygon>().Select(UnwrapIfCrossing)]);
                break;
            case GeometryCollection collection and not (MultiPoint or MultiLineString):
                unwrapped = collection.Factory.CreateGeometryCollection(
                    [.. collection.Geometries.Select(child => UnwrapPolygons(child, srid, depth + 1) ?? child)]);
                break;
            default:
                return null;
        }

        unwrapped.SRID = srid;
        return unwrapped;
    }

    private static Polygon UnwrapIfCrossing(Polygon polygon)
        => HasLongEdge(polygon) && TryUnwrapWithHoles(polygon) is { } unwrapped && !GoesTheLongWay(polygon, unwrapped)
            ? unwrapped
            : (Polygon)polygon.Copy();

    // A mask with holes along its length: only the long way round is it valid, or do its holes lie in the shell.
    private static bool GoesTheLongWay(Polygon written, Polygon unwrapped)
        => !unwrapped.IsValid && (written.IsValid || (HolesLieWithinShell(written) && !HolesLieWithinShell(unwrapped)));

    internal static bool HolesLieWithinShell(Polygon polygon)
        => polygon.InteriorRings.All(hole => polygon.EnvelopeInternal.Contains(hole.EnvelopeInternal));

    // A hole that cannot be unwrapped, such as a line from -180 to 180, keeps its written longitudes.
    private static Polygon? TryUnwrapWithHoles(Polygon polygon)
    {
        if (TryUnwrapPolygon(polygon) is { } unwrapped)
        {
            return unwrapped;
        }

        var shell = (LinearRing)polygon.ExteriorRing;
        return TryUnwrapPolygon(polygon.Factory.CreatePolygon(shell)) is { } unwrappedShell
            ? polygon.Factory.CreatePolygon(
                (LinearRing)unwrappedShell.ExteriorRing,
                [.. polygon.InteriorRings.Select(hole => (LinearRing)(
                    TryUnwrapPolygon(polygon.Factory.CreatePolygon(shell, [(LinearRing)hole]))?.GetInteriorRingN(0) ?? hole.Copy()))])
            : null;
    }

    private static Geometry? CutUnwrapped(Geometry geometry, int srid, int depth)
    {
        EnsureDepth(depth);
        switch (geometry)
        {
            case LineString line:
                return CutLineString(line, srid);
            case MultiLineString lines:
                return CutMultiLineString(lines, srid);
            case Polygon or MultiPolygon:
                return CutUnwrappedPolygons(geometry, srid);
            case GeometryCollection collection and not MultiPoint:
                var parts = collection.Geometries.Select(child => CutUnwrapped(child, srid, depth + 1)).ToArray();
                if (parts.Contains(null))
                {
                    return null;
                }

                var result = collection.Factory.CreateGeometryCollection(parts!);
                result.SRID = srid;
                return result;
            default:
                return geometry;
        }
    }

    private static Geometry? CutUnwrappedPolygons(Geometry geometry, int srid)
    {
        var pieces = new List<Polygon>();
        for (var index = 0; index < geometry.NumGeometries; index++)
        {
            var polygon = (Polygon)geometry.GetGeometryN(index);
            if (!polygon.IsEmpty && !CutIntoBands(polygon, pieces))
            {
                return null;
            }
        }

        if (pieces.Count == 0)
        {
            return geometry;
        }

        Geometry result = pieces.Count == 1 ? pieces[0] : geometry.Factory.CreateMultiPolygon([.. pieces]);
        result.SRID = srid;
        return result;
    }

    private sealed class WrapLongitudeFilter : ICoordinateSequenceFilter
    {
        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            var longitude = seq.GetX(i);
            var turns = longitude > 180d ? Math.Ceiling((longitude - 180d) / 360d)
                : longitude < -180d ? Math.Floor((longitude + 180d) / 360d)
                : 0d;
            seq.SetX(i, longitude - (turns * 360d));
        }
    }
}
