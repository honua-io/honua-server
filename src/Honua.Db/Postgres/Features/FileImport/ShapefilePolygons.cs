// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Db.Postgres.Features.FileImport;

// Shapefile polygons are read with their rings as written. The shapefile library classifies shells and holes
// by ring orientation, so a self-intersecting ring or a ring written the wrong way round gives an invalid
// polygon. Such a polygon is rebuilt with the even-odd rule: each ring is repaired on its own and the ring
// areas are combined by symmetric difference, so a hole cuts the shell it lies in whatever its orientation.
internal static class ShapefilePolygons
{
    public static IFeature Normalize(IFeature feature)
    {
        if (feature.Geometry is not (Polygon or MultiPolygon) || feature.Geometry.IsEmpty)
        {
            return feature;
        }

        if (feature.Geometry.IsValid)
        {
            feature.Geometry = OrientShellsCounterClockwise(feature.Geometry);
            return feature;
        }

        return RebuildByEvenOdd(feature.Geometry) is { IsEmpty: false } rebuilt
            ? new RepairedSourceGeometryFeature(rebuilt, feature.Attributes)
            : feature;
    }

    private static NtsGeometry? RebuildByEvenOdd(NtsGeometry geometry)
    {
        var factory = geometry.Factory;
        NtsGeometry combined = factory.CreatePolygon();
        try
        {
            foreach (var ring in Rings(geometry))
            {
                combined = combined.SymmetricDifference(GeometryFixer.Fix(factory.CreatePolygon(ring.CoordinateSequence)));
            }
        }
        catch (TopologyException)
        {
            return null;
        }

        combined.SRID = geometry.SRID;
        return combined.IsValid ? combined : null;
    }

    private static IEnumerable<LineString> Rings(NtsGeometry geometry)
    {
        for (var index = 0; index < geometry.NumGeometries; index++)
        {
            var polygon = (Polygon)geometry.GetGeometryN(index);
            yield return polygon.ExteriorRing;
            foreach (var hole in polygon.InteriorRings)
            {
                yield return hole;
            }
        }
    }

    private static NtsGeometry OrientShellsCounterClockwise(NtsGeometry geometry)
    {
        var factory = geometry.Factory;
        var polygons = new Polygon[geometry.NumGeometries];
        for (var index = 0; index < polygons.Length; index++)
        {
            var polygon = (Polygon)geometry.GetGeometryN(index);
            polygons[index] = polygon.Shell.IsCCW
                ? polygon
                : factory.CreatePolygon((LinearRing)polygon.Shell.Reverse(), polygon.Holes);
        }

        NtsGeometry oriented = geometry is Polygon ? polygons[0] : factory.CreateMultiPolygon(polygons);
        oriented.SRID = geometry.SRID;
        return oriented;
    }
}

// A feature whose source geometry was invalid and was rebuilt while reading; the import counts it as repaired.
internal sealed class RepairedSourceGeometryFeature(NtsGeometry geometry, IAttributesTable attributes) : IFeature
{
    public NtsGeometry? Geometry { get; set; } = geometry;

    public Envelope? BoundingBox { get; set; }

    public IAttributesTable Attributes { get; set; } = attributes;
}
