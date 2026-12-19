// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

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

    // Called only for a saturated ordered viewport. Keep the shared predicate
    // builder as the authority on any additional filters, including read security.
    private SqlBuilder? TryBuildFixedGeometryCount(FeatureQuery query)
    {
        var sql = new SqlBuilder();
        var source = BuildFeatureSource(query, sql);
        if (BuildFilterConditions(sql, query with { SpatialFilter = null }).Count != 0 ||
            TryBindCountEnvelopes(query, sql) is not { } boxes)
        {
            return null;
        }

        var shape = _resource.ReadGeometryType() switch
        {
            MetadataV2GeometryType.LineString => ("LineString", "ST_Length"),
            MetadataV2GeometryType.MultiLineString => ("MultiLineString", "ST_Length"),
            MetadataV2GeometryType.Polygon => ("Polygon", "ST_Perimeter"),
            MetadataV2GeometryType.MultiPolygon => ("MultiPolygon", "ST_Perimeter"),
            _ => ((string Type, string Measure)?)null
        };
        if (shape is not { } mappedShape)
        {
            return null;
        }

        var (type, measure) = mappedShape;
        var geometry = $"{_geometryColumn}::geometry";
        var fallback = BuildContainedIntersection(geometry, boxes.Exact, boxes.Inner);
        // One GiST overlap scan excludes empty and NULL shapes. The type fixes
        // the finite-coordinate check. Recheck edge candidates exactly.
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT CASE WHEN {FixedGeometryGuard(sql, type)}
            THEN (SELECT COUNT(*)::bigint FROM {source}
                  WHERE {geometry} && {boxes.Exact}
                    AND CASE WHEN {geometry} @ {boxes.Inner} AND {measure}({geometry}) < 'Infinity'::float8
                             THEN TRUE ELSE ST_Intersects({geometry}, {boxes.Exact}) END)
            ELSE (SELECT COUNT(*)::bigint FROM {source} WHERE {fallback}) END
            """);
        return sql;
    }

    // The layer declaration alone cannot rule out mixed SRIDs. Validate the
    // physical column under this statement's relation lock, including after DDL.
    private string FixedGeometryGuard(SqlBuilder sql, string type)
    {
        var tableName = sql.AddParameter(_qualifiedTableName);
        var columnName = sql.AddParameter(_mapping.GeometryColumn!.Trim());
        return $"""
            EXISTS (
                SELECT 1 FROM pg_catalog.pg_attribute a
                JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
                WHERE a.attrelid = pg_catalog.to_regclass({tableName}) AND a.attname = {columnName}
                  AND c.relkind = 'r' AND NOT c.relhassubclass AND NOT c.relrowsecurity
                  AND a.attnum > 0 AND NOT a.attisdropped AND a.atttypid = 'geometry'::pg_catalog.regtype
                  AND a.atttypmod >= 0 AND postgis_typmod_srid(a.atttypmod) = {_storageSrid}
                  AND postgis_typmod_type(a.atttypmod) = '{type}')
            """;
    }

    private string BuildContainedIntersection(string geometry, string exact, string inner)
    {
        // A nonempty geometry inside the rectangle must intersect it.
        // Both arms support GiST. Keep ST_Intersects as an independent arm:
        // an explicit && prefilter would mask mixed-SRID errors on sequential
        // scans of rows outside the viewport.
        // NaN vertices can disappear from a box but still make GEOS throw.
        // A non-finite segment propagates through length (including interior
        // polygon rings via perimeter). Delegate other types to PostGIS.
        return $"({geometry} @ {inner} " +
               $"AND ST_SRID({geometry}) = {_storageSrid} AND NOT ST_IsEmpty({geometry}) " +
               $"AND CASE GeometryType({geometry}) " +
               $"WHEN 'LINESTRING' THEN ST_Length({geometry}) WHEN 'MULTILINESTRING' THEN ST_Length({geometry}) " +
               $"WHEN 'POLYGON' THEN ST_Perimeter({geometry}) WHEN 'MULTIPOLYGON' THEN ST_Perimeter({geometry}) " +
               "ELSE 'Infinity'::float8 END < 'Infinity'::float8) " +
               $"OR ST_Intersects({geometry}, {exact})";
    }

    private static double InsetLower(double x) => MathF.BitIncrement(MathF.BitIncrement((float)x));

    private static double InsetUpper(double x) => MathF.BitDecrement(MathF.BitDecrement((float)x));
}
