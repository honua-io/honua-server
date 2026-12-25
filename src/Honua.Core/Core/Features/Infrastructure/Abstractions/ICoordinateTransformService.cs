// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Crs;

namespace Honua.Core.Features.Infrastructure.Abstractions;

// NAD 83 (4269) to WGS 84 (4326) is not an identity; the offset can reach about 2 m, so that pair uses the PostGIS transform.
public interface ICoordinateTransformService
{
    ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
        double minX, double minY, double maxX, double maxY,
        int fromSrid, int toSrid,
        CancellationToken cancellationToken = default);

    // A PROJ pipeline uses three-argument ST_Transform so the result matches the selected datum pipeline; the default method ignores the pipeline.
    ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
        double minX, double minY, double maxX, double maxY,
        int fromSrid, int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken cancellationToken = default)
        => TransformExtentAsync(minX, minY, maxX, maxY, fromSrid, toSrid, cancellationToken);

    // Unlike TransformExtentAsync, a request box may reach past the area where the target CRS is defined.
    async ValueTask<QueryExtentTransform> TransformQueryExtentAsync(
        QueryExtentRequest request, CancellationToken cancellationToken = default)
        => await TransformExtentAsync(
            request.Box.MinX, request.Box.MinY, request.Box.MaxX, request.Box.MaxY,
            request.FromSrid, request.ToSrid, cancellationToken).ConfigureAwait(false) is { } box
            ? QueryExtentTransform.Within(box)
            : QueryExtentTransform.Unknown;

    ValueTask<(double X, double Y)?> TransformPointAsync(
        double x, double y,
        int fromSrid, int toSrid,
        CancellationToken cancellationToken = default);

    // A PROJ pipeline uses three-argument ST_Transform so the result matches the selected datum pipeline; the default method ignores the pipeline.
    ValueTask<(double X, double Y)?> TransformPointAsync(
        double x, double y,
        int fromSrid, int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken cancellationToken = default)
        => TransformPointAsync(x, y, fromSrid, toSrid, cancellationToken);

    // On failure the coordinate arrays are unspecified, and the default method transforms one point at a time.
    async ValueTask<bool> TransformPointsAsync(
        double[] xs,
        double[] ys,
        int fromSrid,
        int toSrid,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(ys);
        if (xs.Length != ys.Length)
        {
            throw new ArgumentException("Coordinate arrays must have the same length.", nameof(ys));
        }

        for (var index = 0; index < xs.Length; index++)
        {
            var transformed = await TransformPointAsync(xs[index], ys[index], fromSrid, toSrid, cancellationToken)
                .ConfigureAwait(false);
            if (!transformed.HasValue)
            {
                return false;
            }

            xs[index] = transformed.Value.X;
            ys[index] = transformed.Value.Y;
        }

        return true;
    }

    async ValueTask<bool> TransformPointsAsync(
        double[] xs,
        double[] ys,
        int fromSrid,
        int toSrid,
        DatumTransformationSelection? selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(ys);
        if (xs.Length != ys.Length)
        {
            throw new ArgumentException("Coordinate arrays must have the same length.", nameof(ys));
        }

        for (var index = 0; index < xs.Length; index++)
        {
            var transformed = await TransformPointAsync(xs[index], ys[index], fromSrid, toSrid, selection, cancellationToken)
                .ConfigureAwait(false);
            if (!transformed.HasValue)
            {
                return false;
            }

            xs[index] = transformed.Value.X;
            ys[index] = transformed.Value.Y;
        }

        return true;
    }
}
