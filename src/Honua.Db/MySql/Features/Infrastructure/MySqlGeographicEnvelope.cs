// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;

namespace Honua.Db.MySql.Features.Infrastructure;

// MySQL joins geographic polygon vertices by the shorter geodesic, so an envelope ring spanning
// more than 180 degrees of longitude selects the complementary longitudes instead (a world bbox
// matches nothing). Splitting it at its centre meridian keeps every piece at most 180 degrees wide.
internal static class MySqlGeographicEnvelope
{
    private const double MaxUnambiguousLongitudeSpan = 180.0;
    public static bool NeedsSplit(BoundingBox envelope)
        => envelope.MaxX - envelope.MinX > MaxUnambiguousLongitudeSpan;

    public static byte[] SplitAtCentreMeridian(BoundingBox envelope)
    {
        var centreX = envelope.MinX + ((envelope.MaxX - envelope.MinX) / 2);
        return EnvelopeWkb.MultiPolygon(envelope with { MaxX = centreX }, envelope with { MinX = centreX });
    }
}
