// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Routing.Features.Routing.Providers;

internal static class NetworkTopologyDraftSeeder
{
    // Edges of a rebuilt topology keep the ids they were staged with. Edges of a source table have no
    // staged ids, so their gid and vertex keys become the ids that later edits refer to.
    public static async Task StageActiveEdgesAsync(
        IDatabaseSession transaction,
        NetworkTopologyGeneration draft,
        CancellationToken cancellationToken)
    {
        var edgeTable = RequireTableIdentifier(draft.EdgeTable);
        var vertexTable = RequireTableIdentifier(draft.VertexTable);
        var isRebuiltTopology = NetworkTopologyShadowTopologyBuilder.IsShadowTable(edgeTable);
        var (edgeId, sourceVertexId, targetVertexId) = isRebuiltTopology
            ? ("e.edge_ref", "sv.vertex_ref", "tv.vertex_ref")
            : ("e.gid::text", "e.source::text", "e.target::text");
        var vertexJoins = isRebuiltTopology
            ? $"JOIN {vertexTable} sv ON sv.id = e.source JOIN {vertexTable} tv ON tv.id = e.target"
            : string.Empty;
        var costColumns = await ReadCostColumnsAsync(transaction, draft.DatasetId, edgeTable, cancellationToken)
            .ConfigureAwait(false);
        var attributes = string.Join(", ", costColumns.Select(static column => $"'{column}', e.{column}"));

        await transaction.ExecuteAsync(
                $"""
                INSERT INTO honua.network_topology_edge_edits
                    (dataset_id, generation, edge_id, source_vertex_id, target_vertex_id, geometry, srid, attributes)
                SELECT @dataset_id, @generation, {edgeId}, {sourceVertexId}, {targetVertexId}, e.the_geom, @srid,
                       jsonb_build_object({attributes})
                FROM {edgeTable} e {vertexJoins};
                """,
                new Dictionary<string, object?>
                {
                    ["dataset_id"] = draft.DatasetId,
                    ["generation"] = draft.Generation,
                    ["srid"] = draft.Srid,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<string>> ReadCostColumnsAsync(
        IDatabaseSession transaction,
        string datasetId,
        string edgeTable,
        CancellationToken cancellationToken)
    {
        var travelProfiles = await transaction.QuerySingleOrDefaultAsync<string>(
                "SELECT travel_profiles::text FROM honua.network_datasets WHERE id = @dataset_id;",
                new Dictionary<string, object?> { ["dataset_id"] = datasetId },
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new NetworkTopologyActiveGenerationMissingException(datasetId);

        var declaredColumns = NetworkDatasetRegistry.ParseTravelProfiles(travelProfiles)
            .SelectMany(static profile => new[] { profile.ForwardCostColumn, profile.ReverseCostColumn })
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var existingColumns = new List<string>();
        await foreach (var column in transaction.QueryAsync(
                """
                SELECT attname::text
                FROM pg_attribute
                WHERE attrelid = to_regclass(@edge_table) AND NOT attisdropped AND attname = ANY(@columns);
                """,
                static row => row.GetFieldValue<string>(0),
                new Dictionary<string, object?> { ["edge_table"] = edgeTable, ["columns"] = declaredColumns },
                cancellationToken)
            .ConfigureAwait(false))
        {
            existingColumns.Add(column);
        }

        return existingColumns;
    }

    private static string RequireTableIdentifier(string? identifier)
        => NetworkDatasetValidation.IsValidTableIdentifier(identifier)
            ? identifier!
            : throw new InvalidOperationException("The active topology generation names an invalid table identifier.");
}
