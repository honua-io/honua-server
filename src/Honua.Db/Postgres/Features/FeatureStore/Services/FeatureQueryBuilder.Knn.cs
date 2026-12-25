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
            var geographyOperand = _geometryProcessor.GetGeographyOperand(geometryStorageType, query.SpatialReferenceSrid);
            var filterGeometry = BuildGeographyFilterExpression(spatialFilter.Value, query, ref paramIndex);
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
