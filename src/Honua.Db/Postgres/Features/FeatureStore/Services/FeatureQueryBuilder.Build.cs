// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.ObjectPool;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder : IFeatureQueryBuilder
{
    private const double WebMercatorEarthRadius = 6378137d;
    private const double WebMercatorMaxLatitude = 85.05112878d;

    private readonly ObjectPool<StringBuilder> _stringBuilderPool;
    private readonly IGeometryProcessor _geometryProcessor;
    private readonly string _tableName;

    public FeatureQueryBuilder(
        ObjectPool<StringBuilder> stringBuilderPool,
        IGeometryProcessor geometryProcessor,
        string? schemaName = null)
    {
        _stringBuilderPool = stringBuilderPool ?? throw new ArgumentNullException(nameof(stringBuilderPool));
        _geometryProcessor = geometryProcessor ?? throw new ArgumentNullException(nameof(geometryProcessor));

        _tableName = DatabaseSchema.GetFeaturesTableName(schemaName);
    }

    private delegate void SelectClauseBuilder(
        StringBuilder sql, FeatureQuery query, CoreGeometryStorageType geometryStorageType,
        bool isKnnQuery, SpatialFilter? spatialFilter, ref int paramIndex, List<object> parameters);

    public CoreParameterizedQuery BuildSelectQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
        => BuildFormatSelectQuery(query, geometryStorageType, BuildSelectClause);

    public CoreParameterizedQuery BuildProjectedPointQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        GuardVersionedReadSupported(query, "projected-point");
        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var pointGeometry = _geometryProcessor.GetGeometryOperand(geometryStorageType, layerSrid: query.SpatialReferenceSrid);
            var pointXExpression = "ST_X(point_geom)";
            var pointYExpression = "ST_Y(point_geom)";

            if (ShouldUseFastWebMercatorProjection(query))
            {
                pointXExpression = BuildWebMercatorXExpression("point_geom");
                pointYExpression = BuildWebMercatorYExpression("point_geom");
            }
            else if (query.OutputSrid.HasValue &&
                (!query.SpatialReferenceSrid.HasValue || query.OutputSrid.Value != query.SpatialReferenceSrid.Value))
            {
                pointGeometry = DatumTransformSql.TransformToOutputSrid(pointGeometry, query);
            }

            if (query.RasterPointGrid is { } pointGrid)
            {
                var originXParam = paramIndex++;
                parameters.Add(pointGrid.OriginX);
                var cellWidthParam = paramIndex++;
                parameters.Add(pointGrid.CellWidth);
                var originYParam = paramIndex++;
                parameters.Add(pointGrid.OriginY);
                var cellHeightParam = paramIndex++;
                parameters.Add(pointGrid.CellHeight);

                sql.Append(CultureInfo.InvariantCulture,
                    $"WITH point_source AS (SELECT {DatabaseSchema.ObjectIdColumn}, {pointGeometry} AS point_geom FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1");
                AppendWhereClause(sql, query, ref paramIndex, parameters);
                AppendTemporalFilter(sql, query, ref paramIndex, parameters);
                AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);
                sql.Append("), projected_points AS (SELECT ")
                    .Append(DatabaseSchema.ObjectIdColumn)
                    .Append(", ")
                    .Append(pointXExpression)
                    .Append(" AS x, ")
                    .Append(pointYExpression)
                    .Append(" AS y FROM point_source), snapped_points AS (SELECT ")
                    .Append(DatabaseSchema.ObjectIdColumn)
                    .Append(", x, y, ");
                sql.Append(CultureInfo.InvariantCulture, $"FLOOR((x - ${originXParam}) / ${cellWidthParam})::bigint AS cell_x, ");
                sql.Append(CultureInfo.InvariantCulture, $"FLOOR((${originYParam} - y) / ${cellHeightParam})::bigint AS cell_y ");
                sql.Append("FROM projected_points) SELECT AVG(x)::double precision AS x, AVG(y)::double precision AS y FROM snapped_points GROUP BY cell_x, cell_y ORDER BY cell_x, cell_y");
            }
            else
            {
                sql.Append(CultureInfo.InvariantCulture,
                    $"WITH point_source AS (SELECT {DatabaseSchema.ObjectIdColumn}, {pointGeometry} AS point_geom FROM {_tableName} WHERE {DatabaseSchema.LayerIdColumn} = $1");
                AppendWhereClause(sql, query, ref paramIndex, parameters);
                AppendTemporalFilter(sql, query, ref paramIndex, parameters);
                AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);
                sql.Append(") SELECT ")
                    .Append(pointXExpression)
                    .Append(" AS x, ")
                    .Append(pointYExpression)
                    .Append(" AS y FROM point_source ORDER BY objectid");
            }

            if (query.Limit.HasValue)
            {
                sql.Append(CultureInfo.InvariantCulture, $" LIMIT ${paramIndex++}");
            }

            if (query.Offset.HasValue)
            {
                sql.Append(CultureInfo.InvariantCulture, $" OFFSET ${paramIndex}");
            }

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private static bool ShouldUseFastWebMercatorProjection(FeatureQuery query)
        => query.SpatialReferenceSrid == 4326 &&
           query.OutputSrid.HasValue &&
           IsWebMercatorSrid(query.OutputSrid.Value);

    private static bool IsWebMercatorSrid(int srid)
        => Honua.Core.Features.Shared.Models.SpatialReferenceExtensions.IsWebMercatorSrid(srid);

    // Raster point queries are point-only call sites, so inline the same 4326->3857
    // math Honua uses in-process and avoid per-row PostGIS ST_Transform overhead.
    private static string BuildWebMercatorXExpression(string geometryExpression)
        => FormattableString.Invariant(
            $"(ST_X({geometryExpression}) * PI() / 180.0 * {WebMercatorEarthRadius.ToString(CultureInfo.InvariantCulture)})");

    private static string BuildWebMercatorYExpression(string geometryExpression)
    {
        var minLatitude = (-WebMercatorMaxLatitude).ToString(CultureInfo.InvariantCulture);
        var maxLatitude = WebMercatorMaxLatitude.ToString(CultureInfo.InvariantCulture);
        var clampedLatitude = FormattableString.Invariant(
            $"LEAST(GREATEST(ST_Y({geometryExpression}), {minLatitude}), {maxLatitude})");
        return FormattableString.Invariant(
            $"(LN(TAN((90.0 + {clampedLatitude}) * PI() / 360.0)) * {WebMercatorEarthRadius.ToString(CultureInfo.InvariantCulture)})");
    }

    public CoreParameterizedQuery BuildSelectGeoServicesPointQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var pointGeometry = _geometryProcessor.GetGeometryOperand(geometryStorageType, layerSrid: query.SpatialReferenceSrid);

            if (query.OutputSrid.HasValue &&
                (!query.SpatialReferenceSrid.HasValue || query.OutputSrid.Value != query.SpatialReferenceSrid.Value))
            {
                pointGeometry = DatumTransformSql.TransformToOutputSrid(pointGeometry, query);
            }

            var pointX = BuildPointCoordinateExpression(pointGeometry, "X");
            var pointY = BuildPointCoordinateExpression(pointGeometry, "Y");
            var (publicIdSelect, attributesSelect) = BuildRawAttributeSelectExpressions(query, ref paramIndex, parameters);
            var featureSource = BuildVersionedFeatureSource(query, "features", ref paramIndex, parameters);
            sql.Append(CultureInfo.InvariantCulture,
                $"SELECT {DatabaseSchema.ObjectIdColumn}, {publicIdSelect} AS public_id, {attributesSelect} AS {DatabaseSchema.AttributesColumn}, {pointX} AS x, {pointY} AS y FROM {featureSource} WHERE {DatabaseSchema.LayerIdColumn} = $1");
            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);
            AppendOrderByClause(sql, query, ref paramIndex, parameters);
            AppendPagination(sql, isKnnQuery: false, query, ref paramIndex);

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private static string BuildPointCoordinateExpression(string geometryExpression, string axis)
        => FormattableString.Invariant(
            $"CASE WHEN GeometryType({geometryExpression}) = 'POINT' THEN ST_{axis}({geometryExpression}) ELSE NULL END");

    public CoreParameterizedQuery BuildSelectGmlQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
        => BuildFormatSelectQuery(query, geometryStorageType, BuildGmlSelectClause);

    public CoreParameterizedQuery BuildSelectGeoJsonQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
        => BuildFormatSelectQuery(query, geometryStorageType, BuildGeoJsonSelectClause);

    public CoreParameterizedQuery BuildSelectRawGeoJsonQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
        => BuildFormatSelectQuery(query, geometryStorageType, BuildRawGeoJsonSelectClause);

    public CoreParameterizedQuery BuildSelectKmlQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
        => BuildFormatSelectQuery(query, geometryStorageType, BuildKmlSelectClause);

    private CoreParameterizedQuery BuildFormatSelectQuery(
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType,
        SelectClauseBuilder buildSelectClause)
    {
        var spatialFilter = query.SpatialFilter;
        var isKnnQuery = spatialFilter.HasValue &&
                         spatialFilter.Value.SpatialRelationship == SpatialRelationship.NearestNeighbor;

        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();

            if (query.Distinct)
            {
                // Wrap the provider-side distinct projection so ordering can address
                // projected JSON attributes without reintroducing feature identity.
                sql.Append("SELECT objectid, geometry, attributes FROM (");
                buildSelectClause(sql, query, geometryStorageType, isKnnQuery, spatialFilter, ref paramIndex, parameters);
                AppendWhereClause(sql, query, ref paramIndex, parameters);
                AppendTemporalFilter(sql, query, ref paramIndex, parameters);
                AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);
                sql.Append(") AS distinct_values");
                AppendDistinctOrderByClause(sql, query, ref paramIndex, parameters);
                AppendPagination(sql, isKnnQuery, query, ref paramIndex);
            }
            else
            {
                buildSelectClause(sql, query, geometryStorageType, isKnnQuery, spatialFilter, ref paramIndex, parameters);
                AppendWhereClause(sql, query, ref paramIndex, parameters);
                AppendTemporalFilter(sql, query, ref paramIndex, parameters);
                AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);
                AppendOrderByClause(sql, query, ref paramIndex, parameters);
                AppendKnnOrdering(sql, isKnnQuery, spatialFilter, query, geometryStorageType, ref paramIndex);
                AppendPagination(sql, isKnnQuery, query, ref paramIndex);
            }

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    public CoreParameterizedQuery BuildCountQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();

            if (query.Distinct)
            {
                // Count distinct attribute tuples, matching the select path's projection.
                // Bind attribute parameters before the versioned source so $n lines up
                // with BuildAttributesSelectExpression's appearance order.
                var attributesSelect = BuildAttributesSelectExpression(query, ref paramIndex, parameters);
                var featureSource = BuildVersionedFeatureSource(query, "features", ref paramIndex, parameters);
                sql.Append(CultureInfo.InvariantCulture,
                    $"SELECT COUNT(*) FROM (SELECT DISTINCT {attributesSelect} AS attributes FROM {featureSource} WHERE {DatabaseSchema.LayerIdColumn} = $1");
                AppendWhereClause(sql, query, ref paramIndex, parameters);
                AppendTemporalFilter(sql, query, ref paramIndex, parameters);
                AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);
                sql.Append(") AS distinct_values");
            }
            else
            {
                var featureSource = BuildVersionedFeatureSource(query, "features", ref paramIndex, parameters);
                sql.Append(CultureInfo.InvariantCulture, $"SELECT COUNT(*) FROM {featureSource} WHERE {DatabaseSchema.LayerIdColumn} = $1");

                AppendWhereClause(sql, query, ref paramIndex, parameters);
                AppendTemporalFilter(sql, query, ref paramIndex, parameters);
                AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);
            }

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    public CoreParameterizedQuery BuildObjectIdsQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        var spatialFilter = query.SpatialFilter;
        var isKnnQuery = spatialFilter.HasValue &&
                         spatialFilter.Value.SpatialRelationship == SpatialRelationship.NearestNeighbor;

        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var objectIdExpression = DatabaseSchema.ObjectIdColumn;
            if (query.ReturnPublicObjectIds &&
                !string.IsNullOrWhiteSpace(query.PublicIdAttributeName) &&
                !query.PublicIdAttributeName.Equals(DatabaseSchema.ObjectIdColumn, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsValidJsonAttributeKey(query.PublicIdAttributeName))
                {
                    throw new ArgumentException($"Invalid field name for public object ID: {query.PublicIdAttributeName}");
                }

                // Legacy public ID aliases may have no JSON value; match feature serialization's fallback.
                objectIdExpression = $"COALESCE((attributes ->> ${paramIndex++})::bigint, {DatabaseSchema.ObjectIdColumn})";
                parameters.Add(query.PublicIdAttributeName);
            }

            var featureSource = BuildVersionedFeatureSource(query, "features", ref paramIndex, parameters);

            sql.Append(CultureInfo.InvariantCulture, $"SELECT {objectIdExpression} FROM {featureSource} WHERE {DatabaseSchema.LayerIdColumn} = $1");

            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);
            AppendOrderByClause(sql, query, ref paramIndex, parameters);
            AppendKnnOrdering(sql, isKnnQuery, spatialFilter, query, geometryStorageType, ref paramIndex);
            AppendPagination(sql, isKnnQuery, query, ref paramIndex);

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    public CoreParameterizedQuery BuildPreChangeObjectIdsQuery(
        int layerId,
        FeatureQuery query,
        IReadOnlyCollection<long> changeIds,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        ArgumentNullException.ThrowIfNull(changeIds);
        GuardVersionedReadSupported(query, "pre-change image");
        if (query.SpatialFilter is { } spatial &&
            (spatial.SpatialRelationship == SpatialRelationship.NearestNeighbor || spatial.ReturnDistance))
        {
            // These shapes bind a geometry ahead of the WHERE parameters, which would collide with the
            // change-id parameter emitted by the source below.
            throw new NotSupportedException("Nearest-neighbor or distance-returning reads of pre-change images are not supported.");
        }

        var sql = _stringBuilderPool.Get();
        try
        {
            var paramIndex = 2;
            var parameters = new List<object>();
            var changeIdsParam = paramIndex++;
            parameters.Add(changeIds.ToArray());

            var objectId = DatabaseSchema.ObjectIdColumn;
            var layerIdColumn = DatabaseSchema.LayerIdColumn;
            var geometryImage = geometryStorageType switch
            {
                CoreGeometryStorageType.Geography => "c.pre_geometry::geography",
                CoreGeometryStorageType.Bytea => "ST_AsEWKB(c.pre_geometry)",
                _ => "c.pre_geometry"
            };

            sql.Append(CultureInfo.InvariantCulture,
                $"SELECT {objectId} FROM (SELECT c.{objectId}, c.{layerIdColumn}, {geometryImage} AS {DatabaseSchema.GeometryColumn}, " +
                $"c.pre_attributes AS {DatabaseSchema.AttributesColumn}, " +
                $"c.pre_created_at AS created_at, c.pre_updated_at AS updated_at FROM honua.feature_changes c " +
                $"WHERE c.change_id = ANY(${changeIdsParam}) AND c.pre_attributes IS NOT NULL) AS features " +
                $"WHERE {layerIdColumn} = $1");

            AppendWhereClause(sql, query, ref paramIndex, parameters);
            AppendTemporalFilter(sql, query, ref paramIndex, parameters);
            AppendSpatialFilter(sql, query, geometryStorageType, ref paramIndex, parameters);

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    public CoreParameterizedQuery BuildSelectFlatGeobufQuery(
        MetadataV2Object resource,
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        return BuildEncodedBinaryQuery("ST_AsFlatGeobuf", includeIndex: true, resource, query, geometryStorageType);
    }

    public CoreParameterizedQuery BuildSelectGeobufQuery(
        MetadataV2Object resource,
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        return BuildEncodedBinaryQuery(GeobufGeometrySql.Encoder, includeIndex: false, resource, query, geometryStorageType);
    }

    public CoreParameterizedQuery BuildOptimizedSelectQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, query);
        return BuildOptimizedSelectWithWindowCountQuery(query, geometryStorageType, geometrySelect, aliasGeometry: false);
    }

    public CoreParameterizedQuery BuildOptimizedSelectGmlQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        var geometrySelect = _geometryProcessor.GetGeometryGmlExpression(geometryStorageType, query);
        return BuildOptimizedSelectWithWindowCountQuery(query, geometryStorageType, geometrySelect, aliasGeometry: true);
    }

    public CoreParameterizedQuery BuildOptimizedSelectGeoJsonQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        var geometrySelect = _geometryProcessor.GetGeometryGeoJsonExpression(geometryStorageType, query);
        return BuildOptimizedSelectWithWindowCountQuery(query, geometryStorageType, geometrySelect, aliasGeometry: true);
    }

    public CoreParameterizedQuery BuildOptimizedSelectKmlQuery(
        int layerId,
        FeatureQuery query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        var geometrySelect = _geometryProcessor.GetGeometryKmlExpression(geometryStorageType, query);
        return BuildOptimizedSelectWithWindowCountQuery(query, geometryStorageType, geometrySelect, aliasGeometry: true);
    }

    public CoreParameterizedQuery BuildExtentQuery(
        int layerId,
        FeatureQuery? query,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry)
    {
        GuardVersionedReadSupported(query, "extent");
        var effectiveQuery = query ?? new FeatureQuery();
        var extentExpression = _geometryProcessor.GetGeometryOperand(geometryStorageType, null, effectiveQuery.SpatialReferenceSrid);

        // PostGIS can resolve the source CRS from each stored geometry. An output CRS
        // must still transform coordinates when the caller has no source-CRS hint.
        if (effectiveQuery.OutputSrid.HasValue &&
            effectiveQuery.OutputSrid != effectiveQuery.SpatialReferenceSrid)
        {
            extentExpression = DatumTransformSql.TransformToOutputSrid(extentExpression, effectiveQuery);
        }

        var sql = _stringBuilderPool.Get();
        try
        {
            // PostgreSQL does not fold repeated PostGIS calls. Selecting the decoded or
            // reprojected geometry once in a materialized CTE keeps ST_Extent and the SRID
            // aggregates from evaluating that expression up to six times per row.
            sql.Append(CultureInfo.InvariantCulture, $@"
            WITH extent_rows AS MATERIALIZED (
                SELECT {extentExpression} AS geom
                FROM {_tableName}
                WHERE {DatabaseSchema.LayerIdColumn} = $1");

            var paramIndex = 2;
            var parameters = new List<object>();

            AppendWhereClause(sql, effectiveQuery, ref paramIndex, parameters);
            AppendTemporalFilter(sql, effectiveQuery, ref paramIndex, parameters);
            AppendSpatialFilter(sql, effectiveQuery, geometryStorageType, ref paramIndex, parameters);

            sql.Append(@"
            )
            SELECT
                ST_XMin(extent), ST_YMin(extent), ST_XMax(extent), ST_YMax(extent),
                min_srid, max_srid
            FROM (
                SELECT ST_Extent(geom) as extent,
                    MIN(ST_SRID(geom)) FILTER (WHERE NOT ST_IsEmpty(geom)) as min_srid,
                    MAX(ST_SRID(geom)) FILTER (WHERE NOT ST_IsEmpty(geom)) as max_srid
                FROM extent_rows
                WHERE geom IS NOT NULL
            ) AS extent_query");
            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    public CoreParameterizedQuery BuildTemporalExtentQuery(int layerId, string fieldName, TemporalPropertyType propertyType)
        => BuildTemporalExtentQuery(layerId, fieldName, propertyType, query: null);

    public CoreParameterizedQuery BuildTemporalExtentQuery(
        int layerId,
        string fieldName,
        TemporalPropertyType propertyType,
        FeatureQuery? query)
    {
        if (!IsValidFieldName(fieldName))
        {
            throw new ArgumentException($"Invalid field name for temporal extent: {fieldName}", nameof(fieldName));
        }

        var parameters = new List<object>();
        var paramIndex = 2;
        var fieldParamIndex = paramIndex++;
        parameters.Add(fieldName);

        var attributeValue = DatabaseSchema.BuildJsonPathParameter(fieldParamIndex);
        // The same date/datetime attribute can be persisted as ISO-8601 text (seeded
        // rows) or as epoch-milliseconds rendered as text (Esri applyEdits). A bare
        // ::timestamptz/::date cast on epoch-ms text raises SQLSTATE 22008 and 500s the
        // WMS/WMTS GetCapabilities document and the temporalExtent
        // resource. Use the same epoch-aware cast the order-by/filter
        // paths already apply so MIN/MAX over the configured time field succeeds
        // regardless of the on-disk encoding.
        var fieldExpression = propertyType switch
        {
            TemporalPropertyType.DateTime => BuildEpochAwareOrderByCast(attributeValue, "timestamptz"),
            TemporalPropertyType.Date => BuildEpochAwareOrderByCast(attributeValue, "date"),
            _ => attributeValue
        };

        var sql = _stringBuilderPool.Get();
        try
        {
            sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT MIN({fieldExpression}) AS min_value, MAX({fieldExpression}) AS max_value
            FROM {_tableName}
            WHERE {DatabaseSchema.LayerIdColumn} = $1
              AND {fieldExpression} IS NOT NULL");

            if (query.HasValue)
            {
                AppendWhereClause(sql, query.Value, ref paramIndex, parameters);
            }

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    public CoreParameterizedQuery BuildMvtTileQuery(
        int layerId,
        int x,
        int y,
        int z,
        FeatureQuery? query,
        TileOptions tileOptions,
        TileLimits tileLimits,
        CoreGeometryStorageType geometryStorageType = CoreGeometryStorageType.Geometry,
        Honua.Core.Features.Tiles.GridGeometry? gridGeometry = null)
        => BuildMvtTileQuery(
            layerId,
            x,
            y,
            z,
            query,
            tileOptions,
            tileLimits,
            geometryStorageType,
            gridGeometry,
            MvtTileBudgetStep.Full);

    internal CoreParameterizedQuery BuildMvtTileQuery(
        int layerId,
        int x,
        int y,
        int z,
        FeatureQuery? query,
        TileOptions tileOptions,
        TileLimits tileLimits,
        CoreGeometryStorageType geometryStorageType,
        Honua.Core.Features.Tiles.GridGeometry? gridGeometry,
        MvtTileBudgetStep budgetStep)
    {
        GuardVersionedReadSupported(query, "mvt-tile");

        // Operator-defined custom gridset: the caller only supplies a gridGeometry for
        // custom gridsets (the two built-in pyramids are passed as null), so the tile envelope and
        // target SRID come from the gridset geometry. The built-in pyramids keep the original
        // byte-identical path below so the OGC CITE snapshot guard stays green.
        if (gridGeometry is not null)
        {
            return BuildCustomGridsetMvtTileQuery(
                layerId, x, y, z, query, tileOptions, tileLimits, geometryStorageType, gridGeometry, budgetStep);
        }

        var sql = _stringBuilderPool.Get();
        try
        {
            var parameters = new List<object>();
            var geometryOperand = _geometryProcessor.GetGeometryOperand(geometryStorageType, "f.geometry", query?.SpatialReferenceSrid);
            var geometryForTile = geometryOperand;
            var filterGeometryOperand = geometryOperand;

            var targetTileSrid = query.HasValue && query.Value.OutputSrid == 4326 ? 4326 : 3857;
            var isGeographicTile = targetTileSrid == 4326;
            var tileBounds = isGeographicTile
                ? TileMath.GetTileBoundsGeographic(x, y, z)
                : TileMath.GetTileBounds(x, y, z);
            var tileWidth = tileBounds.XMax - tileBounds.XMin;
            var tileExtent = tileOptions.TileExtent > 0 ? tileOptions.TileExtent : 4096;
            var bufferMapUnits = tileOptions.TileBuffer > 0
                ? (tileOptions.TileBuffer / (double)tileExtent) * tileWidth
                : 0d;

            var tileEnvelope = isGeographicTile
                ? BuildGeographicTileEnvelope(tileBounds)
                : "ST_TileEnvelope($2, $3, $4)";
            // Clip the buffered tile envelope to the valid extent of its CRS. At low zoom
            // (z=1, z=2) the buffer pushes the Web Mercator envelope past +/-20037508 m;
            // transforming that out-of-range box to a geographic layer CRS yields non-finite
            // latitudes and silently drops features (empty MVT at z=1/z=2).
            // ST_TileEnvelope(0,0,0) is the full valid EPSG:3857 extent. The geographic
            // (WorldCRS84Quad) path needs the same guard: with default buffer/extent the
            // expanded envelope exceeds +/-90 latitude at low zooms (11.25 deg at z0), and
            // ST_Transform to a projected layer CRS then fails with "latitude or longitude
            // exceeded limits", so clamp to the valid WGS 84 envelope first.
            var tileEnvelopeWithBuffer = isGeographicTile
                ? $"ST_Intersection(ST_Expand({tileEnvelope}, $5), ST_MakeEnvelope(-180, -90, 180, 90, 4326))"
                : $"ST_Intersection(ST_Expand({tileEnvelope}, $5), ST_TileEnvelope(0, 0, 0))";

            parameters.Add(layerId);
            parameters.Add(z);
            parameters.Add(x);
            parameters.Add(y);
            parameters.Add(bufferMapUnits);
            parameters.Add(tileExtent);
            parameters.Add(tileOptions.TileBuffer);
            var paramIndex = 8;

            var tileEnvelopeForFilter = tileEnvelopeWithBuffer;
            if (query.HasValue && query.Value.SpatialReferenceSrid.HasValue)
            {
                var layerSrid = query.Value.SpatialReferenceSrid.Value;
                if (layerSrid != targetTileSrid)
                {
                    // Route through the shared clamp so a polar vertex in a geographic layer
                    // cannot abort the Web Mercator tile statement. The catalog
                    // selection is the grid whose area contains this tile.
                    var selection = TileDatumSelection(query, layerSrid, targetTileSrid, tileBounds);
                    geometryForTile = selection is null
                        ? DatumTransformSql.CachedTransformExpression(geometryOperand, layerSrid, targetTileSrid)
                        : DatumTransformSql.BuildTransformExpression(geometryOperand, targetTileSrid, selection, layerSrid);
                    (filterGeometryOperand, tileEnvelopeForFilter) = MvtTileFilterSql.ResolveTileFilter(
                        new MvtTileFilterContext { LayerSrid = layerSrid, TargetTileSrid = targetTileSrid, IsGeographicTile = isGeographicTile, Zoom = z, IsCustomGrid = false },
                        new MvtTileEnvelopeTransform { BufferedEnvelope = tileEnvelopeWithBuffer, TileWidth = tileWidth, LayerSrid = layerSrid, TargetTileSrid = targetTileSrid, Selection = selection },
                        (geometryOperand, geometryForTile));
                }
            }
            else
            {
                // Layer SRID unknown: clamp geographic rows by their runtime SRID.
                geometryForTile = DatumTransformSql.CachedTransformExpressionForRuntimeSrid(geometryOperand, targetTileSrid);
                filterGeometryOperand = geometryForTile;
            }

            geometryForTile = MvtTileBudget.ApplySimplification(
                geometryForTile,
                MvtTileBudgetStep.Full,
                isGeographicTile,
                z,
                tileWidth,
                tileExtent,
                tileOptions.SimplifyZoom,
                value =>
                {
                    var simplifyParam = $"${paramIndex++}";
                    parameters.Add(value);
                    return simplifyParam;
                });

            var originalGeometryForTile = geometryForTile;
            if (!budgetStep.IsFull && !budgetStep.HasPointThinning)
            {
                geometryForTile = MvtTileBudget.Generalize(
                    geometryForTile,
                    MvtTileBudget.Tolerance(z, tileWidth, tileExtent, isGeographicTile, budgetStep),
                    value =>
                    {
                        var token = $"${paramIndex++}";
                        parameters.Add(value);
                        return token;
                    });
            }

            var attributesSelect = budgetStep.OmitAttributes
                ? null
                : BuildMaskedAttributesColumn(
                    ResolveMaskedFields(query ?? new FeatureQuery()),
                    ref paramIndex,
                    parameters);

            var effectiveLimit = MvtTileBudget.EffectiveFeatureLimit(tileLimits.MaxFeaturesPerTile, budgetStep);
            var pointGrid = budgetStep.PointGridCells is int cells && cells > 0
                ? MvtTileBudget.BuildPointGridCellExpressions(
                    new("_tile_geom", tileBounds, cells),
                    value =>
                    {
                        var token = $"${paramIndex++}";
                        parameters.Add(value);
                        return token;
                    })
                : null;
            var filterEnvelopeSql = $"(SELECT {tileEnvelopeForFilter})";

            if (pointGrid is { } grid)
            {
                sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', $6, 'geom') AS mvt
            FROM (
                SELECT DISTINCT ON ({grid.CellX}, {grid.CellY})
                    _mvt.{DatabaseSchema.ObjectIdColumn},
                    ST_AsMVTGeom(_mvt._tile_geom, {tileEnvelope}, $6, $7) AS geom
                FROM (
                    SELECT
                        f.{DatabaseSchema.ObjectIdColumn},
                        {geometryForTile} AS _tile_geom
                    FROM (
                        SELECT f.{DatabaseSchema.ObjectIdColumn}, f.geometry
                        FROM {_tableName} f
                        WHERE {DatabaseSchema.LayerIdColumn} = $1");
                if (query != null)
                {
                    AppendWhereClause(sql, (FeatureQuery)query, ref paramIndex, parameters);
                    AppendTemporalFilter(sql, (FeatureQuery)query, ref paramIndex, parameters);
                    AppendSpatialFilter(sql, (FeatureQuery)query, geometryStorageType, ref paramIndex, parameters);
                }

                sql.Append(CultureInfo.InvariantCulture, $@"
                        AND {filterGeometryOperand} && {filterEnvelopeSql}
                        AND ST_Intersects({filterGeometryOperand}, {filterEnvelopeSql})");
                if (effectiveLimit > 0)
                {
                    var limitParam = $"${paramIndex++}";
                    parameters.Add(effectiveLimit);
                    sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {MvtTileBudget.ThinningOrder(DatabaseSchema.ObjectIdColumn)} LIMIT {limitParam}");
                }

                sql.Append(CultureInfo.InvariantCulture, $@"
                    ) f
                ) AS _mvt
                WHERE _mvt._tile_geom IS NOT NULL
                ORDER BY {grid.CellX}, {grid.CellY}, hashint8((_mvt.{DatabaseSchema.ObjectIdColumn})::bigint), _mvt.{DatabaseSchema.ObjectIdColumn}
            ) AS tile");
                return new CoreParameterizedQuery(sql.ToString(), parameters);
            }

            if (effectiveLimit > 0)
            {
                var rawCols = attributesSelect is null
                    ? $"f.{DatabaseSchema.ObjectIdColumn}, f.geometry"
                    : $"f.{DatabaseSchema.ObjectIdColumn}, f.geometry, f.{DatabaseSchema.AttributesColumn}";
                var attrProjection = attributesSelect is null ? string.Empty : $",\n                    {attributesSelect}";
                sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', $6, 'geom') AS mvt
            FROM (
                SELECT
                    f.{DatabaseSchema.ObjectIdColumn}{attrProjection},
                    {MvtTileBudget.EncodeGeometry(geometryForTile, originalGeometryForTile, new(tileEnvelope, "$6", "$7"))} AS geom
                FROM (
                    SELECT {rawCols}
                    FROM {_tableName} f
                    WHERE {DatabaseSchema.LayerIdColumn} = $1");
                if (query != null)
                {
                    AppendWhereClause(sql, (FeatureQuery)query, ref paramIndex, parameters);
                    AppendTemporalFilter(sql, (FeatureQuery)query, ref paramIndex, parameters);
                    AppendSpatialFilter(sql, (FeatureQuery)query, geometryStorageType, ref paramIndex, parameters);
                }

                var limitParam = $"${paramIndex++}";
                parameters.Add(effectiveLimit);
                sql.Append(CultureInfo.InvariantCulture, $@"
                    AND {filterGeometryOperand} && {filterEnvelopeSql}
                    AND ST_Intersects({filterGeometryOperand}, {filterEnvelopeSql})
                    ORDER BY {MvtTileBudget.ThinningOrder(DatabaseSchema.ObjectIdColumn)} LIMIT {limitParam}
                ) f
            ) AS tile");
                return new CoreParameterizedQuery(sql.ToString(), parameters);
            }

            if (attributesSelect is null)
            {
                sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', $6, 'geom') AS mvt
            FROM (
                SELECT
                    {DatabaseSchema.ObjectIdColumn},
                    {MvtTileBudget.EncodeGeometry(geometryForTile, originalGeometryForTile, new(tileEnvelope, "$6", "$7"))} AS geom
                FROM {_tableName} f
                WHERE {DatabaseSchema.LayerIdColumn} = $1");
            }
            else
            {
                sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', $6, 'geom') AS mvt
            FROM (
                SELECT
                    {DatabaseSchema.ObjectIdColumn},
                    {attributesSelect},
                    {MvtTileBudget.EncodeGeometry(geometryForTile, originalGeometryForTile, new(tileEnvelope, "$6", "$7"))} AS geom
                FROM {_tableName} f
                WHERE {DatabaseSchema.LayerIdColumn} = $1");
            }

            if (query != null)
            {
                AppendWhereClause(sql, (FeatureQuery)query, ref paramIndex, parameters);
                AppendTemporalFilter(sql, (FeatureQuery)query, ref paramIndex, parameters);
                AppendSpatialFilter(sql, (FeatureQuery)query, geometryStorageType, ref paramIndex, parameters);
            }

            sql.Append(CultureInfo.InvariantCulture, $@"
                    AND {filterGeometryOperand} && {tileEnvelopeForFilter}
                    AND ST_Intersects({filterGeometryOperand}, {tileEnvelopeForFilter})");
            AppendTileBudgetLimit(
                sql, parameters, effectiveLimit);

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private CoreParameterizedQuery BuildCustomGridsetMvtTileQuery(
        int layerId,
        int x,
        int y,
        int z,
        FeatureQuery? query,
        TileOptions tileOptions,
        TileLimits tileLimits,
        CoreGeometryStorageType geometryStorageType,
        Honua.Core.Features.Tiles.GridGeometry gridGeometry,
        MvtTileBudgetStep budgetStep)
    {
        var tileBounds = gridGeometry.GetTileBounds(x, y, z)
            ?? throw new ArgumentOutOfRangeException(
                nameof(z),
                $"Tile matrix level '{z}' is not part of gridset '{gridGeometry.Id}'.");

        var sql = _stringBuilderPool.Get();
        try
        {
            var parameters = new List<object>();
            var geometryOperand = _geometryProcessor.GetGeometryOperand(geometryStorageType, "f.geometry", query?.SpatialReferenceSrid);

            var targetTileSrid = gridGeometry.Srid;
            var tileExtent = tileOptions.TileExtent > 0 ? tileOptions.TileExtent : 4096;
            var tileSpanX = tileBounds.XMax - tileBounds.XMin;
            // Buffer in gridset-CRS units: pixels of buffer / tile extent * tile span (CRS units).
            var bufferMapUnits = tileOptions.TileBuffer > 0
                ? (tileOptions.TileBuffer / (double)tileExtent) * tileSpanX
                : 0d;

            var tileEnvelope = FormattableString.Invariant(
                $"ST_MakeEnvelope({SqlDouble(tileBounds.XMin)}, {SqlDouble(tileBounds.YMin)}, {SqlDouble(tileBounds.XMax)}, {SqlDouble(tileBounds.YMax)}, {targetTileSrid})");

            // $1 layerId, $2 bufferMapUnits, $3 tileExtent, $4 tileBuffer (pixels).
            parameters.Add(layerId);
            parameters.Add(bufferMapUnits);
            parameters.Add(tileExtent);
            parameters.Add(tileOptions.TileBuffer);
            var paramIndex = 5;

            // The buffered tile envelope, expressed in the gridset CRS.
            // Geographic gridsets must clamp expanded bounds to [-180, -90, 180, 90] so polar
            // tiles expanded by buffer pixels never pass out-of-range latitudes into ST_Transform.
            var isGeographicGrid = gridGeometry.IsGeographic || GeographicSridClassifier.IsGeographicSrid(targetTileSrid);
            var tileEnvelopeWithBuffer = isGeographicGrid
                ? $"ST_Intersection(ST_Expand({tileEnvelope}, $2), ST_MakeEnvelope(-180, -90, 180, 90, {targetTileSrid}))"
                : $"ST_Expand({tileEnvelope}, $2)";

            // Reproject the stored geometry into the gridset SRID for tile rasterization, and push
            // the spatial filter down in the layer's storage SRID so the GiST index is usable.
            // A geographic layer aimed at a Web Mercator gridset is clamped first.
            // The catalog selection matches feature query output.
            var selection = TileDatumSelection(query, query?.SpatialReferenceSrid, targetTileSrid, tileBounds);
            var geometryForTile = query?.SpatialReferenceSrid is { } storageSrid
                ? selection is null
                    ? DatumTransformSql.CachedTransformExpression(geometryOperand, storageSrid, targetTileSrid)
                    : DatumTransformSql.BuildTransformExpression(geometryOperand, targetTileSrid, selection, storageSrid)
                : DatumTransformSql.CachedTransformExpressionForRuntimeSrid(geometryOperand, targetTileSrid);
            string filterGeometryOperand;
            string tileEnvelopeForFilter;
            if (query.HasValue && query.Value.SpatialReferenceSrid is { } layerSrid && layerSrid != targetTileSrid)
            {
                filterGeometryOperand = geometryOperand;
                tileEnvelopeForFilter = selection is null
                    ? $"ST_Transform({tileEnvelopeWithBuffer}, {layerSrid})"
                    : DatumTransformSql.BuildTransformExpression(
                        tileEnvelopeWithBuffer,
                        layerSrid,
                        DatumOutputSelection.Inverse(selection),
                        targetTileSrid);
            }
            else if (query.HasValue && query.Value.SpatialReferenceSrid is { } sameSrid && sameSrid == targetTileSrid)
            {
                filterGeometryOperand = geometryOperand;
                tileEnvelopeForFilter = tileEnvelopeWithBuffer;
            }
            else
            {
                // Storage SRID unknown: filter in the reprojected (gridset) space.
                filterGeometryOperand = geometryForTile;
                tileEnvelopeForFilter = tileEnvelopeWithBuffer;
            }

            var originalGeometryForTile = geometryForTile;
            if (!budgetStep.IsFull && !budgetStep.HasPointThinning)
            {
                geometryForTile = MvtTileBudget.Generalize(
                    geometryForTile,
                    MvtTileBudget.Tolerance(
                        z,
                        tileSpanX,
                        tileExtent,
                        gridGeometry.IsGeographic,
                        budgetStep,
                        useWebMercatorZoomFloor: false),
                    value =>
                    {
                        var token = $"${paramIndex++}";
                        parameters.Add(value);
                        return token;
                    });
            }

            var attributesSelect = budgetStep.OmitAttributes
                ? null
                : BuildMaskedAttributesColumn(
                    ResolveMaskedFields(query ?? new FeatureQuery()),
                    ref paramIndex,
                    parameters);

            var effectiveLimit = MvtTileBudget.EffectiveFeatureLimit(tileLimits.MaxFeaturesPerTile, budgetStep);
            var pointGrid = budgetStep.PointGridCells is int cells && cells > 0
                ? MvtTileBudget.BuildPointGridCellExpressions(
                    new("_tile_geom", tileBounds, cells),
                    value =>
                    {
                        var token = $"${paramIndex++}";
                        parameters.Add(value);
                        return token;
                    })
                : null;

            if (pointGrid is { } grid)
            {
                var filterEnvelopeSql = $"(SELECT {tileEnvelopeForFilter})";
                sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', $3, 'geom') AS mvt
            FROM (
                SELECT DISTINCT ON ({grid.CellX}, {grid.CellY})
                    _mvt.{DatabaseSchema.ObjectIdColumn},
                    ST_AsMVTGeom(_mvt._tile_geom, {tileEnvelope}, $3, $4) AS geom
                FROM (
                    SELECT
                        f.{DatabaseSchema.ObjectIdColumn},
                        {geometryForTile} AS _tile_geom
                    FROM (
                        SELECT f.{DatabaseSchema.ObjectIdColumn}, f.geometry
                        FROM {_tableName} f
                        WHERE {DatabaseSchema.LayerIdColumn} = $1");
                if (query != null)
                {
                    AppendWhereClause(sql, (FeatureQuery)query, ref paramIndex, parameters);
                    AppendTemporalFilter(sql, (FeatureQuery)query, ref paramIndex, parameters);
                    AppendSpatialFilter(sql, (FeatureQuery)query, geometryStorageType, ref paramIndex, parameters);
                }

                sql.Append(CultureInfo.InvariantCulture, $@"
                        AND {filterGeometryOperand} && {filterEnvelopeSql}
                        AND ST_Intersects({filterGeometryOperand}, {filterEnvelopeSql})");
                if (effectiveLimit > 0)
                {
                    var limitParam = $"${paramIndex++}";
                    parameters.Add(effectiveLimit);
                    sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {MvtTileBudget.ThinningOrder(DatabaseSchema.ObjectIdColumn)} LIMIT {limitParam}");
                }

                sql.Append(CultureInfo.InvariantCulture, $@"
                    ) f
                ) AS _mvt
                WHERE _mvt._tile_geom IS NOT NULL
                ORDER BY {grid.CellX}, {grid.CellY}, hashint8((_mvt.{DatabaseSchema.ObjectIdColumn})::bigint), _mvt.{DatabaseSchema.ObjectIdColumn}
            ) AS tile");
                return new CoreParameterizedQuery(sql.ToString(), parameters);
            }

            if (attributesSelect is null)
            {
                sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', $3, 'geom') AS mvt
            FROM (
                SELECT
                    {DatabaseSchema.ObjectIdColumn},
                    {MvtTileBudget.EncodeGeometry(geometryForTile, originalGeometryForTile, new(tileEnvelope, "$3", "$4"))} AS geom
                FROM {_tableName} f
                WHERE {DatabaseSchema.LayerIdColumn} = $1");
            }
            else
            {
                sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', $3, 'geom') AS mvt
            FROM (
                SELECT
                    {DatabaseSchema.ObjectIdColumn},
                    {attributesSelect},
                    {MvtTileBudget.EncodeGeometry(geometryForTile, originalGeometryForTile, new(tileEnvelope, "$3", "$4"))} AS geom
                FROM {_tableName} f
                WHERE {DatabaseSchema.LayerIdColumn} = $1");
            }

            if (query != null)
            {
                AppendWhereClause(sql, (FeatureQuery)query, ref paramIndex, parameters);
                AppendTemporalFilter(sql, (FeatureQuery)query, ref paramIndex, parameters);
                AppendSpatialFilter(sql, (FeatureQuery)query, geometryStorageType, ref paramIndex, parameters);
            }

            sql.Append(CultureInfo.InvariantCulture, $@"
                    AND {filterGeometryOperand} && {tileEnvelopeForFilter}
                    AND ST_Intersects({filterGeometryOperand}, {tileEnvelopeForFilter})");
            AppendTileBudgetLimit(
                sql, parameters, effectiveLimit);

            return new CoreParameterizedQuery(sql.ToString(), parameters);
        }
        finally
        {
            _stringBuilderPool.Return(sql);
        }
    }

    private static string BuildGeographicTileEnvelope(TileBounds tileBounds)
        => FormattableString.Invariant(
            $"ST_MakeEnvelope({SqlDouble(tileBounds.XMin)}, {SqlDouble(tileBounds.YMin)}, {SqlDouble(tileBounds.XMax)}, {SqlDouble(tileBounds.YMax)}, 4326)");

    private static string SqlDouble(double value)
        => value.ToString("R", CultureInfo.InvariantCulture);

    private static DatumTransformationSelection? TileDatumSelection(
        FeatureQuery? query,
        int? layerSrid,
        int targetSrid,
        TileBounds tileBounds)
    {
        if (query?.OutputDatumTransformation is { } chosen)
        {
            return chosen;
        }

        if (layerSrid is not int from || from == targetSrid)
        {
            return null;
        }

        var area = DatumOutputSelection.AreaForTile(
            tileBounds.XMin, tileBounds.YMin, tileBounds.XMax, tileBounds.YMax, targetSrid);
        return DatumOutputSelection.Resolve(DatumCatalog.Shared, from, targetSrid, area);
    }

    // Preserve the configured feature policy identically across all encoding retries.
    private static void AppendTileBudgetLimit(
        StringBuilder sql,
        List<object> parameters,
        int configuredMaxFeatures)
    {
        if (configuredMaxFeatures > 0)
        {
            var limitParam = $"${parameters.Count + 1}";
            parameters.Add(configuredMaxFeatures);
            sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {MvtTileBudget.ThinningOrder(DatabaseSchema.ObjectIdColumn)} LIMIT {limitParam}");
        }

        sql.Append(@"
                ) AS tile");
    }
}
