// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader : ITileProvider, IPooledTileProvider
{
    public async Task<byte[]?> GetMvtTileAsync(
        int layerId,
        int x,
        int y,
        int z,
        FeatureQuery? query,
        TileOptions tileOptions,
        TileLimits tileLimits,
        GridGeometry? gridGeometry = null,
        CancellationToken cancellationToken = default)
    {
        using var pooled = await GetMvtTilePooledAsync(
            new MvtTileRequest
            {
                LayerId = layerId,
                X = x,
                Y = y,
                Z = z,
                Query = query,
                TileOptions = tileOptions,
                TileLimits = tileLimits,
                GridGeometry = gridGeometry
            },
            cancellationToken).ConfigureAwait(false);
        return pooled is null ? null : pooled.Span.ToArray();
    }

    private bool IsPointLayer
        => _resource.ReadGeometryType() is MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint;

    public async Task<PooledTileData?> GetMvtTilePooledAsync(
        MvtTileRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_geometryColumn is null)
        {
            return null;
        }

        ArgumentNullException.ThrowIfNull(request.TileOptions);
        ArgumentNullException.ThrowIfNull(request.TileLimits);

        var effectiveQuery = await ApplyReadSecurityAsync(
            request.Query ?? new FeatureQuery(),
            cancellationToken).ConfigureAwait(false);
        var spec = ResolveTileBuildSpec(request, effectiveQuery);

        // Tiles within the byte budget use one encode. Only oversized tiles require
        // additional fitting passes.
        return await MvtTileBudgetFitter.ReadPooledAsync(
            new MvtTileBudgetRead<SqlBuilder>(
                request.TileLimits.MaxTileSize,
                step => BuildMvtTileSql(spec, step),
                ExecuteTilePooledAsync)
            {
                ProbePointTile = effectiveQuery.VersionContext is not { IsDefault: false } && IsPointLayer
                    ? token => ProbePointTileAsync(spec, token)
                    : null,
                AtDeepestZoom = request.Z >= request.TileLimits.MaxTileZoom
            },
            cancellationToken).ConfigureAwait(false);
    }

    // Publication metadata is only a hint. A table with an explicit non-point typmod (lines or
    // polygons) keeps topology simplification; Point/MultiPoint or untyped geometry columns on a
    // published point layer are thinned by screen grid. The count stops one row past the dense
    // threshold, so a sparse tile reads only its own points and a dense one at most that many.
    private async Task<PointTileDensity> ProbePointTileAsync(TileBuildSpec spec, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (await IsDenseByPlannerStatisticsAsync(spec, connection, cancellationToken).ConfigureAwait(false))
        {
            return PointTileDensity.Dense;
        }

        var sql = new SqlBuilder();
        var tableName = sql.AddParameter(_qualifiedTableName);
        var columnName = sql.AddParameter(_mapping.GeometryColumn!);
        var expressions = BuildTileGeometryExpressions(sql, spec, MvtTileBudgetStep.Full);
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM pg_catalog.pg_attribute a
                JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
                WHERE a.attrelid = pg_catalog.to_regclass({tableName}) AND a.attname = {columnName}
                  AND c.relkind IN ('r', 'p') AND NOT a.attisdropped
                  AND a.atttypid IN ('geometry'::regtype, 'geography'::regtype)
                  AND (a.atttypmod < 0
                       OR pg_catalog.format_type(a.atttypid, a.atttypmod) ~ '^geo(metry|graphy)[(](Multi)?PointZ?M?(,[0-9]+)?[)]$'))
            THEN (SELECT count(*) FROM (SELECT 1 FROM {BuildFeatureSource(spec.EffectiveQuery, sql)}
            """);
        AppendTileSpatialFilter(sql, spec, expressions);
        sql.Append(CultureInfo.InvariantCulture,
            $" LIMIT {sql.AddParameter(MvtTileBudgetStep.DensePointThreshold + 1)}) AS _probe) END");

        var readRequest = CreateCachedPlanReadRequest(connection, sql, "storage_mapped_point_density");
        var result = await ExecuteScalarWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            long count when count > MvtTileBudgetStep.DensePointThreshold => PointTileDensity.Dense,
            long => PointTileDensity.Sparse,
            _ => PointTileDensity.NotPointColumn
        };
    }

    // Counting a dense tile's first rows reads thousands of heap pages at random, which takes seconds on a cold
    // cache. PostGIS column statistics estimate the tile's rows without reading any. Only an estimate far past the
    // threshold decides; a filtered read, a shared table, a branch version or a column without statistics is counted.
    private async Task<bool> IsDenseByPlannerStatisticsAsync(
        TileBuildSpec spec,
        NpgsqlConnectionLease connection,
        CancellationToken cancellationToken)
    {
        // A refused estimate inside a borrowed transaction would abort it before the exact count runs.
        if (connection.Transaction is not null
            || _layerDiscriminatorColumn is not null
            || spec.EffectiveQuery.VersionContext is { IsDefault: false }
            || HasRowFilter(spec.EffectiveQuery))
        {
            return false;
        }

        var sql = BuildPlannerDensityEstimate(spec);
        if (sql is null)
        {
            return false;
        }

        var readRequest = CreateCachedPlanReadRequest(connection, sql, "storage_mapped_point_density_estimate");
        try
        {
            var estimate = await ExecuteScalarWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
            return estimate is double rows && rows >= MvtTileBudgetStep.EstimatedDensePointRows;
        }
        catch (PostgresException)
        {
            // PostGIS refuses an estimate when the column's statistics hold no spatial histogram; the exact count
            // then decides and reports any error that is not about statistics.
            return false;
        }
    }

    // The estimate reads the stored column's statistics, so it only applies when the tile filters that column
    // in its own CRS; otherwise null.
    private SqlBuilder? BuildPlannerDensityEstimate(TileBuildSpec spec)
    {
        var sql = new SqlBuilder();
        var tableName = sql.AddParameter(_qualifiedTableName);
        var columnName = sql.AddParameter(_mapping.GeometryColumn!);
        var expressions = BuildTileGeometryExpressions(sql, spec, MvtTileBudgetStep.Full);
        if (!string.Equals(expressions.FilterGeometry, expressions.Geometry, StringComparison.Ordinal))
        {
            return null;
        }

        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT _postgis_selectivity(c.oid, {columnName}, (SELECT {expressions.EnvelopeForFilter})) * c.reltuples
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attname = {columnName} AND NOT a.attisdropped
            WHERE c.oid = pg_catalog.to_regclass({tableName}) AND c.relkind IN ('r', 'p') AND c.reltuples > 0
              AND a.atttypid = 'geometry'::regtype
              AND pg_catalog.format_type(a.atttypid, a.atttypmod) ~ '^geometry[(](Multi)?PointZ?M?(,[0-9]+)?[)]$'
              AND EXISTS (SELECT 1 FROM pg_catalog.pg_stats s
                          WHERE s.schemaname = n.nspname AND s.tablename = c.relname AND s.attname = a.attname)
            """);

        return sql;
    }

    private bool HasRowFilter(FeatureQuery query)
    {
        var filter = new SqlBuilder();
        AppendFilter(filter, query);
        return filter.HasOuterFilter;
    }

    private readonly record struct TileBuildSpec
    {
        internal required MvtTileRequest Request { get; init; }
        internal required FeatureQuery EffectiveQuery { get; init; }
        internal required TileBounds Bounds { get; init; }
        internal required int TargetSrid { get; init; }
        internal required int TileExtent { get; init; }
        internal required double TileWidth { get; init; }
        internal required double BufferMapUnits { get; init; }
        internal required bool Geographic { get; init; }
    }

    private TileBuildSpec ResolveTileBuildSpec(MvtTileRequest request, FeatureQuery effectiveQuery)
    {
        var targetSrid = request.GridGeometry?.Srid
            ?? (effectiveQuery.OutputSrid == 4326 ? 4326 : 3857);
        var bounds = request.GridGeometry is null
            ? targetSrid == 4326
                ? TileMath.GetTileBoundsGeographic(request.X, request.Y, request.Z)
                : TileMath.GetTileBounds(request.X, request.Y, request.Z)
            : request.GridGeometry.GetTileBounds(request.X, request.Y, request.Z)
                ?? throw new ArgumentOutOfRangeException(
                    nameof(request),
                    $"Tile matrix level '{request.Z}' is not part of gridset '{request.GridGeometry.Id}'.");

        var tileExtent = request.TileOptions.TileExtent > 0 ? request.TileOptions.TileExtent : 4096;
        var tileWidth = bounds.XMax - bounds.XMin;
        var bufferMapUnits = request.TileOptions.TileBuffer > 0
            ? (request.TileOptions.TileBuffer / (double)tileExtent) * tileWidth
            : 0d;
        var geographic = request.GridGeometry?.IsGeographic ?? targetSrid == 4326;
        return new TileBuildSpec
        {
            Request = request,
            EffectiveQuery = effectiveQuery,
            Bounds = bounds,
            TargetSrid = targetSrid,
            TileExtent = tileExtent,
            TileWidth = tileWidth,
            BufferMapUnits = bufferMapUnits,
            Geographic = geographic
        };
    }

    private readonly record struct TileGeometryExpressions
    {
        internal required MvtTileBudgetStep Step { get; init; }
        internal required string TileEnvelope { get; init; }
        internal required string EnvelopeForFilter { get; init; }
        internal required string Geometry { get; init; }
        internal required string FilterGeometry { get; init; }
        internal bool WrapAntimeridian { get; init; }
        internal required string GeometryForTile { get; init; }
        internal required string OriginalGeometryForTile { get; init; }
    }

    private SqlBuilder BuildMvtTileSql(TileBuildSpec spec, MvtTileBudgetStep step)
    {
        var sql = new SqlBuilder();
        var expressions = BuildTileGeometryExpressions(sql, spec, step);
        AppendTileSelectSql(sql, spec, expressions);
        return sql;
    }

    private TileGeometryExpressions BuildTileGeometryExpressions(SqlBuilder sql, TileBuildSpec spec, MvtTileBudgetStep step)
    {
        var req = spec.Request;
        var tileEnvelope = BuildTileEnvelope(sql, spec.Bounds, spec.TargetSrid, req.X, req.Y, req.Z, req.GridGeometry is not null);
        var bufferedEnvelope = BuildBufferedTileEnvelope(sql, spec, tileEnvelope);
        var geometry = $"{_geometryColumn}::geometry";
        var selection = ResolveTileDatumSelection(spec);
        // AppendTileSpatialFilter rejects non-finite rows before projection. Guarding each
        // reference inside the transform would repeat the same check for every ordinate.
        var geometryForTile = TransformGeometryForTile(geometry, spec.TargetSrid, selection);
        var unsimplifiedTileGeometry = geometryForTile;
        geometryForTile = IsPointLayer
            ? geometryForTile
            : ApplyPassOneSimplification(sql, spec, geometryForTile);

        var originalGeometryForTile = geometryForTile;
        if (!step.IsFull && !step.HasPointThinning)
        {
            geometryForTile = MvtTileBudget.Generalize(
                geometryForTile,
                MvtTileBudget.Tolerance(req.Z, spec.TileWidth, spec.TileExtent, spec.Geographic, step, useWebMercatorZoomFloor: req.GridGeometry is null),
                value => sql.AddParameter(value));
        }

        var (filterGeometry, envelopeForFilter) = ResolveTileFilter(spec, (bufferedEnvelope, geometry, unsimplifiedTileGeometry), selection);
        return new TileGeometryExpressions
        {
            Step = step,
            TileEnvelope = tileEnvelope,
            EnvelopeForFilter = envelopeForFilter,
            Geometry = geometry,
            FilterGeometry = filterGeometry,
            WrapAntimeridian = _storageSrid != spec.TargetSrid && MvtTileFilterSql.WrapsAntimeridian(_storageSrid, spec.TargetSrid),
            GeometryForTile = geometryForTile,
            OriginalGeometryForTile = originalGeometryForTile
        };
    }

    private (string FilterGeometry, string FilterEnvelope) ResolveTileFilter(
        TileBuildSpec spec,
        (string BufferedEnvelope, string StorageGeometry, string TileGeometry) expressions,
        DatumTransformationSelection? selection)
    {
        if (_storageSrid == spec.TargetSrid)
        {
            return (expressions.StorageGeometry, expressions.BufferedEnvelope);
        }

        var context = new MvtTileFilterContext
        {
            LayerSrid = _storageSrid,
            TargetTileSrid = spec.TargetSrid,
            IsGeographicTile = spec.Geographic,
            Zoom = spec.Request.Z,
            IsCustomGrid = spec.Request.GridGeometry is not null
        };
        var transform = new MvtTileEnvelopeTransform
        {
            BufferedEnvelope = expressions.BufferedEnvelope,
            TileWidth = spec.TileWidth,
            LayerSrid = _storageSrid,
            TargetTileSrid = spec.TargetSrid,
            Selection = selection
        };
        return MvtTileFilterSql.ResolveTileFilter(context, transform, (expressions.StorageGeometry, expressions.TileGeometry));
    }

    private static string BuildBufferedTileEnvelope(SqlBuilder sql, TileBuildSpec spec, string tileEnvelope)
    {
        var bufferedEnvelope = $"ST_Expand({tileEnvelope}, {sql.AddParameter(spec.BufferMapUnits)})";
        if (spec.Geographic)
        {
            return $"ST_Intersection({bufferedEnvelope}, ST_MakeEnvelope(-180, -90, 180, 90, {spec.TargetSrid}))";
        }

        return spec.Request.GridGeometry is null
            ? $"ST_Intersection({bufferedEnvelope}, ST_TileEnvelope(0, 0, 0))"
            : bufferedEnvelope;
    }

    private DatumTransformationSelection? ResolveTileDatumSelection(TileBuildSpec spec)
    {
        var tileArea = DatumOutputSelection.AreaForTile(
            spec.Bounds.XMin, spec.Bounds.YMin, spec.Bounds.XMax, spec.Bounds.YMax, spec.TargetSrid);
        return spec.EffectiveQuery.OutputDatumTransformation
            ?? (_storageSrid == spec.TargetSrid
                ? null
                : DatumOutputSelection.Resolve(DatumCatalog.Shared, _storageSrid, spec.TargetSrid, tileArea));
    }

    private string TransformGeometryForTile(string geometry, int targetSrid, DatumTransformationSelection? selection)
    {
        if (_storageSrid == targetSrid)
        {
            return geometry;
        }

        return selection is null
            ? DatumTransformSql.CachedTransformExpression(geometry, _storageSrid, targetSrid)
            : DatumTransformSql.BuildTransformExpression(geometry, targetSrid, selection, _storageSrid);
    }

    private static string ApplyPassOneSimplification(SqlBuilder sql, TileBuildSpec spec, string geometryForTile)
    {
        var req = spec.Request;
        if (req.GridGeometry is not null)
        {
            return geometryForTile;
        }

        return MvtTileBudget.ApplySimplification(
            geometryForTile,
            MvtTileBudgetStep.Full,
            spec.Geographic,
            req.Z,
            spec.TileWidth,
            spec.TileExtent,
            req.TileOptions.SimplifyZoom,
            value => sql.AddParameter(value));
    }

    private readonly record struct TileSelectParameters(
        string ExtentParam,
        string BufferParam,
        int EffectiveLimit);

    private void AppendTileSelectSql(SqlBuilder sql, TileBuildSpec spec, TileGeometryExpressions geom)
    {
        var req = spec.Request;
        var selectParams = new TileSelectParameters(
            sql.AddParameter(spec.TileExtent),
            sql.AddParameter(req.TileOptions.TileBuffer),
            MvtTileBudget.EffectiveFeatureLimit(req.TileLimits.MaxFeaturesPerTile, geom.Step));
        var gridCells = geom.Step.PointGridCells is int cells && cells > 0
            ? MvtTileBudget.BuildPointGridCellExpressions(new("_tile_geom", spec.Bounds, cells), value => sql.AddParameter(value))
            : null;
        if (gridCells is { } grid)
        {
            AppendPointGridTileSql(sql, (spec, geom, selectParams), grid);
            return;
        }

        if (selectParams.EffectiveLimit > 0)
        {
            AppendBoundedTileSql(sql, spec, (geom, selectParams));
            return;
        }

        AppendUnboundedTileSql(sql, spec, (geom, selectParams));
    }

    private readonly record struct TileObjectIdProjection(
        string? OuterExpression,
        string? SourceColumn,
        bool FromAttributesColumn)
    {
        public bool IsIncluded => OuterExpression is not null;
    }

    private TileObjectIdProjection ResolveTileObjectId(SqlBuilder sql, FeatureQuery query)
    {
        if (IsTileObjectIdHidden(query))
        {
            return default;
        }

        if (_injectObjectId)
        {
            return new TileObjectIdProjection($"{_primaryKeyColumn}::bigint", null, false);
        }

        var objectIdField = FindExactObjectIdField();
        if (objectIdField is null)
        {
            return new TileObjectIdProjection($"{_primaryKeyColumn}::bigint", null, false);
        }

        if (!string.IsNullOrWhiteSpace(_mapping.AttributesColumn))
        {
            var attrsCol = ValidateAndQuoteIdentifier(_mapping.AttributesColumn);
            var keyParam = $"{sql.AddParameter(objectIdField.Name)}::text";
            var expr = IsIntegerField(objectIdField)
                ? $"({attrsCol} ->> {keyParam})::bigint"
                : $"{attrsCol} ->> {keyParam}";
            return new TileObjectIdProjection(expr, attrsCol, true);
        }

        var sourceCol = QuoteSourceColumn(objectIdField);
        var outerExpr = IsIntegerField(objectIdField) ? $"{sourceCol}::bigint" : sourceCol;
        return new TileObjectIdProjection(outerExpr, sourceCol, false);
    }

    private MetadataV2Field? FindExactObjectIdField()
        => _resource.SchemaFields.FirstOrDefault(field =>
            field.Name.Equals(FieldNames.ObjectId, StringComparison.Ordinal));

    private bool IsTileObjectIdHidden(FeatureQuery query)
    {
        if (_resource.IsHiddenSchemaField(FieldNames.ObjectId))
        {
            return true;
        }

        if (query.EnforcedMaskedFields is { IsDefaultOrEmpty: false } masked &&
            masked.Any(name => name.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var exact = FindExactObjectIdField();
        return exact is not null && exact.Hidden;
    }

    private static bool IsIntegerField(MetadataV2Field field)
        => field.Type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger;

    private void AppendPointGridTileSql(
        SqlBuilder sql,
        (TileBuildSpec Spec, TileGeometryExpressions Geom, TileSelectParameters Select) tile,
        (string CellX, string CellY) grid)
    {
        if (tile.Geom.FilterGeometry == tile.Geom.Geometry && !_resource.HasGeodesicGeometry())
        {
            AppendPointSampleTileSql(sql, tile);
            return;
        }

        var objectId = ResolveTileObjectId(sql, tile.Spec.EffectiveQuery);
        var outerObjectId = objectId.IsIncluded ? "\n                    _mvt.objectid," : string.Empty;
        var innerObjectId = objectId.IsIncluded ? $"\n                        {objectId.OuterExpression} AS objectid," : string.Empty;
        var limitClause = tile.Select.EffectiveLimit > 0
            ? $" ORDER BY {MvtTileBudget.ThinningOrder(_primaryKeyColumn)} LIMIT {sql.AddParameter(tile.Select.EffectiveLimit)}"
            : string.Empty;
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT ST_AsMVT(tile, 'layer', {tile.Select.ExtentParam}, 'geom')
            FROM (
                SELECT DISTINCT ON ({grid.CellX}, {grid.CellY}){outerObjectId}
                    ST_AsMVTGeom(_mvt._tile_geom, {tile.Geom.TileEnvelope}, {tile.Select.ExtentParam}, {tile.Select.BufferParam}) AS geom
                FROM (
                    SELECT
                        {_primaryKeyColumn}::bigint AS _honua_row_key,{innerObjectId}
                        {tile.Geom.GeometryForTile} AS _tile_geom
                    FROM (
                        SELECT {BuildTileGeometrySourceProjection(objectId)}
                        FROM {BuildFeatureSource(tile.Spec.EffectiveQuery, sql)}
            """);
        AppendTileSpatialFilter(sql, tile.Spec, tile.Geom);
        sql.Append(CultureInfo.InvariantCulture, $"{limitClause}\n                    ) AS _honua_tile_src\n                ) AS _mvt\n                WHERE _mvt._tile_geom IS NOT NULL\n                ORDER BY {grid.CellX}, {grid.CellY}, hashint8(_mvt._honua_row_key), _mvt._honua_row_key\n            ) AS tile");
    }

    // The filter runs on the stored geometry, so its GiST index answers one nearest-point probe per cell.
    private void AppendPointSampleTileSql(
        SqlBuilder sql,
        (TileBuildSpec Spec, TileGeometryExpressions Geom, TileSelectParameters Select) tile)
    {
        var objectId = ResolveTileObjectId(sql, tile.Spec.EffectiveQuery);
        var outerObjectId = objectId.IsIncluded ? "\n                    _pick.objectid," : string.Empty;
        var innerObjectId = objectId.IsIncluded ? $"\n                        {objectId.OuterExpression} AS objectid," : string.Empty;
        var cells = MvtTileBudget.PointSampleCells(tile.Geom.EnvelopeForFilter, tile.Geom.Step.PointGridCells!.Value, tile.Select.EffectiveLimit);
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT ST_AsMVT(tile, 'layer', {tile.Select.ExtentParam}, 'geom')
            FROM (
                SELECT DISTINCT ON (_pick._honua_row_key){outerObjectId}
                    ST_AsMVTGeom(_pick._tile_geom, {tile.Geom.TileEnvelope}, {tile.Select.ExtentParam}, {tile.Select.BufferParam}) AS geom
                FROM {cells}
                CROSS JOIN LATERAL (
                    SELECT
                        {_primaryKeyColumn}::bigint AS _honua_row_key,{innerObjectId}
                        {tile.Geom.GeometryForTile} AS _tile_geom
                    FROM {BuildFeatureSource(tile.Spec.EffectiveQuery, sql)}
            """);
        AppendTileSpatialFilter(sql, tile.Spec, tile.Geom);
        sql.Append(CultureInfo.InvariantCulture, MvtTileBudget.PointSampleCellPick(tile.Geom.Geometry));
        sql.Append(CultureInfo.InvariantCulture, """

                ) AS _pick
                WHERE _pick._tile_geom IS NOT NULL
                ORDER BY _pick._honua_row_key
            ) AS tile
            """);
    }

    // A feature holds each key once: objectid is the published field of that exact name when the table has one
    // apart from its key, and the key otherwise. When objectid is hidden or masked it is omitted.
    private string? BuildTileAttributeColumns(SqlBuilder sql, (FeatureQuery Query, MvtTileBudgetStep Step, TileObjectIdProjection ObjectId) ctx)
    {
        var (query, step, objectId) = ctx;
        var keyColumn = objectId.IsIncluded ? $"{objectId.OuterExpression} AS objectid" : null;
        if (step.OmitAttributes || query.ExcludeAttributes)
        {
            return keyColumn;
        }

        var selected = GetStatementAttributeFields(sql, query)
            .Where(field => !_resource.IsHiddenSchemaField(field.Name))
            .ToArray();
        var others = selected.Where(field => !field.Name.Equals(FieldNames.ObjectId, StringComparison.Ordinal)).ToArray();
        var publishesObjectId = !_injectObjectId && others.Length < selected.Length;
        var fields = publishesObjectId ? selected : others;
        if (fields.Length == 0)
        {
            return keyColumn;
        }

        var attributes = BuildAttributesJsonbExpression(
            fields, useMapping: true, sql.AddParameter,
            query.Distinct || !string.IsNullOrWhiteSpace(_mapping.AttributesColumn) ? _primaryKeyColumn : null);
        if (publishesObjectId || keyColumn is null)
        {
            return $"{attributes} AS attributes";
        }

        return $"{keyColumn},\n                        {attributes} AS attributes";
    }

    private void AppendBoundedTileSql(
        SqlBuilder sql,
        TileBuildSpec spec,
        (TileGeometryExpressions Geom, TileSelectParameters Select) tile)
    {
        var objectId = ResolveTileObjectId(sql, spec.EffectiveQuery);
        var attributeColumns = BuildTileAttributeColumns(sql, (spec.EffectiveQuery, tile.Geom.Step, objectId));
        var attributeSelect = attributeColumns is null ? string.Empty : $"{attributeColumns},\n                    ";
        var geomSql = MvtTileBudget.EncodeGeometry(
            tile.Geom.GeometryForTile, tile.Geom.OriginalGeometryForTile,
            new(tile.Geom.TileEnvelope, tile.Select.ExtentParam, tile.Select.BufferParam));
        var rawColumns = tile.Geom.Step.OmitAttributes
            ? BuildTileGeometrySourceProjection(objectId)
            : BuildTileFullSourceProjection(sql, spec.EffectiveQuery);
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT ST_AsMVT(tile, 'layer', {tile.Select.ExtentParam}, 'geom')
            FROM (
                SELECT
                    {attributeSelect}{geomSql} AS geom
                FROM (
                    SELECT {rawColumns}
                    FROM {BuildFeatureSource(spec.EffectiveQuery, sql)}
            """);
        AppendTileSpatialFilter(sql, spec, tile.Geom);
        sql.Append(CultureInfo.InvariantCulture,
            $" ORDER BY {MvtTileBudget.ThinningOrder(_primaryKeyColumn)} LIMIT {sql.AddParameter(tile.Select.EffectiveLimit)}");
        sql.Append(CultureInfo.InvariantCulture, " ) AS _honua_tile_src ) AS tile");
    }

    private void AppendUnboundedTileSql(
        SqlBuilder sql,
        TileBuildSpec spec,
        (TileGeometryExpressions Geom, TileSelectParameters Select) tile)
    {
        var objectId = ResolveTileObjectId(sql, spec.EffectiveQuery);
        var attributeColumns = BuildTileAttributeColumns(sql, (spec.EffectiveQuery, tile.Geom.Step, objectId));
        var attributeSelect = attributeColumns is null ? string.Empty : $"{attributeColumns},\n                    ";
        var geomSql = MvtTileBudget.EncodeGeometry(
            tile.Geom.GeometryForTile, tile.Geom.OriginalGeometryForTile,
            new(tile.Geom.TileEnvelope, tile.Select.ExtentParam, tile.Select.BufferParam));
        sql.Append(CultureInfo.InvariantCulture, $"""
            SELECT ST_AsMVT(tile, 'layer', {tile.Select.ExtentParam}, 'geom')
            FROM (
                SELECT
                    {attributeSelect}{geomSql} AS geom
                FROM {BuildFeatureSource(spec.EffectiveQuery, sql)}
            """);
        AppendTileSpatialFilter(sql, spec, tile.Geom);
        sql.Append(CultureInfo.InvariantCulture, " ) AS tile");
    }

    private void AppendTileSpatialFilter(
        SqlBuilder sql,
        TileBuildSpec spec,
        TileGeometryExpressions geom)
    {
        var filterEnvelopeSql = $"(SELECT {geom.EnvelopeForFilter})";
        var intersects = geom.WrapAntimeridian
            ? MvtTileFilterSql.BuildWrappedTileIntersectsClause(geom.FilterGeometry, filterEnvelopeSql)
            : MvtTileFilterSql.BuildTileIntersectsClause(geom.FilterGeometry, filterEnvelopeSql);
        var finite = FiniteGeometrySql.IsFinite(geom.Geometry);
        // Keep the native GiST predicate visible. When filtering in the tile CRS, CASE
        // prevents PostgreSQL from evaluating either transform on a non-finite row.
        var predicate = geom.FilterGeometry == geom.Geometry
            ? $"{intersects} AND {finite}"
            : $"CASE WHEN {finite} THEN {intersects} ELSE FALSE END";
        AppendFilter(sql, spec.EffectiveQuery);
        sql.Append(CultureInfo.InvariantCulture, $" {BuildWhereJoiner(sql)} {predicate}");
    }

    private string BuildTileGeometrySourceProjection(TileObjectIdProjection objectId)
    {
        var columns = new List<string> { _primaryKeyColumn };
        if (_geometryColumn is not null && !string.Equals(_geometryColumn, _primaryKeyColumn, StringComparison.Ordinal))
        {
            columns.Add(_geometryColumn);
        }

        if (objectId.SourceColumn is { } objectIdSource && !columns.Contains(objectIdSource, StringComparer.Ordinal))
        {
            columns.Add(objectIdSource);
        }

        return string.Join(", ", columns);
    }

    private string BuildTileFullSourceProjection(SqlBuilder sql, FeatureQuery query)
    {
        var columns = new List<string> { _primaryKeyColumn };
        var names = new HashSet<string>(columns, StringComparer.Ordinal);
        void AddColumn(string column)
        {
            if (names.Add(column))
            {
                columns.Add(column);
            }
        }

        if (_geometryColumn is not null)
        {
            AddColumn(_geometryColumn);
        }

        if (!query.ExcludeAttributes)
        {
            var fields = GetStatementAttributeFields(sql, query)
                .Where(field => !_resource.IsHiddenSchemaField(field.Name))
                .ToArray();
            if (string.IsNullOrWhiteSpace(_mapping.AttributesColumn))
            {
                foreach (var field in fields)
                {
                    AddColumn(QuoteSourceColumn(field));
                }
            }
            else if (fields.Any(field => !field.Name.Equals(_primaryIdFieldName, StringComparison.OrdinalIgnoreCase)))
            {
                AddColumn(ValidateAndQuoteIdentifier(_mapping.AttributesColumn));
            }
        }

        return string.Join(", ", columns);
    }

    private async Task<PooledTileData?> ExecuteTilePooledAsync(SqlBuilder sql, long maxTileSize, CancellationToken token)
    {
        await using var connection = await OpenConnectionAsync(token).ConfigureAwait(false);
        var readRequest = CreateCachedPlanReadRequest(connection, sql, "storage_mapped_mvt_tile");
        return await PostgresMvtReader.ReadPooledWithPlanHealAsync(
            readRequest,
            new MvtTileHealReadOptions(_planHealContext, maxTileSize),
            token).ConfigureAwait(false);
    }

    public Task<byte[]?> GetH3MvtTileAsync(
        int layerId,
        int x,
        int y,
        int z,
        int resolution,
        FeatureQuery? query,
        TileOptions tileOptions,
        TileLimits tileLimits,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            "H3 vector tiles are not supported for source-backed PostGIS layers yet.");

    private static string BuildTileEnvelope(
        SqlBuilder sql,
        TileBounds bounds,
        int targetSrid,
        int x,
        int y,
        int z,
        bool isCustomGrid)
    {
        if (!isCustomGrid && targetSrid != 4326)
        {
            var zParameter = sql.AddParameter(z);
            var xParameter = sql.AddParameter(x);
            var yParameter = sql.AddParameter(y);
            return $"ST_TileEnvelope({zParameter}, {xParameter}, {yParameter})";
        }

        var minX = sql.AddParameter(bounds.XMin);
        var minY = sql.AddParameter(bounds.YMin);
        var maxX = sql.AddParameter(bounds.XMax);
        var maxY = sql.AddParameter(bounds.YMax);
        return $"ST_MakeEnvelope({minX}, {minY}, {maxX}, {maxY}, {targetSrid})";
    }
}
