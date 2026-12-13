// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private enum PointEnvelopePlan
    {
        Inline,
        Coordinates,
        ScalarSubquery
    }

    private const double MaxCoordinateSpanFraction = 1d / 32;
    private const double MaxRegionalSpanFraction = 0.5;
    private const double MaxRegionalAreaFraction = 1d / 16;

    private PointEnvelopePlan ChoosePointEnvelopePlan(FeatureQuery query, SqlBuilder sql, List<string> conditions)
    {
        var filter = query.SpatialFilter!.Value;
        if (filter.SpatialRelationship != SpatialRelationship.Intersects ||
            !filter.IsSimpleEnvelope || filter.AntimeridianSplit || query.IncludeNullGeometry ||
            (filter.Srid ?? _advertisedSrid) != _storageSrid || query.SpatialFilterDatumTransformation is not null ||
            !_mapping.IsSourceBacked || _resource.ReadGeometryType() != MetadataV2GeometryType.Point ||
            _resource.ReadSrid() != _storageSrid || _resource.ReadBbox() is not { } extent)
        {
            return PointEnvelopePlan.Inline;
        }

        var width = SpanFraction((filter.EnvelopeMinX, filter.EnvelopeMaxX), extent.West, extent.East);
        var height = SpanFraction((filter.EnvelopeMinY, filter.EnvelopeMaxY), extent.South, extent.North);
        // Coordinate rechecks help small windows but can cost more on dense regional scans.
        if (width <= MaxCoordinateSpanFraction && height <= MaxCoordinateSpanFraction)
        {
            return PointEnvelopePlan.Coordinates;
        }

        // A scalar subquery builds the envelope once per execution but hides its area
        // from the planner. Keep broad windows, other predicates and explicit planner
        // settings on the inline path. Published bounds never exclude a row.
        return sql.CanPrecomputeCountEnvelope && conditions is [] or ["TRUE"] &&
               query.EnforcedSqlFilter is null && query.TemporalFilter is null &&
               width <= MaxRegionalSpanFraction && height <= MaxRegionalSpanFraction &&
               width * height <= MaxRegionalAreaFraction
            ? PointEnvelopePlan.ScalarSubquery
            : PointEnvelopePlan.Inline;
    }

    private static double SpanFraction((double? Min, double? Max) bounds, double extentMin, double extentMax)
    {
        var extentSpan = extentMax - extentMin;
        if (bounds is not (double min, double max) || max <= min || extentSpan <= 0 || !double.IsFinite(extentSpan))
        {
            return double.PositiveInfinity;
        }

        return (max - min) / extentSpan;
    }
}
