// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Routing.Features.Routing.Providers;

// A draft's edges are its staged edges plus every base edge that is neither restaged nor deleted. Only edited
// edges are stored, so the cost of an edit does not depend on the size of the network.
internal sealed class NetworkTopologyDraftEdges(IDatabaseSession transaction, NetworkTopologyGeneration draft)
{
    private readonly NetworkTopologyBaseNetwork _baseNetwork = new(draft.EdgeTable, draft.VertexTable);

    public async Task<int> AddAsync(IReadOnlyList<NetworkEdgeEdit> edges, string actor, CancellationToken cancellationToken)
    {
        var existing = await FindAsync(EdgeIdsOf(edges), cancellationToken).ConfigureAwait(false);
        if (edges.FirstOrDefault(edge => existing.Contains(edge.EdgeId)) is { } duplicate)
        {
            throw new NetworkTopologyEditValidationException($"Edge '{duplicate.EdgeId}' already exists in this generation.");
        }

        return await StageAsync(edges, actor, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> UpdateAsync(IReadOnlyList<NetworkEdgeEdit> edges, string actor, CancellationToken cancellationToken)
    {
        await RequireAsync(EdgeIdsOf(edges), "updated", cancellationToken).ConfigureAwait(false);
        return await StageAsync(edges, actor, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> DeleteAsync(IReadOnlyList<string> edgeIds, CancellationToken cancellationToken)
    {
        if (edgeIds.Count == 0)
        {
            return 0;
        }

        await RequireUnrestrictedAsync(edgeIds, cancellationToken).ConfigureAwait(false);
        await RequireAsync(edgeIds, "deleted", cancellationToken).ConfigureAwait(false);

        var parameters = DraftParameters();
        parameters["edge_ids"] = edgeIds.ToArray();
        await transaction.ExecuteAsync(
                """
                DELETE FROM honua.network_topology_edge_edits
                WHERE dataset_id = @dataset_id AND generation = @generation AND edge_id = ANY(@edge_ids);
                """,
                parameters,
                cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync(
                """
                INSERT INTO honua.network_topology_edge_deletions (dataset_id, generation, edge_id)
                SELECT @dataset_id, @generation, unnest(@edge_ids)
                ON CONFLICT (dataset_id, generation, edge_id) DO NOTHING;
                """,
                parameters,
                cancellationToken)
            .ConfigureAwait(false);
        return edgeIds.Count;
    }

    public async Task<IReadOnlySet<string>> FindAsync(
        IReadOnlyCollection<string> edgeIds,
        CancellationToken cancellationToken)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (edgeIds.Count == 0)
        {
            return found;
        }

        var (matchesBaseEdge, baseEdgeKeys) = _baseNetwork.MatchEdgeIds(edgeIds);
        var parameters = DraftParameters();
        parameters["edge_ids"] = edgeIds.ToArray();
        parameters["edge_keys"] = baseEdgeKeys;
        await foreach (var edgeId in transaction.QueryAsync(
                $"""
                SELECT edge_id
                FROM honua.network_topology_edge_edits
                WHERE dataset_id = @dataset_id AND generation = @generation AND edge_id = ANY(@edge_ids)
                UNION
                SELECT {_baseNetwork.EdgeId}
                FROM {_baseNetwork.EdgeTable} e
                WHERE {matchesBaseEdge}
                  AND NOT EXISTS (
                      SELECT 1 FROM honua.network_topology_edge_deletions deleted
                      WHERE deleted.dataset_id = @dataset_id AND deleted.generation = @generation
                        AND deleted.edge_id = {_baseNetwork.EdgeId});
                """,
                static row => row.GetFieldValue<string>(0),
                parameters,
                cancellationToken)
            .ConfigureAwait(false))
        {
            found.Add(edgeId);
        }

        return found;
    }

    private async Task<int> StageAsync(IReadOnlyList<NetworkEdgeEdit> edges, string actor, CancellationToken cancellationToken)
    {
        foreach (var edge in edges)
        {
            var parameters = DraftParameters();
            parameters["edge_id"] = edge.EdgeId;
            parameters["source_vertex_id"] = edge.SourceVertexId;
            parameters["target_vertex_id"] = edge.TargetVertexId;
            parameters["geometry_geojson"] = edge.GeometryGeoJson;
            parameters["srid"] = edge.Srid;
            parameters["attributes"] = PostgresNetworkTopologyEditStore.SerializeAttributes(edge.Attributes);
            parameters["actor"] = actor;
            await transaction.ExecuteAsync(
                    """
                    INSERT INTO honua.network_topology_edge_edits
                        (dataset_id, generation, edge_id, source_vertex_id, target_vertex_id,
                         geometry, srid, attributes, created_by, updated_by)
                    VALUES
                        (@dataset_id, @generation, @edge_id, @source_vertex_id, @target_vertex_id,
                         ST_SetSRID(ST_GeomFromGeoJSON(@geometry_geojson), @srid), @srid, @attributes::jsonb, @actor, @actor)
                    ON CONFLICT (dataset_id, generation, edge_id) DO UPDATE
                    SET source_vertex_id = EXCLUDED.source_vertex_id,
                        target_vertex_id = EXCLUDED.target_vertex_id,
                        geometry = EXCLUDED.geometry,
                        srid = EXCLUDED.srid,
                        attributes = EXCLUDED.attributes,
                        updated_at = now(),
                        updated_by = EXCLUDED.updated_by;
                    """,
                    parameters,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return edges.Count;
    }

    private async Task RequireAsync(IReadOnlyList<string> edgeIds, string action, CancellationToken cancellationToken)
    {
        var existing = await FindAsync(edgeIds, cancellationToken).ConfigureAwait(false);
        if (edgeIds.FirstOrDefault(edgeId => !existing.Contains(edgeId)) is { } missing)
        {
            throw new NetworkTopologyEditValidationException(
                $"Edge '{missing}' does not exist in this generation and cannot be {action}.");
        }
    }

    private async Task RequireUnrestrictedAsync(IReadOnlyList<string> edgeIds, CancellationToken cancellationToken)
    {
        var parameters = DraftParameters();
        parameters["edge_ids"] = edgeIds.ToArray();
        var restricted = await transaction.QuerySingleOrDefaultAsync<string>(
                """
                SELECT COALESCE(
                    (SELECT from_edge_id FROM honua.network_topology_restriction_edits
                     WHERE dataset_id = @dataset_id AND generation = @generation AND from_edge_id = ANY(@edge_ids)
                     LIMIT 1),
                    (SELECT to_edge_id FROM honua.network_topology_restriction_edits
                     WHERE dataset_id = @dataset_id AND generation = @generation AND to_edge_id = ANY(@edge_ids)
                     LIMIT 1));
                """,
                parameters,
                cancellationToken)
            .ConfigureAwait(false);
        if (restricted is not null)
        {
            throw new NetworkTopologyEditValidationException(
                $"Edge '{restricted}' cannot be deleted because it is still referenced by a turn restriction in this generation.");
        }
    }

    private Dictionary<string, object?> DraftParameters() => new()
    {
        ["dataset_id"] = draft.DatasetId,
        ["generation"] = draft.Generation,
    };

    private static string[] EdgeIdsOf(IReadOnlyList<NetworkEdgeEdit> edges) => [.. edges.Select(static edge => edge.EdgeId)];
}
