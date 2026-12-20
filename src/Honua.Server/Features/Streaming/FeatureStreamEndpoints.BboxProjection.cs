// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;

namespace Honua.Server.Features.Streaming;

internal static partial class FeatureStreamEndpoints
{
    private static (double[] Bbox, string? Error) BuildProjectedBbox(Geometry geometry, int layerId)
    {
        var env = geometry.EnvelopeInternal;
        if (env.IsNull ||
            !double.IsFinite(env.MinX) ||
            !double.IsFinite(env.MinY) ||
            !double.IsFinite(env.MaxX) ||
            !double.IsFinite(env.MaxY) ||
            geometry.Coordinates.Any(static c => !double.IsFinite(c.X) || !double.IsFinite(c.Y)))
        {
            return ([], $"Projected bbox for layer {layerId} contains non-finite coordinates.");
        }

        return ([env.MinX, env.MinY, env.MaxX, env.MaxY], null);
    }
}
