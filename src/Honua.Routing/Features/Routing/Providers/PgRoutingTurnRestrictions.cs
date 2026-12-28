// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Routing.Features.Routing.Providers;

internal enum TurnRestrictionDirection
{
    Forward,
    Reversed,
}

internal readonly record struct TurnRestrictionContext(
    NetworkDataset Dataset,
    RoutingCostUnit CostUnit,
    TurnRestrictionDirection Direction = TurnRestrictionDirection.Forward);

internal static class PgRoutingTurnRestrictions
{
    public static Task<string?> TryBuildRestrictionsSqlAsync(
        IDatabaseSession session,
        NetworkDataset dataset,
        CancellationToken cancellationToken)
        => TryBuildRestrictionsSqlAsync(
            session,
            new TurnRestrictionContext(dataset, RoutingCostUnit.Minutes),
            cancellationToken);

    public static async Task<string?> TryBuildRestrictionsSqlAsync(
        IDatabaseSession session,
        TurnRestrictionContext context,
        CancellationToken cancellationToken)
    {
        if (!NetworkTopologyShadowTopologyBuilder.IsShadowTable(context.Dataset.EdgeTable))
        {
            return null;
        }

        var hasRestrictions = await session.QuerySingleOrDefaultAsync(
                """
                SELECT to_regclass('honua.network_topology_restriction_edits') IS NOT NULL
                   AND to_regclass('honua.network_topology_generations') IS NOT NULL
                   AND EXISTS (
                       SELECT 1
                       FROM honua.network_topology_generations g
                       JOIN honua.network_topology_restriction_edits r
                         ON r.dataset_id = g.dataset_id AND r.generation = g.generation
                       WHERE g.dataset_id = @dataset_id AND g.state = 'active'
                   );
                """,
                static row => !row.IsNull(0) && row.GetFieldValue<bool>(0),
                new Dictionary<string, object?> { ["dataset_id"] = context.Dataset.Id },
                cancellationToken)
            .ConfigureAwait(false);
        if (!hasRestrictions)
        {
            return null;
        }

        return BuildRestrictionsQuery(context);
    }

    internal static string BuildRestrictionsQuery(TurnRestrictionContext context)
    {
        var escapedDatasetId = context.Dataset.Id.Replace("'", "''", StringComparison.Ordinal);
        return $"""
            {BuildDirectRestrictionsSql(context, escapedDatasetId)}
            UNION ALL
            {BuildRequiredRestrictionsSql(context, escapedDatasetId)}
            """;
    }

    private static string BuildDirectRestrictionsSql(TurnRestrictionContext context, string escapedDatasetId)
    {
        var dataset = context.Dataset;
        var penaltyCost = PenaltyCostSql(context.CostUnit);
        var directPath = context.Direction == TurnRestrictionDirection.Reversed
            ? "ARRAY[te.gid, fe.gid]::bigint[]"
            : "ARRAY[fe.gid, te.gid]::bigint[]";
        return $"""
            SELECT {directPath} AS path,
                   CASE WHEN r.kind = 'prohibited' THEN 'Infinity'::double precision ELSE {penaltyCost} END AS cost
            FROM honua.network_topology_restriction_edits r
            JOIN honua.network_topology_generations g
              ON g.dataset_id = r.dataset_id AND g.generation = r.generation AND g.state = 'active'
            JOIN {dataset.VertexTable} vv ON vv.vertex_ref = r.via_vertex_id
            JOIN {dataset.EdgeTable} fe ON fe.edge_ref = r.from_edge_id
                                       AND (fe.source = vv.id OR fe.target = vv.id)
            JOIN {dataset.EdgeTable} te ON te.edge_ref = r.to_edge_id
                                       AND (te.source = vv.id OR te.target = vv.id)
            WHERE r.dataset_id = '{escapedDatasetId}' AND r.kind IN ('prohibited', 'penalty')
            """;
    }

