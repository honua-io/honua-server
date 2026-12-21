// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Geoprocessing;

namespace Honua.Ai.Protocols.Mcp.Location;

// Every geocoding provider answers in WGS84, so the tools geocode in 4326 and project to outSrid.
internal static class GeocodeOutputProjection
{
    public const int ProviderSrid = 4326;

    public static async ValueTask<(double X, double Y)> ToOutputSridAsync(
        IServiceProvider services,
        (double X, double Y) point,
        int outSrid,
        CancellationToken cancellationToken)
    {
        if (outSrid == ProviderSrid)
        {
            return point;
        }

        var projected = services.GetService<ICoordinateTransformService>() is { } transform
            ? await transform.TransformPointAsync(point.X, point.Y, ProviderSrid, outSrid, cancellationToken).ConfigureAwait(false)
            : null;
        return projected ?? throw new GeoprocessingValidationException(
            $"'outSrid' {outSrid} is not supported for reprojection.");
    }
}
