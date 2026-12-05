// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    // On capped sources the key fixes both feature selection and MVT aggregate order.
    // Materialize only when the attribute-free tile already exceeded the budget.
    private SqlBuilder BuildMvtGeometryRetriesSql(TileBuildSpec spec, MvtTileBudgetStep first)
    {
        var sql = new SqlBuilder();
        var geometry = BuildTileGeometryExpressions(sql, spec, MvtTileBudgetStep.Full);
        var encoding = new MvtGeometryEncoding(geometry.TileEnvelope, sql.AddParameter(spec.TileExtent),
            sql.AddParameter(spec.Request.TileOptions.TileBuffer));

        sql.Append(CultureInfo.InvariantCulture, $"""
            WITH projected AS MATERIALIZED (
                SELECT {_primaryKeyColumn} AS source_key, {geometry.OriginalGeometryForTile} AS target_geom
                FROM {BuildFeatureSource(spec.EffectiveQuery, sql)}
            """);
        AppendTileFilterAndLimit(sql, spec, geometry);
        sql.Append(CultureInfo.InvariantCulture, $"""
            ), ready AS MATERIALIZED (
                SELECT source_key, target_geom, {encoding.Clip("target_geom")} AS original_clip FROM projected
            )
            """);

        var passes = new List<string>();
        for (MvtTileBudgetStep? step = first; step is { } current; step = current.Next())
        {
            passes.Add(AppendGeometryRetry(sql, spec, (current, encoding)));
        }

        AppendFirstFittingTile(sql, passes, spec.Request.TileLimits.MaxTileSize);
        return sql;
    }

    private static string AppendGeometryRetry(SqlBuilder sql, TileBuildSpec spec,
        (MvtTileBudgetStep Step, MvtGeometryEncoding Encoding) retry)
    {
        var (step, encoding) = retry;
        var tolerance = MvtTileBudget.Tolerance(spec.Request.Z, spec.TileWidth, spec.TileExtent,
            spec.Geographic, step, useWebMercatorZoomFloor: spec.Request.GridGeometry is null);
        var simplified = MvtTileBudget.Generalize("target_geom", tolerance, value => sql.AddParameter(value));
        var visible = MvtTileBudget.PreserveVisibility(encoding.Clip(simplified), "original_clip");
        var name = "pass_" + step.Index.ToString(CultureInfo.InvariantCulture);
        sql.Append(CultureInfo.InvariantCulture, $"""
            , {name}(tile_bytes) AS MATERIALIZED (
                SELECT ST_AsMVT(tile, 'layer', {encoding.Extent}, 'geom')
                FROM (SELECT source_key::bigint AS objectid, {visible} AS geom FROM ready ORDER BY source_key) tile
            )
            """);
        return $"(SELECT tile_bytes FROM {name})";
    }

    private static void AppendFirstFittingTile(SqlBuilder sql, List<string> passes, long limit)
    {
        var budget = sql.AddParameter(limit);
        sql.Append(CultureInfo.InvariantCulture, " SELECT CASE");
        foreach (var pass in passes)
        {
            sql.Append(CultureInfo.InvariantCulture, $" WHEN octet_length({pass}) BETWEEN 1 AND {budget} THEN {pass}");
        }

        // Report the last oversized payload, matching the serial fitter even if a later pass was empty.
        passes.Reverse();
        sql.Append(CultureInfo.InvariantCulture,
            $" ELSE COALESCE({string.Join(", ", passes.Select(pass => $"NULLIF({pass}, ''::bytea)"))}) END");
    }
}