    private static string BuildRequiredRestrictionsSql(TurnRestrictionContext context, string escapedDatasetId)
    {
        var dataset = context.Dataset;
        var forbiddenPath = context.Direction == TurnRestrictionDirection.Reversed
            ? "ARRAY[other.gid, fe.gid]::bigint[]"
            : "ARRAY[fe.gid, other.gid]::bigint[]";
        return $"""
            SELECT {forbiddenPath} AS path,
                   'Infinity'::double precision AS cost
            FROM (
                SELECT r.dataset_id, r.generation, r.from_edge_id, r.via_vertex_id
                FROM honua.network_topology_restriction_edits r
                JOIN honua.network_topology_generations g
                  ON g.dataset_id = r.dataset_id AND g.generation = r.generation AND g.state = 'active'
                WHERE r.dataset_id = '{escapedDatasetId}' AND r.kind = 'required'
                GROUP BY r.dataset_id, r.generation, r.from_edge_id, r.via_vertex_id
            ) req
            JOIN {dataset.VertexTable} vv ON vv.vertex_ref = req.via_vertex_id
            JOIN {dataset.EdgeTable} fe ON fe.edge_ref = req.from_edge_id
                                       AND (fe.source = vv.id OR fe.target = vv.id)
            JOIN {dataset.EdgeTable} other ON (other.source = vv.id OR other.target = vv.id)
            WHERE NOT EXISTS (
                SELECT 1
                FROM honua.network_topology_restriction_edits allowed
                WHERE allowed.dataset_id = req.dataset_id
                  AND allowed.generation = req.generation
                  AND allowed.kind = 'required'
                  AND allowed.from_edge_id = req.from_edge_id
                  AND allowed.via_vertex_id = req.via_vertex_id
                  AND allowed.to_edge_id = other.edge_ref
            )
            """;
    }

    private static string PenaltyCostSql(RoutingCostUnit costUnit) => costUnit switch
    {
        RoutingCostUnit.Seconds =>
            $"(r.penalty::double precision * {RoutingCostUnitConverter.MinutesToCost(1.0, costUnit).ToString("R", CultureInfo.InvariantCulture)})",
        RoutingCostUnit.Hours =>
            $"(r.penalty::double precision / {RoutingCostUnitConverter.CostToMinutes(1.0, costUnit).ToString("R", CultureInfo.InvariantCulture)})",
        _ => "r.penalty::double precision",
    };

    public static string BuildLegSql(string edgesSql, string? restrictionsSql)
    {
        var escapedEdgesSql = edgesSql.Replace("'", "''", StringComparison.Ordinal);
        return restrictionsSql is null
            ? $"""
                SELECT node, edge, cost
                FROM pgr_dijkstra(
                    '{escapedEdgesSql}',
                    @source, @target, directed => true)
                WHERE edge <> -1
                ORDER BY seq;
                """
            : $"""
                SELECT node, edge, cost
                FROM pgr_trsp(
                    '{escapedEdgesSql}',
                    '{restrictionsSql.Replace("'", "''", StringComparison.Ordinal)}',
                    @source, @target, directed => true)
                WHERE edge <> -1
                ORDER BY seq;
                """;
    }

    internal static string BuildOneToManyCostSql(string? restrictionsSql)
        => restrictionsSql is null
            ? """
              SELECT end_vid, agg_cost
              FROM pgr_dijkstraCost(
                  @edges_sql,
                  @source, @targets, directed => true);
              """
            : """
              SELECT end_vid, agg_cost
              FROM pgr_trsp(
                  @edges_sql,
                  @restrictions_sql,
                  @source, @targets, directed => true)
              WHERE edge = -1;
              """;

    internal static string BuildOneToManyCostAndLengthSql(string edgeTable, string? restrictionsSql)
    {
        var pathSource = restrictionsSql is null
            ? "pgr_dijkstra(@edges_sql, @source, @targets, directed => true)"
            : "pgr_trsp(@edges_sql, @restrictions_sql, @source, @targets, directed => true)";
        return $"""
            SELECT
                path.end_vid,
                MAX(CASE WHEN path.edge = -1 THEN path.agg_cost END) AS agg_cost,
                COALESCE(SUM(CASE WHEN path.edge <> -1 THEN ST_Length(edge.the_geom::geography) ELSE 0 END), 0) AS length_m
            FROM {pathSource} AS path
            LEFT JOIN {edgeTable} edge ON edge.gid = path.edge
            GROUP BY path.end_vid;
            """;
    }

    internal static string BuildBatchLegsSql(string? restrictionsSql)
    {
        var pathSource = restrictionsSql is null
            ? "pgr_dijkstra(@edges_sql, @source, @targets, directed => true)"
            : "pgr_trsp(@edges_sql, @restrictions_sql, @source, @targets, directed => true)";
        return $"""
            SELECT end_vid, node, edge, cost
            FROM {pathSource}
            WHERE edge <> -1
            ORDER BY end_vid, path_seq;
            """;
    }
}
