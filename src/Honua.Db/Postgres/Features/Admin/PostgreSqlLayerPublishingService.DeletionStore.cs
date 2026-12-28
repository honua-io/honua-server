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

    private string StylesTable => SchemaSearchPath.QualifyTable("styles", MetadataSchemaName);

    private string LayerStyleRefsTable => SchemaSearchPath.QualifyTable("layer_style_refs", MetadataSchemaName);

    private string ServiceSharesTable => SchemaSearchPath.QualifyTable("portal_item_shares", MetadataSchemaName);

    private async Task<LayerDeletionResult> DeleteServedStateAsync(
        DeletionSession session,
        DeletionPlan plan,
        CancellationToken cancellationToken)
    {
        var deletedLayerIds = plan.Membership.DeletedLayerIds.Order().ToArray();
        var (featureRows, pendingCleanupLayerIds) = await DeleteOrDeferFeatureRowsAsync(
            session, deletedLayerIds, cancellationToken).ConfigureAwait(false);
        var replicaIds = new List<string>();
        var exportIds = await DeleteExportsByResourceAsync(session, plan.Graph.ResourceIds, cancellationToken)
            .ConfigureAwait(false);
        foreach (var targets in GroupByService(plan.Graph))
        {
            replicaIds.AddRange(await DeleteReplicasAsync(session, targets, cancellationToken).ConfigureAwait(false));
            exportIds.AddRange(await DeleteExportsByServiceLayerAsync(session, targets, cancellationToken).ConfigureAwait(false));
        }

        if (plan.Graph.Service is { } deletedService)
        {
            await DeleteServiceSharesAsync(session, deletedService.Metadata.Id, cancellationToken).ConfigureAwait(false);
        }

        await DeleteCatalogRowsAsync(session, plan, cancellationToken).ConfigureAwait(false);
        return new LayerDeletionResult
        {
            DeletedStorageLayerIds = deletedLayerIds,
            UnlinkedStorageLayerIds = plan.Membership.AllLayerIds.Except(deletedLayerIds).Order().ToArray(),
            ServiceNames = plan.Membership.ServiceNames,
            DeletedServiceName = plan.Scope.ServiceName,
            DeletedFeatureRows = featureRows,
            PendingFeatureCleanupLayerIds = pendingCleanupLayerIds,
            FeatureCleanupStatus = pendingCleanupLayerIds.Length > 0 ? "queued" : "completed",
            DeletedReplicaIds = replicaIds.Distinct(StringComparer.Ordinal).ToArray(),
            DeletedExportIds = exportIds.Distinct(StringComparer.Ordinal).ToArray(),
            DeletedExportSources = ServedExportSources(plan.Graph)
        };
    }

    internal static ExportSourceLayer[] ServedExportSources(LayerDeletionGraphPlan plan)
        => plan.Publications
            .Where(publication => publication.ServiceId is not null)
            .Select(publication => new ExportSourceLayer(publication.ServiceId!, publication.ResourceId)
            {
                PublicationId = plan.SurvivingSiblingSources.Contains((publication.ServiceId!, publication.ResourceId))
                    ? publication.Metadata.Id
                    : null
            })
            .Distinct()
            .ToArray();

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

    private readonly record struct FeatureRowsTarget(string FeaturesTable, int[] LayerIds);

    // Small layers delete their managed rows inside the request transaction. Large layers
    // defer row deletion to a background batched job so the catalog delete never times out.
    private async Task<(long DeletedRows, int[] PendingCleanupLayerIds)> DeleteOrDeferFeatureRowsAsync(
        DeletionSession session,
        int[] layerIds,
        CancellationToken cancellationToken)
    {
        if (layerIds.Length == 0)
        {
            return (0, []);
        }

        var featuresTable = await ResolveCanonicalFeaturesTableAsync(session.Connection, session.Transaction, cancellationToken)
            .ConfigureAwait(false);
        var target = new FeatureRowsTarget(featuresTable, layerIds);
        var observed = await ProbeFeatureRowCountAsync(session, target, cancellationToken).ConfigureAwait(false);
        if (observed == 0)
        {
            return (0, []);
        }

        if (observed > _inlineFeatureDeleteLimit)
        {
            return (0, layerIds);
        }

        var deleted = await DeleteInlineFeatureRowsAsync(session, target, cancellationToken).ConfigureAwait(false);
        return (deleted, []);
    }

    private async Task<long> ProbeFeatureRowCountAsync(
        DeletionSession session,
        FeatureRowsTarget target,
        CancellationToken cancellationToken)
    {
        var probeSql = $"""
            SELECT COUNT(*) FROM (
                SELECT 1 FROM {target.FeaturesTable} WHERE layer_id = ANY(@layerIds) LIMIT @probeLimit
            ) AS probe;
            """;
        await using var probeCommand = new NpgsqlCommand(probeSql, session.Connection, session.Transaction);
        probeCommand.Parameters.AddWithValue("@layerIds", target.LayerIds);
        probeCommand.Parameters.AddWithValue("@probeLimit", _inlineFeatureDeleteLimit + 1);
        var scalar = await probeCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    private async Task<long> DeleteInlineFeatureRowsAsync(
        DeletionSession session,
        FeatureRowsTarget target,
        CancellationToken cancellationToken)
    {
        var deleteSql = $"""
            WITH deleted AS (DELETE FROM {target.FeaturesTable} WHERE layer_id = ANY(@layerIds) RETURNING 1)
            SELECT COUNT(*) FROM deleted;
            """;
        await using var command = new NpgsqlCommand(deleteSql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@layerIds", target.LayerIds);
        var deleted = await ExecuteSnapshotCommandAsync(command, cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(deleted, CultureInfo.InvariantCulture);
    }

    public async Task<int> DeleteOrphanedFeatureRowsBatchAsync(
        string connectionString,
        FeatureCleanupBatchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        if (request.LayerIds.Count == 0 || request.BatchSize <= 0)
        {
            return 0;
        }

        var layerIds = request.LayerIds.Distinct().ToArray();
        var batch = new FeatureBatchIds(layerIds, request.BatchSize);
        if (_managedConnectionProvider is not null)
        {
            await using var lease = await _managedConnectionProvider
                .OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            return await DeleteOrphanedFeatureRowsBatchOnConnectionAsync(
                lease.Connection, batch, cancellationToken).ConfigureAwait(false);
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await DeleteOrphanedFeatureRowsBatchOnConnectionAsync(
            connection, batch, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct FeatureBatchIds(int[] LayerIds, int BatchSize);

    private async Task<int> DeleteOrphanedFeatureRowsBatchOnConnectionAsync(
        NpgsqlConnection connection,
        FeatureBatchIds batch,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var featuresTable = await ResolveCanonicalFeaturesTableAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        var deleted = await ExecuteFeatureCleanupBatchAsync(
            new DeletionSession(connection, transaction),
            new FeatureBatchTarget(featuresTable, batch.LayerIds, batch.BatchSize),
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return Math.Max(0, deleted);
    }

    private readonly record struct FeatureBatchTarget(string FeaturesTable, int[] LayerIds, int BatchSize);

    private static async Task<int> ExecuteFeatureCleanupBatchAsync(
        DeletionSession session,
        FeatureBatchTarget target,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            WITH batch AS (
                SELECT objectid
                FROM {target.FeaturesTable}
                WHERE layer_id = ANY(@layerIds)
                ORDER BY objectid
                LIMIT @batchSize
            )
            DELETE FROM {target.FeaturesTable} AS target
            USING batch
            WHERE target.objectid = batch.objectid;
            """;
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@layerIds", target.LayerIds);
        command.Parameters.AddWithValue("@batchSize", target.BatchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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

    // A service republished under the same name gets the same id, so a share left behind would apply to it.
    private async Task DeleteServiceSharesAsync(
        DeletionSession session,
        string serviceId,
        CancellationToken cancellationToken)
    {
        if (!await RelationExistsAsync(session, ServiceSharesTable, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await using var command = new NpgsqlCommand(
            $"DELETE FROM {ServiceSharesTable} WHERE item_id = @serviceId", session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@serviceId", serviceId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
        var deletedLayerIds = plan.Membership.DeletedLayerIds.ToArray();
        var deleteServiceSql = plan.Scope.ServiceName is null
            ? string.Empty
            : $"DELETE FROM {ServicesTable} WHERE service_name = @serviceName;";
        var deleteSourceChangesSql = await RelationExistsAsync(session, LayerSourceChangesTable, cancellationToken).ConfigureAwait(false)
            ? $"DELETE FROM {LayerSourceChangesTable} WHERE layer_id = ANY(@layerIds);"
            : string.Empty;
        var deleteMirroredStylesSql = deletedLayerIds.Length > 0
            ? await BuildMirroredStyleDeleteSqlAsync(session, cancellationToken).ConfigureAwait(false)
            : string.Empty;
        var sql = $"""
            {deleteSourceChangesSql}
            DELETE FROM {LayersTable} WHERE layer_id = ANY(@layerIds);
            {deleteMirroredStylesSql}
            {deleteServiceSql}
            """;
        await using (var command = new NpgsqlCommand(sql, session.Connection, session.Transaction))
        {
            command.Parameters.AddWithValue("@layerIds", deletedLayerIds);
            command.Parameters.AddWithValue(
                "@mirroredStyleIds",
                deletedLayerIds.Select(id => FormattableString.Invariant($"style-layer-{id}")).ToArray());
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

    private async Task<string> BuildMirroredStyleDeleteSqlAsync(
        DeletionSession session,
        CancellationToken cancellationToken)
    {
        if (!await RelationExistsAsync(session, StylesTable, cancellationToken).ConfigureAwait(false)
            || !await RelationExistsAsync(session, LayerStyleRefsTable, cancellationToken).ConfigureAwait(false))
        {
            return string.Empty;
        }

        return $"""
            DELETE FROM {StylesTable} s
            WHERE s.style_id = ANY(@mirroredStyleIds)
              AND NOT EXISTS (
                  SELECT 1 FROM {LayerStyleRefsTable} r
                  WHERE r.style_id = s.style_id
                    AND NOT (r.layer_id = ANY(@layerIds))
              );
            """;
    }
}
