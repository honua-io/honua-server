// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    // A replica or a scheduled export names a service by its route name and a layer by its
    // index in that service.
    private sealed record ServiceLayerTargets(IReadOnlyList<string> ServiceKeys, IReadOnlyList<int> LayerIndexes);

    private sealed record DeletionStatement(string Sql, Action<NpgsqlCommand> Bind);

    private string ReplicasTable => SchemaSearchPath.QualifyTable("replicas", PostgresSchemaConfiguration.DefaultMetadataSchema);

    private string ShareExportDefinitionsTable => SchemaSearchPath.QualifyTable("share_export_definitions", MetadataSchemaName);

    private string LayerSourceChangesTable => SchemaSearchPath.QualifyTable("layer_source_changes", MetadataSchemaName);

    private async Task<LayerDeletionResult> DeleteServedStateAsync(
        DeletionSession session,
        DeletionPlan plan,
        CancellationToken cancellationToken)
    {
        var deletedLayerIds = plan.Membership.DeletedLayerIds.Order().ToArray();
        var featureRows = await DeleteFeatureRowsAsync(session, deletedLayerIds, cancellationToken).ConfigureAwait(false);
        var replicaIds = new List<string>();
        var exportIds = await DeleteExportsByResourceAsync(session, plan.Graph.ResourceIds, cancellationToken)
            .ConfigureAwait(false);
        foreach (var targets in GroupByService(plan.Graph))
        {
            replicaIds.AddRange(await DeleteReplicasAsync(session, targets, cancellationToken).ConfigureAwait(false));
            exportIds.AddRange(await DeleteExportsByServiceLayerAsync(session, targets, cancellationToken).ConfigureAwait(false));
        }

        await DeleteCatalogRowsAsync(session, plan, cancellationToken).ConfigureAwait(false);
        return new LayerDeletionResult
        {
            DeletedStorageLayerIds = deletedLayerIds,
            UnlinkedStorageLayerIds = plan.Membership.AllLayerIds.Except(deletedLayerIds).Order().ToArray(),
            ServiceNames = plan.Membership.ServiceNames,
            DeletedServiceName = plan.Scope.ServiceName,
            DeletedFeatureRows = featureRows,
            DeletedReplicaIds = replicaIds.Distinct(StringComparer.Ordinal).ToArray(),
            DeletedExportIds = exportIds.Distinct(StringComparer.Ordinal).ToArray(),
            DeletedExportSources = plan.Graph.Publications
                .Where(publication => publication.ServiceId is not null)
                .Select(publication => new ExportSourceLayer(publication.ServiceId!, publication.ResourceId))
                .Distinct()
                .ToArray()
        };
    }

    private static IEnumerable<ServiceLayerTargets> GroupByService(LayerDeletionGraphPlan plan)
        => plan.Publications
            .Where(publication => publication.ServiceId is not null && publication.LayerIndex is not null)
            .GroupBy(publication => publication.ServiceId!, StringComparer.Ordinal)
            .Select(group => new ServiceLayerTargets(
                ServiceKeys(group.Key, plan),
                group.Select(publication => publication.LayerIndex!.Value).Distinct().ToArray()));

    private static string[] ServiceKeys(string serviceId, LayerDeletionGraphPlan plan)
    {
        var service = plan.AffectedServices.FirstOrDefault(candidate => candidate.Metadata.Id == serviceId);
        return new[] { serviceId, service?.Metadata.Name, service?.EffectivePublicName }
            .OfType<string>()
            .Select(key => key.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<long> DeleteFeatureRowsAsync(
        DeletionSession session,
        int[] layerIds,
        CancellationToken cancellationToken)
    {
        if (layerIds.Length == 0)
        {
            return 0;
        }

        var featuresTable = await ResolveCanonicalFeaturesTableAsync(session.Connection, session.Transaction, cancellationToken)
            .ConfigureAwait(false);
        var sql = $"""
            WITH deleted AS (DELETE FROM {featuresTable} WHERE layer_id = ANY(@layerIds) RETURNING 1)
            SELECT COUNT(*) FROM deleted;
            """;
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@layerIds", layerIds);
        var deleted = await ExecuteSnapshotCommandAsync(command, cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(deleted, CultureInfo.InvariantCulture);
    }

    private async Task<List<string>> DeleteReplicasAsync(
        DeletionSession session,
        ServiceLayerTargets targets,
        CancellationToken cancellationToken)
    {
        if (!await RelationExistsAsync(session, ReplicasTable, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var sql = $"""
            DELETE FROM {ReplicasTable}
            WHERE lower(service_id) = ANY(@serviceKeys) AND layer_ids && @layerIndexes
            RETURNING replica_id;
            """;
        return await ReadDeletedIdsAsync(session, new DeletionStatement(sql, command =>
        {
            command.Parameters.AddWithValue("@serviceKeys", targets.ServiceKeys.ToArray());
            command.Parameters.AddWithValue("@layerIndexes", targets.LayerIndexes.ToArray());
        }), cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<string>> DeleteExportsByServiceLayerAsync(
        DeletionSession session,
        ServiceLayerTargets targets,
        CancellationToken cancellationToken)
    {
        if (!await RelationExistsAsync(session, ShareExportDefinitionsTable, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var sql = $"""
            DELETE FROM {ShareExportDefinitionsTable}
            WHERE lower(service_name) = ANY(@serviceKeys) AND layer_id = ANY(@layerIndexes)
            RETURNING export_id;
            """;
        return await ReadDeletedIdsAsync(session, new DeletionStatement(sql, command =>
        {
            command.Parameters.AddWithValue("@serviceKeys", targets.ServiceKeys.ToArray());
            command.Parameters.AddWithValue("@layerIndexes", targets.LayerIndexes.ToArray());
        }), cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<string>> DeleteExportsByResourceAsync(
        DeletionSession session,
        IReadOnlySet<string> resourceIds,
        CancellationToken cancellationToken)
    {
        if (resourceIds.Count == 0
            || !await RelationExistsAsync(session, ShareExportDefinitionsTable, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var sql = $"""
            DELETE FROM {ShareExportDefinitionsTable}
            WHERE resource_id = ANY(@resourceIds)
            RETURNING export_id;
            """;
        return await ReadDeletedIdsAsync(session, new DeletionStatement(sql,
            command => command.Parameters.AddWithValue("@resourceIds", resourceIds.ToArray())),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<string>> ReadDeletedIdsAsync(
        DeletionSession session,
        DeletionStatement statement,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(statement.Sql, session.Connection, session.Transaction);
        statement.Bind(command);
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    // Layer and service rows cascade to their service links, fields, styles and relationships.
    private async Task DeleteCatalogRowsAsync(
        DeletionSession session,
        DeletionPlan plan,
        CancellationToken cancellationToken)
    {
        var deleteServiceSql = plan.Scope.ServiceName is null
            ? string.Empty
            : $"DELETE FROM {ServicesTable} WHERE service_name = @serviceName;";
        var deleteSourceChangesSql = await RelationExistsAsync(session, LayerSourceChangesTable, cancellationToken).ConfigureAwait(false)
            ? $"DELETE FROM {LayerSourceChangesTable} WHERE layer_id = ANY(@layerIds);"
            : string.Empty;
        var sql = $"""
            {deleteSourceChangesSql}
            DELETE FROM {LayersTable} WHERE layer_id = ANY(@layerIds);
            {deleteServiceSql}
            """;
        await using (var command = new NpgsqlCommand(sql, session.Connection, session.Transaction))
        {
            command.Parameters.AddWithValue("@layerIds", plan.Membership.DeletedLayerIds.ToArray());
            command.Parameters.AddWithValue("@serviceName", plan.Scope.ServiceName ?? string.Empty);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (plan.Scope.ServiceName is null)
        {
            foreach (var serviceName in plan.Membership.ServiceNames)
            {
                await UpdateServiceExtentAsync(session.Connection, session.Transaction, serviceName, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }
}
