// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private sealed class RasterPointWindow(SpatialFilter viewport, SpatialFilter search, Action<double, double> addPoint)
    {
        public SpatialFilter Search { get; } = search;

        public Action<double, double>? ExteriorCallback(NpgsqlPoint point) =>
            point.X >= viewport.EnvelopeMinX && point.X <= viewport.EnvelopeMaxX &&
            point.Y >= viewport.EnvelopeMinY && point.Y <= viewport.EnvelopeMaxY ? null : addPoint;
    }

    private RasterPointWindow? ResolveRasterPointWindow(FeatureQuery query, RasterPointMargin margin)
    {
        if (query.SpatialFilter is not { } viewport ||
            !CanStreamRasterPoints(query) || !CanReadNativeRasterPoints(query) ||
            !(margin.Width > 0 && margin.Height > 0) ||
            !double.IsFinite(margin.Width) || !double.IsFinite(margin.Height))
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
        if ((query.OutputSrid ?? _advertisedSrid) == 3857)
        {
            // Symmetric padding in degrees can overshoot one edge of the Mercator world.
            // Clip only the search window, leaving the exact viewport and page counts intact.
            const double limit = SpatialConstants.WebMercatorMaxLatitude;
            search = search with
            {
                EnvelopeMinX = Math.Max(-180, search.EnvelopeMinX!.Value),
                EnvelopeMinY = Math.Max(-limit, search.EnvelopeMinY!.Value),
                EnvelopeMaxX = Math.Min(180, search.EnvelopeMaxX!.Value),
                EnvelopeMaxY = Math.Min(limit, search.EnvelopeMaxY!.Value)
            };
        }

        return search is { EnvelopeMinX: >= -180, EnvelopeMaxX: <= 180, EnvelopeMinY: >= -90, EnvelopeMaxY: <= 90 }
            ? new RasterPointWindow(viewport, search, margin.AddPoint)
            : null;
    }
}
