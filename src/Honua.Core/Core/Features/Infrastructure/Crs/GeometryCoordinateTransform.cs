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

        switch (geometry)
        {
            case Point point:
                return await coordinateTransformService.TryTransformCoordinateSequenceAsync(point.CoordinateSequence, point, fromSrid, toSrid, cancellationToken).ConfigureAwait(false);
            case LinearRing linearRing:
                return await coordinateTransformService.TryTransformCoordinateSequenceAsync(linearRing.CoordinateSequence, linearRing, fromSrid, toSrid, cancellationToken).ConfigureAwait(false);
            case LineString lineString:
                return await coordinateTransformService.TryTransformCoordinateSequenceAsync(lineString.CoordinateSequence, lineString, fromSrid, toSrid, cancellationToken).ConfigureAwait(false);
            case Polygon polygon:
                if (!await coordinateTransformService.TryTransformGeometryAsync(polygon.ExteriorRing, fromSrid, toSrid, cancellationToken).ConfigureAwait(false))
                {
                    return false;
                }

                for (var index = 0; index < polygon.NumInteriorRings; index++)
                {
                    if (!await coordinateTransformService.TryTransformGeometryAsync(polygon.GetInteriorRingN(index), fromSrid, toSrid, cancellationToken).ConfigureAwait(false))
                    {
                        return false;
                    }
                }

                polygon.SRID = toSrid;
                polygon.GeometryChanged();
                return true;
            case GeometryCollection geometryCollection:
                // Not rewritten with .Where()/.Any(): the predicate is an awaited recursive async
                // call, which synchronous LINQ over IEnumerable cannot express, so the explicit
                // foreach + early return is the clearest form here.
                foreach (NtsGeometry child in geometryCollection.Geometries)
                {
                    switch (await coordinateTransformService.TryTransformGeometryAsync(child, fromSrid, toSrid, cancellationToken).ConfigureAwait(false))
                    {
                        case false:
                            return false;
                    }
                }

                geometryCollection.SRID = toSrid;
                geometryCollection.GeometryChanged();
                return true;
            default:
                return false;
        }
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
            // Transform the whole sequence in a single batched call instead of awaiting
            // TransformPointAsync per vertex: for SRID pairs without an in-memory fast
            // path the PostGIS-backed service would otherwise issue one database round
            // trip per coordinate on the mutation path.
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
