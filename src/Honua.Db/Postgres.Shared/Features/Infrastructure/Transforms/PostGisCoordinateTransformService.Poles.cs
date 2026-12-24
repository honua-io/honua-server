// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Extent = (double MinX, double MinY, double MaxX, double MaxY);

namespace Honua.Db.Postgres.Features.Infrastructure.Transforms;

internal sealed partial class PostGisCoordinateTransformService
{
    // Samples of a box around a pole reach at least this latitude, so other extents skip the pole lookup.
    private const double PoleSearchLatitude = 45;

    // The sampled edges and centre of a projected box can all miss a pole inside it. Around a pole every
    // longitude is present and the latitude reaches 90 degrees.
    private async Task<Extent?> IncludePolesAsync(
        Extent? sampled, Extent source, (int From, int To) srids, CancellationToken cancellationToken)
    {
        if (sampled is not { } extent ||
            !GeographicSridClassifier.IsGeographicSrid(srids.To) ||
            GeographicSridClassifier.IsGeographicSrid(srids.From))
        {
            return sampled;
        }

        if (extent.MaxY >= PoleSearchLatitude && await ContainsPoleAsync(90).ConfigureAwait(false))
        {
            extent = (-180, extent.MinY, 180, 90);
        }

        if (extent.MinY <= -PoleSearchLatitude && await ContainsPoleAsync(-90).ConfigureAwait(false))
        {
            extent = (-180, -90, 180, extent.MaxY);
        }

        return extent;

        async Task<bool> ContainsPoleAsync(double latitude)
            => await TransformPointWithPostGisAsync(0, latitude, srids.To, srids.From, selection: null, cancellationToken)
                   .ConfigureAwait(false) is { } pole &&
               pole.X > source.MinX && pole.X < source.MaxX && pole.Y > source.MinY && pole.Y < source.MaxY;
    }
}
