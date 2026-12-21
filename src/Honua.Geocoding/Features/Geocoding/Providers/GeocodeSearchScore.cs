// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Geocoding.Features.Geocoding.Providers;

internal static class GeocodeSearchScore
{
    // A provider's relevance scales the result's position score; a product that is not finite keeps the position score.
    public static double Scale(int positionScore, double relevance)
    {
        var scaled = positionScore * relevance;
        return Math.Clamp(double.IsFinite(scaled) ? Math.Truncate(scaled) : positionScore, 0, 100);
    }
}
