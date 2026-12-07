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
    private readonly record struct MvtTileSqlSpec
    {
        internal required string TileEnvelope { get; init; }
        internal required string ExtentParam { get; init; }
        internal required string BufferParam { get; init; }
        internal required string GeometryForTile { get; init; }
        internal required string OriginalGeometryForTile { get; init; }
        internal required string FilterGeometryOperand { get; init; }
        internal required string TileEnvelopeForFilter { get; init; }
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

        state.Sql.Append(CultureInfo.InvariantCulture, $@"
                    AND {spec.FilterGeometryOperand} && {filterEnvelopeSql}
                    AND ST_Intersects({spec.FilterGeometryOperand}, {filterEnvelopeSql})");
    }
}
