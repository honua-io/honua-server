// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Infrastructure;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    // WGS 84 lower bounds on arc length per degree: the meridian degree is shortest at the equator,
    // a(1 - e^2) * pi / 180 = 110574.27 m, and the parallel degree at latitude phi is at least
    // a * cos(phi) * pi / 180 = 111319.49 m * cos(phi). Rounded down so the expansion only grows.
    private const double MinMetersPerLatitudeDegree = 110574.0;
    private const double MinMetersPerEquatorialLongitudeDegree = 111319.0;

    // Head-room over the requested radius for floating-point and spheroid-tolerance differences.
    private const double DistanceReachFactor = 1.001;
    private const double DistanceReachSlackMeters = 1.0;

    // Geodesic filter edges are densified at the radius (at least this long) before the vertex box
    // is taken, adding half a segment to the reach of line and polygon filters.
    private const double MinFilterSegmentMeters = 1000.0;

    // Transformed probes: segments per box edge, relative margin for the densification, the widest
    // expansion still transformed (wider reaches risk leaving the projection's domain), and the
    // ordinate of the admit-everything envelope (finite in the float4 GiST keys).
    private const int ProjectedEnvelopeSegments = 64;
    private const double ProjectedEnvelopeMargin = 0.01;
    private const double MaxTransformedReachDegrees = 10.0;
    private const double UnboundedEnvelopeOrdinate = 1e30;

    private string BuildSpatialFilterGeometryExpression(
        SpatialFilter filter,
        FeatureQuery query,
        ref int paramIndex,
        List<object>? parameters)
    {
        if (NeedsBufferedFilterGeometry(filter))
        {
            var distanceMeters = _geometryProcessor.ConvertDistanceToMeters(filter.Distance!.Value, filter.DistanceUnit);
            var geographyFilter = BuildGeographyFilterExpression(filter, query, ref paramIndex);
            parameters?.Add(filter.Geometry);
            var distanceParamIndex = paramIndex++;
            parameters?.Add(distanceMeters);
            return BuildBufferedFilterSql(filter, query, (geographyFilter, distanceParamIndex));
        }

        var geometryExpression = _geometryProcessor.BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex);
        parameters?.Add(filter.Geometry);
        return geometryExpression;
    }

    private static bool NeedsBufferedFilterGeometry(SpatialFilter filter)
        => filter.Distance is > 0 &&
           filter.SpatialRelationship is not (SpatialRelationship.WithinDistance
               or SpatialRelationship.BeyondDistance
               or SpatialRelationship.NearestNeighbor);

    private static string BuildBufferedFilterSql(
        SpatialFilter filter,
        FeatureQuery query,
        (string GeographyFilter, int DistanceParamIndex) args)
    {
        var buffered = $"ST_Buffer({args.GeographyFilter}, ${args.DistanceParamIndex})::geometry";
        var wgs84Srid = SpatialReference.WGS84.Wkid;
        if (query.SpatialReferenceSrid is int storageSrid && storageSrid != wgs84Srid)
        {
            buffered = DatumTransformSql.BuildFilterTransformExpression(
                buffered,
                new DatumTransformSql.FilterTransform(wgs84Srid, storageSrid, query.SpatialFilterDatumTransformation)
                {
                    Relationship = filter.SpatialRelationship,
                });
        }

        return buffered;
    }

    internal static bool RelationPatternRequiresIntersection(string? pattern)
        => pattern is { Length: 9 } &&
           (IsIntersectionMatrixTrue(pattern[0]) ||
            IsIntersectionMatrixTrue(pattern[1]) ||
            IsIntersectionMatrixTrue(pattern[3]) ||
            IsIntersectionMatrixTrue(pattern[4]));

    private static bool IsIntersectionMatrixTrue(char cell)
        => cell is '0' or '1' or '2' or 'T' or 't';

    private static string RequireRelationPattern(string? pattern)
        => !string.IsNullOrWhiteSpace(pattern)
            ? pattern
            : throw new ArgumentException("relationParam is required for SpatialRelationship.Relation.");

    private static string BuildRelationPredicateSql(
        SpatialFilter filter,
        (string GeometryOperand, string FilterGeometry) operands,
        string patternParam)
    {
        // GeoServices REST Shape Comparison Language evaluates the filter geometry
        // as the first argument and each feature geometry as the second.
        var relatePredicate = $"ST_Relate({operands.FilterGeometry}, {operands.GeometryOperand}, {patternParam})";
        return RelationPatternRequiresIntersection(filter.RelationPattern)
            ? IndexedAnd(operands.GeometryOperand, operands.FilterGeometry, filter.AntimeridianSplit, relatePredicate)
            : relatePredicate;
    }

    private string BuildGeographyFilterExpression(SpatialFilter filter, FeatureQuery query, ref int paramIndex)
    {
        var geometryExpression = _geometryProcessor.BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex);

        var wgs84Srid = SpatialReference.WGS84.Wkid;
        if (query.SpatialReferenceSrid.HasValue && query.SpatialReferenceSrid.Value != wgs84Srid)
        {
            geometryExpression = $"ST_Transform({geometryExpression}, {wgs84Srid})";
        }

        return $"{geometryExpression}::geography";
    }

    private void AppendSpatialFilter(
        StringBuilder sql,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType,
        ref int paramIndex,
        List<object>? parameters = null)
    {
        if (!query.SpatialFilter.HasValue)
        {
            return;
        }

        var filter = query.SpatialFilter.Value;
        var geometryOperand = _geometryProcessor.GetGeometryOperand(geometryStorageType, layerSrid: query.SpatialReferenceSrid);
        var geographyOperand = _geometryProcessor.GetGeographyOperand(geometryStorageType, query.SpatialReferenceSrid);
        string? filterGeometry = null;
        string? clause = null;

        switch (filter.SpatialRelationship)
        {
            case SpatialRelationship.Intersects:
                // Use bbox operator && for fast spatial index filtering, then exact-check as needed.
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                if (CanUseEnvelopeOnlyPointIntersects(query, filter))
                {
                    clause = $"{geometryOperand} && {filterGeometry}";
                }
                else if (CanUseExactPointEnvelopeIntersects(query, filter))
                {
                    clause = BuildExactPointEnvelopeIntersectsClause(
                        geometryOperand,
                        filterGeometry,
                        filter,
                        ref paramIndex,
                        parameters);
                }
                else
                {
                    clause = IndexedAnd(
                        geometryOperand,
                        filterGeometry,
                        filter.AntimeridianSplit,
                        $"ST_Intersects({geometryOperand}, {filterGeometry})");
                }
                break;

            case SpatialRelationship.Within:
                // GSR semantics: esriSpatialRelWithin = filter geometry is within feature geometry.
                // PostGIS: ST_Within(filter, feature) = filter is within feature.
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                clause = IndexedAnd(
                    geometryOperand,
                    filterGeometry,
                    filter.AntimeridianSplit,
                    $"ST_Within({filterGeometry}, {geometryOperand})");
                break;

            case SpatialRelationship.Contains:
                // GSR semantics: esriSpatialRelContains = filter geometry contains feature geometry.
                // PostGIS: ST_Contains(filter, feature) = filter contains feature.
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                clause = IndexedAnd(
                    geometryOperand,
                    filterGeometry,
                    filter.AntimeridianSplit,
                    $"ST_Contains({filterGeometry}, {geometryOperand})");
                break;

            case SpatialRelationship.EnvelopeIntersects:
                // Already optimized - pure index operation. A date-line split must probe each
                // half; the union box of the two halves covers every longitude.
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                clause = IndexProbe(geometryOperand, filterGeometry, filter.AntimeridianSplit);
                break;

            case SpatialRelationship.Crosses:
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                clause = IndexedAnd(
                    geometryOperand,
                    filterGeometry,
                    filter.AntimeridianSplit,
                    $"ST_Crosses({geometryOperand}, {filterGeometry})");
                break;

            case SpatialRelationship.Touches:
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                clause = IndexedAnd(
                    geometryOperand,
                    filterGeometry,
                    filter.AntimeridianSplit,
                    $"ST_Touches({geometryOperand}, {filterGeometry})");
                break;

            case SpatialRelationship.Overlaps:
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                clause = IndexedAnd(
                    geometryOperand,
                    filterGeometry,
                    filter.AntimeridianSplit,
                    $"ST_Overlaps({geometryOperand}, {filterGeometry})");
                break;

            case SpatialRelationship.Disjoint:
                // PERFORMANCE NOTE: Disjoint operations cannot effectively use spatial indexes
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                clause = $"ST_Disjoint({geometryOperand}, {filterGeometry})";
                break;

            case SpatialRelationship.Equals:
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                clause = IndexedAnd(
                    geometryOperand,
                    filterGeometry,
                    filter.AntimeridianSplit,
                    $"ST_Equals({geometryOperand}, {filterGeometry})");
                break;

            case SpatialRelationship.Relation:
                var pattern = RequireRelationPattern(filter.RelationPattern);
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                parameters?.Add(pattern);
                clause = BuildRelationPredicateSql(filter, (geometryOperand, filterGeometry), $"${paramIndex++}");
                break;

            case SpatialRelationship.WithinDistance:
                // Use ST_DWithin with geography type for accurate geodesic distance calculations.
                // On a projected layer the geography operand is ST_Transform(geometry, 4326)::geography,
                // which only the features table's idx_features_geography index serves; that index must
                // stay. The && envelope pre-filter in the stored CRS lets the geometry index prune
                // candidates too.
                var withinDistanceMeters = _geometryProcessor.ConvertDistanceToMeters(filter.Distance ?? 0, filter.DistanceUnit);
                var storageFilterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                var geographyFilter = BuildGeographyFilterExpression(filter, query, ref paramIndex);
                parameters?.Add(filter.Geometry);
                var distancePrefilter = BuildDistanceEnvelopePrefilter(
                    geometryOperand, storageFilterGeometry, geographyFilter, withinDistanceMeters, query.SpatialReferenceSrid);
                clause = $"{distancePrefilter} AND ST_DWithin({geographyOperand}, {geographyFilter}, ${paramIndex++})";
                parameters?.Add(withinDistanceMeters);
                break;

            case SpatialRelationship.BeyondDistance:
                // ST_Distance > threshold for features beyond a certain distance
                var geographyFilterDistance = BuildGeographyFilterExpression(filter, query, ref paramIndex);
                parameters?.Add(filter.Geometry);
                clause = $"ST_Distance({geographyOperand}, {geographyFilterDistance}) > ${paramIndex++}";
                if (parameters != null)
                {
                    var distanceInMeters = _geometryProcessor.ConvertDistanceToMeters(filter.Distance ?? 0, filter.DistanceUnit);
                    parameters.Add(distanceInMeters);
                }
                break;

            case SpatialRelationship.NearestNeighbor:
                // KNN uses ORDER BY with PostGIS <-> operator (handled separately)
                clause = $"{geometryOperand} IS NOT NULL";
                break;

            default:
                // PERFORMANCE OPTIMIZATION: Default to bbox + intersects for best performance
                filterGeometry = BuildSpatialFilterGeometryExpression(filter, query, ref paramIndex, parameters);
                clause = IndexedAnd(
                    geometryOperand,
                    filterGeometry,
                    filter.AntimeridianSplit,
                    $"ST_Intersects({geometryOperand}, {filterGeometry})");
                break;
        }

        if (clause == null)
        {
            return;
        }

        if (query.IncludeNullGeometry && filter.SpatialRelationship != SpatialRelationship.NearestNeighbor)
        {
            AppendSpatialWithNullGeometry(sql, query, clause);
        }
        else
        {
            sql.Append(CultureInfo.InvariantCulture, $" AND {clause}");
        }
    }

    // Split non-versioned queries via UNION ALL so PostgreSQL uses the GiST spatial index and
    // null-geometry index independently instead of scanning every page of the spatial index for OR IS NULL.
    private void AppendSpatialWithNullGeometry(StringBuilder sql, FeatureQuery query, string clause)
    {
        if (IsVersionedQuery(query))
        {
            sql.Append(CultureInfo.InvariantCulture, $" AND ({clause} OR {DatabaseSchema.GeometryColumn} IS NULL)");
            return;
        }

        sql.Append(CultureInfo.InvariantCulture,
            $" AND {DatabaseSchema.ObjectIdColumn} IN (SELECT {DatabaseSchema.ObjectIdColumn} FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1 AND {clause} UNION ALL SELECT {DatabaseSchema.ObjectIdColumn} FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1 AND {DatabaseSchema.GeometryColumn} IS NULL)");
    }

    private static bool CanUseEnvelopeOnlyPointIntersects(FeatureQuery query, SpatialFilter filter)
        => filter.IsSimpleEnvelope &&
           filter.AllowEnvelopeOnly &&
           filter.Distance is not > 0 &&
           query.GeometryType == MetadataV2GeometryType.Point &&
           !query.IncludeNullGeometry &&
           (!filter.Srid.HasValue ||
            filter.Srid.Value <= 0 ||
            filter.Srid.Value == query.SpatialReferenceSrid);

    private static bool CanUseExactPointEnvelopeIntersects(FeatureQuery query, SpatialFilter filter)
        => filter.IsSimpleEnvelope &&
           filter.Distance is not > 0 &&
           query.GeometryType == MetadataV2GeometryType.Point &&
           !query.IncludeNullGeometry &&
           filter.EnvelopeMinX.HasValue &&
           filter.EnvelopeMinY.HasValue &&
           filter.EnvelopeMaxX.HasValue &&
           filter.EnvelopeMaxY.HasValue &&
           (!filter.Srid.HasValue ||
            !query.SpatialReferenceSrid.HasValue ||
            filter.Srid.Value == query.SpatialReferenceSrid.Value);

    private static string BuildExactPointEnvelopeIntersectsClause(
        string geometryOperand,
        string filterGeometry,
        SpatialFilter filter,
        ref int paramIndex,
        List<object>? parameters)
    {
        var minXParam = paramIndex++;
        var minYParam = paramIndex++;
        var maxXParam = paramIndex++;
        var maxYParam = paramIndex++;

        if (parameters != null)
        {
            parameters.Add(filter.EnvelopeMinX!.Value);
            parameters.Add(filter.EnvelopeMinY!.Value);
            parameters.Add(filter.EnvelopeMaxX!.Value);
            parameters.Add(filter.EnvelopeMaxY!.Value);
        }

        var bounds = new PointEnvelopeSql(($"${minXParam}", $"${minYParam}"), ($"${maxXParam}", $"${maxYParam}"));
        return bounds.Intersects(geometryOperand, filterGeometry);
    }

    internal static string BuildDistanceEnvelopePrefilter(
        string geometryOperand,
        string storageFilterGeometry,
        string geographyFilter,
        double distanceInMeters,
        int? spatialReferenceSrid)
    {
        var storageSrid = spatialReferenceSrid ?? SpatialReference.WGS84.Wkid;
        var scaledReach = distanceInMeters * DistanceReachFactor + DistanceReachSlackMeters;
        if (!double.IsFinite(distanceInMeters) || !double.IsFinite(scaledReach))
        {
            throw new ArgumentOutOfRangeException(nameof(distanceInMeters), distanceInMeters, "Distance overflows after conversion to meters.");
        }

        const int maxPrefilterSegments = 4096;
        var reach = Sql(scaledReach);
        var segment = Sql(Math.Max(distanceInMeters, MinFilterSegmentMeters));
        var metresPerLatitudeDegree = Sql(MinMetersPerLatitudeDegree);
        var metresPerLongitudeDegree = Sql(MinMetersPerEquatorialLongitudeDegree);
        var storageSridSql = $"ST_SRID({storageFilterGeometry})";

        var neighbourhood =
            "SELECT n.vertices, n.lat_reach, n.dlat, " +
            $"CASE WHEN n.lat_reach >= 90 THEN 360 ELSE LEAST(360, n.reach / ({metresPerLongitudeDegree} * cos(radians(n.lat_reach)))) END AS dlon " +
            "FROM (SELECT v.vertices, v.reach, " +
            $"v.reach / {metresPerLatitudeDegree} AS dlat, " +
            $"GREATEST(abs(ST_YMin(v.vertices)), abs(ST_YMax(v.vertices))) + v.reach / {metresPerLatitudeDegree} AS lat_reach " +
            $"FROM (SELECT g.vertices, {reach} + CASE WHEN ST_Dimension(g.vertices) = 0 THEN 0 ELSE g.seg_len / 2.0 END AS reach " +
            $"FROM (SELECT s.seg_len, ST_Segmentize({geographyFilter}, s.seg_len)::geometry AS vertices " +
            $"FROM (SELECT GREATEST({segment}, GREATEST(COALESCE(ST_Length({geographyFilter}), 0), COALESCE(ST_Perimeter({geographyFilter}), 0)) / {maxPrefilterSegments}.0) AS seg_len) s) g) v) n";
        var box = $"SELECT b.lat_reach, b.dlat, b.dlon, ST_Expand(b.vertices, b.dlon, b.dlat) AS box FROM ({neighbourhood}) b";

        if (storageSrid == SpatialReference.WGS84.Wkid)
        {
            var envelope = $"(SELECT ST_SetSRID(e.box, {storageSridSql}) FROM ({box}) e)";
            return $"({geometryOperand} && {envelope}" +
                   $" OR {geometryOperand} && ST_Translate({envelope}, 360, 0)" +
                   $" OR {geometryOperand} && ST_Translate({envelope}, -360, 0))";
        }

        var maxDegrees = Sql(MaxTransformedReachDegrees);
        var unbounded = Sql(UnboundedEnvelopeOrdinate);
        var transformed =
            "SELECT CASE WHEN e.lat_reach >= 90 OR ST_XMin(e.box) < -180 OR ST_XMax(e.box) > 180 " +
            $"OR e.dlat > {maxDegrees} OR e.dlon > {maxDegrees} THEN NULL " +
            "ELSE ST_Envelope(ST_Transform(ST_Segmentize(e.box, " +
            $"GREATEST(ST_XMax(e.box) - ST_XMin(e.box), ST_YMax(e.box) - ST_YMin(e.box)) / {ProjectedEnvelopeSegments}), {storageSridSql})) END AS envelope " +
            $"FROM ({box}) e";
        var projectedEnvelope =
            $"(SELECT CASE WHEN t.envelope IS NULL THEN ST_MakeEnvelope(-{unbounded}, -{unbounded}, {unbounded}, {unbounded}, {storageSridSql}) " +
            $"ELSE ST_Expand(t.envelope, {Sql(ProjectedEnvelopeMargin)} * GREATEST(ST_XMax(t.envelope) - ST_XMin(t.envelope), ST_YMax(t.envelope) - ST_YMin(t.envelope))) END " +
            $"FROM ({transformed}) t)";
        return $"{geometryOperand} && {projectedEnvelope}";
    }

    private static string Sql(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string IndexProbe(string geometryOperand, string filterGeometry, bool antimeridianSplit)
        => antimeridianSplit
            ? $"({geometryOperand} && ST_GeometryN({filterGeometry}, 1) OR {geometryOperand} && ST_GeometryN({filterGeometry}, 2))"
            : $"{geometryOperand} && {filterGeometry}";

    private static string IndexedAnd(
        string geometryOperand,
        string filterGeometry,
        bool antimeridianSplit,
        string predicate)
        => $"{IndexProbe(geometryOperand, filterGeometry, antimeridianSplit)} AND {predicate}";

    private static bool IsUnlistedGeographicSridRange(int srid)
        => srid is >= 4000 and <= 4999 && !DistanceConversions.IsGeographicSrid(srid);
}
