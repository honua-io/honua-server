// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private string? TryBuildContainedCountFilter(FeatureQuery query, SqlBuilder sql, string geometry)
        => ShouldReplanOrderedViewport(query) && TryBindCountEnvelopes(query, sql) is { } boxes
            ? BuildContainedIntersection(geometry, boxes.Exact, boxes.Inner)
            : null;

    private (string Exact, string Inner)? TryBindCountEnvelopes(FeatureQuery query, SqlBuilder sql)
    {
        var filter = query.SpatialFilter!.Value;
        if (filter.SpatialRelationship != SpatialRelationship.Intersects || filter.AntimeridianSplit ||
            (filter.Srid ?? _advertisedSrid) != _storageSrid || _storageSrid <= 0 ||
            query.SpatialFilterDatumTransformation is not null)
        {
            return null;
        }

        // PostGIS compares boxes at single precision and may round their edges
        // outwards. Move each edge inward past the cast and one outward rounding.
        // If the box collapses, leave the original predicate (including ST_Envelope)
        // alone. Never bind extra parameters on a fallback path.
        var west = InsetLower(filter.EnvelopeMinX!.Value);
        var south = InsetLower(filter.EnvelopeMinY!.Value);
        var east = InsetUpper(filter.EnvelopeMaxX!.Value);
        var north = InsetUpper(filter.EnvelopeMaxY!.Value);
        if (!double.IsFinite(east - west) || !double.IsFinite(north - south) ||
            west >= east || south >= north)
        {
            return null;
        }

        var exact = BindEnvelope(filter, sql).MakeEnvelope(_storageSrid);
        var inner = BindEnvelope(filter with
        {
            EnvelopeMinX = west,
            EnvelopeMinY = south,
            EnvelopeMaxX = east,
            EnvelopeMaxY = north
        }, sql).MakeEnvelope(_storageSrid);

        return (exact, inner);
    }

    private string BuildContainedIntersection(string geometry, string exact, string inner)
    {
        // A NaN endpoint can make @ true and && false. Expose only overlap
        // to GiST, just as ST_Intersects does. Keep ST_Intersects independent
        // so sequential scans still evaluate malformed and mixed-SRID rows.
        // Only shortcut contained lines and polygons with finite lengths,
        // including the interior rings measured by ST_Perimeter.
        return $"({geometry} && {exact} AND CASE WHEN {geometry} @ {inner} AND ST_SRID({geometry}) = {_storageSrid} " +
               $"THEN CASE GeometryType({geometry}) " +
               $"WHEN 'LINESTRING' THEN ST_Length({geometry}) WHEN 'MULTILINESTRING' THEN ST_Length({geometry}) " +
               $"WHEN 'POLYGON' THEN ST_Perimeter({geometry}) WHEN 'MULTIPOLYGON' THEN ST_Perimeter({geometry}) " +
               "ELSE 'Infinity'::float8 END < 'Infinity'::float8 ELSE FALSE END) " +
               $"OR ST_Intersects({geometry}, {exact})";
    }

    private static double InsetLower(double x) => MathF.BitIncrement(MathF.BitIncrement((float)x));

    private static double InsetUpper(double x) => MathF.BitDecrement(MathF.BitDecrement((float)x));
}
