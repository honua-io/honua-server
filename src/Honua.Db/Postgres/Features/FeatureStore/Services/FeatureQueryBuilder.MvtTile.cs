// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Tiles;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    // The tile carries the row's objectid as its own column, and a feature holds each key once. Removing a key
    // copies the attributes even when the key is absent, so rows without it are passed on as they are.
    private const string TileAttributes =
        $"CASE WHEN {DatabaseSchema.AttributesColumn} ? '{DatabaseSchema.ObjectIdColumn}' " +
        $"THEN {DatabaseSchema.AttributesColumn} - '{DatabaseSchema.ObjectIdColumn}'::text ELSE {DatabaseSchema.AttributesColumn} END";

    private readonly record struct MvtTileSqlSpec
    {
        internal required string TileEnvelope { get; init; }
        internal required string ExtentParam { get; init; }
        internal required string BufferParam { get; init; }
        internal required string GeometryForTile { get; init; }
        internal required string OriginalGeometryForTile { get; init; }
        internal required string FilterGeometryOperand { get; init; }
        // The stored geometry column, when its GiST index can answer nearest-point probes.
        internal string? IndexedGeometry { get; init; }
        internal required string TileEnvelopeForFilter { get; init; }
        internal bool WrapAntimeridian { get; init; }
        internal required string? AttributesSelect { get; init; }
        internal required TileBounds TileBounds { get; init; }
        internal required FeatureQuery? Query { get; init; }
        internal required CoreGeometryStorageType GeometryStorageType { get; init; }
        internal required int EffectiveLimit { get; init; }
        internal required MvtTileBudgetStep BudgetStep { get; init; }
    }

    private sealed class MvtTileSqlAccumulator(StringBuilder sql, List<object> parameters, int paramIndex)
    {
        public StringBuilder Sql { get; } = sql;
        public List<object> Parameters { get; } = parameters;
        public int ParamIndex { get; set; } = paramIndex;

        public string AddParameter(object value)
        {
            var token = $"${ParamIndex++}";
            Parameters.Add(value);
            return token;
        }
    }

    private void AppendMvtTileSql(MvtTileSqlAccumulator state, MvtTileSqlSpec spec)
    {
        if (spec.BudgetStep == MvtTileBudgetStep.DensityProbe)
        {
            AppendPointDensitySql(state, spec);
            return;
        }

        if (spec.BudgetStep.PointGridCells is int sampleCells && sampleCells > 0
            && spec.FilterGeometryOperand == spec.IndexedGeometry)
        {
            AppendPointSampleMvtSql(state, spec, sampleCells);
            return;
        }

        var pointGrid = spec.BudgetStep.PointGridCells is int cells && cells > 0
            ? MvtTileBudget.BuildPointGridCellExpressions(
                new("_tile_geom", spec.TileBounds, cells),
                value => state.AddParameter(value))
            : null;
        if (pointGrid is { } grid)
        {
            AppendPointGridMvtSql(state, spec, grid);
            return;
        }

        if (spec.EffectiveLimit > 0)
        {
            AppendBoundedMvtSql(state, spec);
            return;
        }

        AppendUnboundedMvtSql(state, spec);
    }

    private void AppendPointGridMvtSql(
        MvtTileSqlAccumulator state,
        MvtTileSqlSpec spec,
        (string CellX, string CellY) grid)
    {
        var filterEnvelopeSql = $"(SELECT {spec.TileEnvelopeForFilter})";
        state.Sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', {spec.ExtentParam}, 'geom') AS mvt
            FROM (
                SELECT DISTINCT ON ({grid.CellX}, {grid.CellY})
                    _mvt.{DatabaseSchema.ObjectIdColumn},
                    ST_AsMVTGeom(_mvt._tile_geom, {spec.TileEnvelope}, {spec.ExtentParam}, {spec.BufferParam}) AS geom
                FROM (
                    SELECT
                        f.{DatabaseSchema.ObjectIdColumn},
                        {spec.GeometryForTile} AS _tile_geom
                    FROM (
                        SELECT f.{DatabaseSchema.ObjectIdColumn}, f.geometry
                        FROM {_tableName} f
                        WHERE {DatabaseSchema.LayerIdColumn} = $1");
        AppendMvtFilters(state, spec, filterEnvelopeSql);
        if (spec.EffectiveLimit > 0)
        {
            var limitParam = state.AddParameter(spec.EffectiveLimit);
            state.Sql.Append(CultureInfo.InvariantCulture,
                $" ORDER BY {MvtTileBudget.ThinningOrder(DatabaseSchema.ObjectIdColumn)} LIMIT {limitParam}");
        }

        state.Sql.Append(CultureInfo.InvariantCulture, $@"
                    ) f
                ) AS _mvt
                WHERE _mvt._tile_geom IS NOT NULL
                ORDER BY {grid.CellX}, {grid.CellY}, hashint8((_mvt.{DatabaseSchema.ObjectIdColumn})::bigint), _mvt.{DatabaseSchema.ObjectIdColumn}
            ) AS tile");
    }

    private void AppendPointDensitySql(MvtTileSqlAccumulator state, MvtTileSqlSpec spec)
    {
        state.Sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT count(*) FROM (
                SELECT 1
                FROM {_tableName} f
                WHERE {DatabaseSchema.LayerIdColumn} = $1");
        AppendMvtFilters(state, spec, $"(SELECT {spec.TileEnvelopeForFilter})");
        var limitParam = state.AddParameter(MvtTileBudgetStep.DensePointThreshold + 1);
        state.Sql.Append(CultureInfo.InvariantCulture, $@"
                LIMIT {limitParam}
            ) AS _probe");
    }

    // The filter runs on the stored geometry, so its GiST index answers one nearest-point probe per cell.
    private void AppendPointSampleMvtSql(MvtTileSqlAccumulator state, MvtTileSqlSpec spec, int gridCells)
    {
        var cells = MvtTileBudget.PointSampleCells(spec.TileEnvelopeForFilter, gridCells, spec.EffectiveLimit);
        state.Sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', {spec.ExtentParam}, 'geom') AS mvt
            FROM (
                SELECT DISTINCT ON (_pick.{DatabaseSchema.ObjectIdColumn})
                    _pick.{DatabaseSchema.ObjectIdColumn},
                    ST_AsMVTGeom(_pick._tile_geom, {spec.TileEnvelope}, {spec.ExtentParam}, {spec.BufferParam}) AS geom
                FROM {cells}
                CROSS JOIN LATERAL (
                    SELECT
                        f.{DatabaseSchema.ObjectIdColumn},
                        {spec.GeometryForTile} AS _tile_geom
                    FROM {_tableName} f
                    WHERE {DatabaseSchema.LayerIdColumn} = $1");
        AppendMvtFilters(state, spec, $"(SELECT {spec.TileEnvelopeForFilter})");
        state.Sql.Append(MvtTileBudget.PointSampleCellPick(spec.FilterGeometryOperand));
        state.Sql.Append(CultureInfo.InvariantCulture, $@"
                ) AS _pick
                WHERE _pick._tile_geom IS NOT NULL
                ORDER BY _pick.{DatabaseSchema.ObjectIdColumn}
            ) AS tile");
    }

    private void AppendBoundedMvtSql(MvtTileSqlAccumulator state, MvtTileSqlSpec spec)
    {
        var filterEnvelopeSql = $"(SELECT {spec.TileEnvelopeForFilter})";
        var rawCols = spec.AttributesSelect is null
            ? $"f.{DatabaseSchema.ObjectIdColumn}, f.geometry"
            : $"f.{DatabaseSchema.ObjectIdColumn}, f.geometry, f.{DatabaseSchema.AttributesColumn}";
        var attrProjection = spec.AttributesSelect is null ? string.Empty : $",\n                    {spec.AttributesSelect}";
        var encodedGeom = MvtTileBudget.EncodeGeometry(
            spec.GeometryForTile, spec.OriginalGeometryForTile, new(spec.TileEnvelope, spec.ExtentParam, spec.BufferParam));
        state.Sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', {spec.ExtentParam}, 'geom') AS mvt
            FROM (
                SELECT
                    f.{DatabaseSchema.ObjectIdColumn}{attrProjection},
                    {encodedGeom} AS geom
                FROM (
                    SELECT {rawCols}
                    FROM {_tableName} f
                    WHERE {DatabaseSchema.LayerIdColumn} = $1");
        AppendMvtFilters(state, spec, filterEnvelopeSql);
        var limitParam = state.AddParameter(spec.EffectiveLimit);
        state.Sql.Append(CultureInfo.InvariantCulture, $@"
                    ORDER BY {MvtTileBudget.ThinningOrder(DatabaseSchema.ObjectIdColumn)} LIMIT {limitParam}
                ) f
            ) AS tile");
    }

    private void AppendUnboundedMvtSql(MvtTileSqlAccumulator state, MvtTileSqlSpec spec)
    {
        var encodedGeom = MvtTileBudget.EncodeGeometry(
            spec.GeometryForTile, spec.OriginalGeometryForTile, new(spec.TileEnvelope, spec.ExtentParam, spec.BufferParam));
        var attrLine = spec.AttributesSelect is null ? string.Empty : $",\n                    {spec.AttributesSelect}";
        state.Sql.Append(CultureInfo.InvariantCulture, $@"
            SELECT ST_AsMVT(tile, 'layer', {spec.ExtentParam}, 'geom') AS mvt
            FROM (
                SELECT
                    {DatabaseSchema.ObjectIdColumn}{attrLine},
                    {encodedGeom} AS geom
                FROM {_tableName} f
                WHERE {DatabaseSchema.LayerIdColumn} = $1");
        AppendMvtFilters(state, spec, spec.TileEnvelopeForFilter);
        state.Sql.Append(@"
                ) AS tile");
    }

    private void AppendMvtFilters(MvtTileSqlAccumulator state, MvtTileSqlSpec spec, string filterEnvelopeSql)
    {
        if (spec.Query is { } activeQuery)
        {
            var paramIndex = state.ParamIndex;
            AppendWhereClause(state.Sql, activeQuery, ref paramIndex, state.Parameters);
            AppendTemporalFilter(state.Sql, activeQuery, ref paramIndex, state.Parameters);
            AppendSpatialFilter(state.Sql, activeQuery, spec.GeometryStorageType, ref paramIndex, state.Parameters);
            state.ParamIndex = paramIndex;
        }

        var intersects = spec.WrapAntimeridian
            ? MvtTileFilterSql.BuildWrappedTileIntersectsClause(spec.FilterGeometryOperand, filterEnvelopeSql)
            : MvtTileFilterSql.BuildTileIntersectsClause(spec.FilterGeometryOperand, filterEnvelopeSql);
        state.Sql.Append(CultureInfo.InvariantCulture, $"\n                    AND {intersects}");
    }
}
