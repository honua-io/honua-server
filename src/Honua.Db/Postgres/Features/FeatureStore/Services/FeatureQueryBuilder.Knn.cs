// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Infrastructure;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    // A shared geography index scans past every other layer's closer rows. Only use it when the
    // filtered layer is large enough that sorting ST_Distance across all matching rows would cost more.
    internal const int GeodesicIndexMinRows = 10_000;
    private const double MaxGeodesicEnvelopeMeters = 10_000_000.0;
    private const double MaxGeodesicEnvelopeLatitude = 89.0;

    private void AppendKnnOrdering(
        StringBuilder sql,
        bool isKnnQuery,
        SpatialFilter? spatialFilter,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType,
        ref int paramIndex)
    {
        if (!isKnnQuery || !spatialFilter.HasValue)
        {
            return;
        }

        if (ShouldUseGeodesicKnn(geometryStorageType, query))
        {
            var filterGeometry = BuildGeographyFilterExpression(spatialFilter.Value, query, ref paramIndex);
            if (geometryStorageType == CoreGeometryStorageType.Geometry && query.ResolveNearestNeighborRowLimit().HasValue)
            {
                // idx_features_geography indexes (ST_Transform(geometry, 4326))::geography even for 4326 rows.
                var indexGeographyOperand = $"(ST_Transform({DatabaseSchema.GeometryColumn}, {SpatialReference.WGS84.Wkid}))::geography";
                var rowCount = query.Offset.HasValue ? $"${paramIndex}::bigint + ${paramIndex + 1}" : $"${paramIndex}::bigint";
                if (TryKeepGeodesicNearestRows(sql, indexGeographyOperand, filterGeometry, rowCount))
                {
                    sql.Append(CultureInfo.InvariantCulture,
                        $" ORDER BY ST_Distance({indexGeographyOperand}, {filterGeometry}), {DatabaseSchema.ObjectIdColumn}");
                    return;
                }
            }

            var geographyOperand = _geometryProcessor.GetGeographyOperand(geometryStorageType, query.SpatialReferenceSrid);
            sql.Append(CultureInfo.InvariantCulture, $" ORDER BY ST_Distance({geographyOperand}, {filterGeometry}), {DatabaseSchema.ObjectIdColumn}");
            return;
        }

        var geometryOperand = _geometryProcessor.GetGeometryOperand(geometryStorageType, layerSrid: query.SpatialReferenceSrid);
        var filterGeometryPlanar = _geometryProcessor.BuildSpatialFilterGeometryExpression(spatialFilter.Value, query, ref paramIndex);
        var distance = $"{geometryOperand} <-> {filterGeometryPlanar}";
        if (query.ResolveNearestNeighborRowLimit().HasValue)
        {
            var rowCount = query.Offset.HasValue ? $"${paramIndex}::bigint + ${paramIndex + 1}" : $"${paramIndex}::bigint";
            KeepNearestRows(sql, distance, rowCount);
        }

        sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {distance}, {DatabaseSchema.ObjectIdColumn}");
    }

    // PostgreSQL 16 follows the spatial index only when distance is the whole sort order. The filtered
    // source is therefore cut to the nearest rows by distance alone. WITH TIES adds the rows that share
    // the last distance, so the caller can order them by key.
    private void KeepNearestRows(StringBuilder sql, string distance, string rowCount)
    {
        const string From = " FROM ";
        var source = sql.ToString().IndexOf($"{From}{_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1", StringComparison.Ordinal);
        sql.Insert(source + From.Length, "(SELECT * FROM ")
            .Append(CultureInfo.InvariantCulture, $" ORDER BY {distance} FETCH FIRST ({rowCount}) ROWS WITH TIES) AS nearest_rows");
    }

    // The geography index orders by sphere/box distance (<->), while final ordering must use exact spheroid
    // ST_Distance. Probe the nearest rows via <-> to bound the true k-th spheroid distance, then fetch all
    // candidates inside ST_DWithin(bound). Gate the index branch behind a bounded row-count check so small
    // layers far from the query point never walk closer rows belonging to other layers in the shared table.
    private bool TryKeepGeodesicNearestRows(
        StringBuilder sql,
        string indexGeographyOperand,
        string filterGeometry,
        string rowCount)
    {
        const string From = " FROM ";
        var fullSql = sql.ToString();
        var source = fullSql.IndexOf($"{From}{_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1", StringComparison.Ordinal);
        if (source < 0)
        {
            return false;
        }

        var predicateAndFrom = fullSql[(source + From.Length)..];
        var distanceBound = BuildGeodesicDistanceBoundExpression(
            $"MAX(ST_Distance({indexGeographyOperand}, {filterGeometry}))");

        sql.Length = source + From.Length;
        sql.Append(CultureInfo.InvariantCulture,
            "(WITH __honua_is_large AS MATERIALIZED (" +
            $"SELECT count(*) >= {GeodesicIndexMinRows} AS large " +
            $"FROM (SELECT 1 FROM {predicateAndFrom} LIMIT {GeodesicIndexMinRows}) AS __honua_size), " +
            "__honua_probe AS MATERIALIZED (" +
            $"SELECT {distanceBound} AS max_d FROM (" +
            $"SELECT {DatabaseSchema.GeometryColumn} FROM {predicateAndFrom} AND (SELECT large FROM __honua_is_large) " +
            $"ORDER BY {indexGeographyOperand} <-> {filterGeometry} " +
            $"FETCH FIRST ({rowCount}) ROWS WITH TIES) AS __honua_knn) " +
            $"SELECT * FROM {predicateAndFrom} AND (SELECT large FROM __honua_is_large) " +
            $"AND ST_DWithin({indexGeographyOperand}, {filterGeometry}, (SELECT max_d FROM __honua_probe)) " +
            "UNION ALL " +
            $"SELECT * FROM {predicateAndFrom} AND NOT (SELECT large FROM __honua_is_large)) AS nearest_rows");
        return true;
    }

    internal static string BuildGeodesicDistanceBoundExpression(string distanceExpression)
        => $"({distanceExpression}) * {Sql(DistanceReachFactor)} + {Sql(DistanceReachSlackMeters)}";

    internal static string BuildGeographicEnvelopeCondition(
        string geometryExpression,
        string filterGeometry,
        string maxDistanceExpression,
        int storageSrid)
    {
        var wgs84Srid = SpatialReference.WGS84.Wkid;
        var geographyFilter = storageSrid == wgs84Srid
            ? $"{filterGeometry}::geography"
            : $"ST_Transform({filterGeometry}, {wgs84Srid})::geography";
        var segment = $"GREATEST({maxDistanceExpression}, {Sql(MinFilterSegmentMeters)})";
        var latMeters = Sql(MinMetersPerLatitudeDegree);
        var lonMeters = Sql(MinMetersPerEquatorialLongitudeDegree);
        var maxLat = Sql(MaxGeodesicEnvelopeLatitude);
        var maxMeters = Sql(MaxGeodesicEnvelopeMeters);

        var neighbourhood =
            "SELECT n.vertices, n.lat_reach, n.dlat, " +
            $"n.reach / ({lonMeters} * GREATEST(cos(radians(LEAST({maxLat}, n.lat_reach))), 1e-6)) AS dlon " +
            "FROM (SELECT v.vertices, v.reach, " +
            $"v.reach / {latMeters} AS dlat, " +
            $"GREATEST(abs(ST_YMin(v.vertices)), abs(ST_YMax(v.vertices))) + v.reach / {latMeters} AS lat_reach " +
            $"FROM (SELECT g.vertices, {maxDistanceExpression} + CASE WHEN ST_Dimension(g.vertices) = 0 THEN 0 ELSE {segment} / 2.0 END AS reach " +
            $"FROM (SELECT ST_Segmentize({geographyFilter}, {segment})::geometry AS vertices) g) v) n";
        var expanded = $"SELECT b.lat_reach, b.dlat, b.dlon, ST_Expand(b.vertices, b.dlon, b.dlat) AS box FROM ({neighbourhood}) b";

        if (storageSrid == wgs84Srid)
        {
            var envelope =
                $"(SELECT CASE WHEN e.dlat IS NULL OR {maxDistanceExpression} >= {maxMeters} OR e.lat_reach >= {maxLat} OR e.dlon >= 180 " +
                $"THEN ST_MakeEnvelope(-180, -90, 180, 90, {wgs84Srid}) " +
                $"ELSE ST_SetSRID(e.box, {wgs84Srid}) END FROM ({expanded}) e)";
            return $"({geometryExpression} && {envelope}" +
                   $" OR {geometryExpression} && ST_Translate({envelope}, 360, 0)" +
                   $" OR {geometryExpression} && ST_Translate({envelope}, -360, 0))";
        }

        var maxDegrees = Sql(MaxTransformedReachDegrees);
        var projectedEnvelope =
            $"(SELECT CASE WHEN e.dlat IS NULL OR {maxDistanceExpression} >= {maxMeters} OR e.lat_reach >= {maxLat} " +
            $"OR ST_XMin(e.box) < -180 OR ST_XMax(e.box) > 180 OR e.dlat > {maxDegrees} OR e.dlon > {maxDegrees} " +
            $"THEN ST_MakeEnvelope(-180, -90, 180, 90, {storageSrid}) " +
            $"ELSE ST_Expand(ST_Envelope(ST_Transform(ST_Segmentize(e.box, GREATEST(ST_XMax(e.box) - ST_XMin(e.box), ST_YMax(e.box) - ST_YMin(e.box)) / {ProjectedEnvelopeSegments}), {storageSrid})), " +
            $"{Sql(ProjectedEnvelopeMargin)} * GREATEST(ST_XMax(e.box) - ST_XMin(e.box), ST_YMax(e.box) - ST_YMin(e.box))) END " +
            $"FROM ({expanded}) e)";
        return $"{geometryExpression} && {projectedEnvelope}";
    }

    private static bool ShouldUseGeodesicKnn(CoreGeometryStorageType geometryStorageType, FeatureQuery query)
    {
        if (geometryStorageType == CoreGeometryStorageType.Geography)
        {
            return true;
        }

        if (!query.SpatialReferenceSrid.HasValue)
        {
            return false;
        }

        // The curated canonical geographic-SRID list is the primary source of truth. Until the
        // classifier unification replaces this heuristic, add a safety net: an SRID in the
        // EPSG geographic 2D range (4000-4999) that is not on the allowlist is still a lat/lon
        // degree CRS (e.g. 4674 SIRGAS 2000, 4490 CGCS2000). Planar degree KNN on those would
        // produce meaningless distances, so route them through the same geodesic path as 4326.
        // The narrow 4xxx geocentric/3D codes (4978/4979) are out of scope for 2D KNN.
        var srid = query.SpatialReferenceSrid.Value;
        return DistanceConversions.IsGeographicSrid(srid) || IsUnlistedGeographicSridRange(srid);
    }
}
