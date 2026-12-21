// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private sealed class RasterPointWindow(SpatialFilter viewport, SpatialFilter search, Action<double, double> addPoint)
    {
        public SpatialFilter Search { get; } = search;

        public bool DrawExterior(NpgsqlPoint point)
        {
            if (point.X >= viewport.EnvelopeMinX && point.X <= viewport.EnvelopeMaxX &&
                point.Y >= viewport.EnvelopeMinY && point.Y <= viewport.EnvelopeMaxY)
            {
                return false;
            }

            addPoint(point.X, point.Y);
            return true;
        }
    }

    private RasterPointWindow? ResolveRasterPointWindow(FeatureQuery query, RasterPointMargin margin)
    {
        if ((query.OutputSrid ?? _advertisedSrid) != 4326 || query.SpatialFilter is not { } viewport ||
            !CanStreamRasterPoints(query) || !CanReadNativeRasterPoints(query) ||
            !(margin.Width > 0 && margin.Height > 0))
        {
            return null;
        }

        var search = viewport with
        {
            EnvelopeMinX = viewport.EnvelopeMinX - margin.Width,
            EnvelopeMinY = viewport.EnvelopeMinY - margin.Height,
            EnvelopeMaxX = viewport.EnvelopeMaxX + margin.Width,
            EnvelopeMaxY = viewport.EnvelopeMaxY + margin.Height
        };
        return search is { EnvelopeMinX: >= -180, EnvelopeMaxX: <= 180, EnvelopeMinY: >= -90, EnvelopeMaxY: <= 90 }
            ? new RasterPointWindow(viewport, search, margin.AddPoint)
            : null;
    }
}
