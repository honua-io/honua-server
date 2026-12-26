// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Routing.Features.Routing.Providers;

internal static class PgRoutingTurnRestrictions
{
    public static async Task<string?> TryBuildRestrictionsSqlAsync(
        IDatabaseSession session,
        NetworkDataset dataset,
        CancellationToken cancellationToken)
    {
        if (!NetworkTopologyShadowTopologyBuilder.IsShadowTable(dataset.EdgeTable))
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
                new Dictionary<string, object?> { ["dataset_id"] = dataset.Id },
                cancellationToken)
            .ConfigureAwait(false);
        if (!hasRestrictions)
        {
            return null;
        }

        return BuildRestrictionsQuery(dataset);
    }

    private static string BuildRestrictionsQuery(NetworkDataset dataset)
    {
        var escapedDatasetId = dataset.Id.Replace("'", "''", StringComparison.Ordinal);
        return $"""
            SELECT ARRAY[fe.gid, te.gid]::bigint[] AS path,
                   CASE WHEN r.kind = 'prohibited' THEN 'Infinity'::double precision ELSE r.penalty::double precision END AS cost
            FROM honua.network_topology_restriction_edits r
            JOIN honua.network_topology_generations g
              ON g.dataset_id = r.dataset_id AND g.generation = r.generation AND g.state = 'active'
            JOIN {dataset.EdgeTable} fe ON fe.edge_ref = r.from_edge_id
            JOIN {dataset.EdgeTable} te ON te.edge_ref = r.to_edge_id
            WHERE r.dataset_id = '{escapedDatasetId}' AND r.kind IN ('prohibited', 'penalty')
            UNION ALL
            SELECT ARRAY[fe.gid, other.gid]::bigint[] AS path,
                   'Infinity'::double precision AS cost
            FROM honua.network_topology_restriction_edits r
            JOIN honua.network_topology_generations g
              ON g.dataset_id = r.dataset_id AND g.generation = r.generation AND g.state = 'active'
            JOIN {dataset.EdgeTable} fe ON fe.edge_ref = r.from_edge_id
            JOIN {dataset.VertexTable} vv ON vv.vertex_ref = r.via_vertex_id
            JOIN {dataset.EdgeTable} other ON (other.source = vv.id OR other.target = vv.id)
                                          AND other.gid <> fe.gid
                                          AND other.edge_ref <> r.to_edge_id
            WHERE r.dataset_id = '{escapedDatasetId}' AND r.kind = 'required'
            """;
    }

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
}
