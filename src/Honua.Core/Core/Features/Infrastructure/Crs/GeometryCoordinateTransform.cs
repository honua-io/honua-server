// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.Infrastructure.Crs;

public static class GeometryCoordinateTransform
{
    public static async Task<bool> TryTransformGeometryAsync(
        this ICoordinateTransformService coordinateTransformService,
        NtsGeometry geometry,
        int fromSrid,
        int toSrid,
        CancellationToken cancellationToken)
    {
        if (fromSrid == toSrid)
        {
            SetGeometrySridRecursive(geometry, toSrid);
            return true;
        }

        return geometry switch
        {
            Point point => await coordinateTransformService.TryTransformCoordinateSequenceAsync(point.CoordinateSequence, point, fromSrid, toSrid, cancellationToken).ConfigureAwait(false),
            LineString line => await coordinateTransformService.TryTransformCoordinateSequenceAsync(line.CoordinateSequence, line, fromSrid, toSrid, cancellationToken).ConfigureAwait(false),
            Polygon polygon => await coordinateTransformService.TryTransformPartsAsync(polygon, [polygon.ExteriorRing, .. polygon.InteriorRings], fromSrid, toSrid, cancellationToken).ConfigureAwait(false),
            GeometryCollection collection => await coordinateTransformService.TryTransformPartsAsync(collection, collection.Geometries, fromSrid, toSrid, cancellationToken).ConfigureAwait(false),
            _ => false,
        };
    }

    private static async Task<bool> TryTransformPartsAsync(
        this ICoordinateTransformService coordinateTransformService,
        NtsGeometry parent,
        IEnumerable<NtsGeometry> parts,
        int fromSrid,
        int toSrid,
        CancellationToken cancellationToken)
    {
        foreach (var part in parts)
        {
            if (!await coordinateTransformService.TryTransformGeometryAsync(part, fromSrid, toSrid, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        parent.SRID = toSrid;
        parent.GeometryChanged();
        return true;
    }

    private static async Task<bool> TryTransformCoordinateSequenceAsync(
        this ICoordinateTransformService coordinateTransformService,
        CoordinateSequence sequence,
        NtsGeometry geometry,
        int fromSrid,
        int toSrid,
        CancellationToken cancellationToken)
    {
        var count = sequence.Count;
        if (count > 0)
        {
            // One batched call: the PostGIS-backed service would otherwise make a round trip per vertex.
            var xs = new double[count];
            var ys = new double[count];
            for (var index = 0; index < count; index++)
            {
                xs[index] = sequence.GetX(index);
                ys[index] = sequence.GetY(index);
            }

            var transformed = await coordinateTransformService.TransformPointsAsync(
                xs,
                ys,
                fromSrid,
                toSrid,
                cancellationToken).ConfigureAwait(false);
            if (!transformed)
            {
                return false;
            }

            for (var index = 0; index < count; index++)
            {
                sequence.SetX(index, xs[index]);
                sequence.SetY(index, ys[index]);
            }
        }

        geometry.SRID = toSrid;
        geometry.GeometryChanged();
        return true;
    }

    private static void SetGeometrySridRecursive(NtsGeometry geometry, int srid)
    {
        geometry.SRID = srid;
        if (geometry is GeometryCollection geometryCollection)
        {
            foreach (NtsGeometry child in geometryCollection.Geometries)
            {
                SetGeometrySridRecursive(child, srid);
            }
        }
    }
}
