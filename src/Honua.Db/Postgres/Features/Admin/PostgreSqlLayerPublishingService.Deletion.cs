// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// Hard delete of a layer or a service. Everything Honua serves the layer from goes in one
// transaction: catalog rows, the metadata graph entries, the served feature rows, replicas and
// scheduled exports. The source table and the connection are never touched.
internal sealed partial class PostgreSqlLayerPublishingService
{
    // SharedMetadataTransaction is the catalog transaction when the graph store joins it.
    private sealed record DeletionSession(NpgsqlConnection Connection, NpgsqlTransaction Transaction)
    {
        public NpgsqlTransaction? SharedMetadataTransaction { get; init; }

        public Guid? ConnectionId { get; init; }

        public Guid? ForeignConnectionId { get; init; }
    }

    private sealed record DeletionMembership(IReadOnlySet<int> AllLayerIds, IReadOnlySet<int> DeletedLayerIds)
    {
        public required IReadOnlyList<string> ServiceNames { get; init; }
    }

    private sealed record DeletionPlan(LayerDeletionScope Scope, LayerDeletionGraphPlan Graph, DeletionMembership Membership);

    public async Task<LayerDeletionResult?> DeleteAsync(
        string connectionString,
        LayerDeletionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);

        await using var databases = await OpenPublicationDatabasesAsync(connectionString, request.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        var connection = databases.Catalog;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var session = new DeletionSession(connection, transaction)
        {
            SharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
                .ConfigureAwait(false),
            ConnectionId = request.ConnectionId,
            ForeignConnectionId = databases.ForeignConnectionId
        };
        var plan = await PlanDeletionAsync(session, request, cancellationToken).ConfigureAwait(false);
        if (plan is null)
        {
            return null;
        }

        var result = await DeleteServedStateAsync(session, plan, cancellationToken).ConfigureAwait(false);
        var mutation = await RetryMetadataGraphConflictAsync(() => PersistLayerDeletionAsync(
                plan.Scope, session.SharedMetadataTransaction, cancellationToken))
            .ConfigureAwait(false);
        await FeatureDataAccess.CommitEditTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(mutation, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<DeletionPlan?> PlanDeletionAsync(
        DeletionSession session,
        LayerDeletionRequest request,
        CancellationToken cancellationToken)
    {
        var serviceName = request.Target.ServiceName is { } name ? NormalizeServiceName(name) : null;
        var membership = serviceName is null
            ? await ReadLayerMembershipAsync(session, request.Target.StorageLayerId!.Value, cancellationToken).ConfigureAwait(false)
            : await ReadServiceMembershipAsync(session, serviceName, cancellationToken).ConfigureAwait(false);
        if (membership is null)
        {
            return null;
        }

        await RequireLayersOnRouteAsync(
                session.Transaction,
                new LayersOnRoute(session.ForeignConnectionId, membership.AllLayerIds),
                cancellationToken)
            .ConfigureAwait(false);

        var storageScope = await ResolveLayerStorageScopeAsync(session.Connection, session.Transaction,
            membership.AllLayerIds, request.ConnectionId, cancellationToken).ConfigureAwait(false) with
        {
            MatchesUnboundBindings = request.ConnectionId is { } connectionId && connectionId == request.ManagedConnectionId
        };
        var (graph, _) = await LoadCurrentOrEmptyGraphAsync(session.SharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        ValidateTenantAccess(graph, serviceName, membership.AllLayerIds, _tenantContext?.TenantId, storageScope);
        if (IsBoundOutsideStorageScope(graph, membership.AllLayerIds, storageScope))
        {
            return null;
        }

        var scope = new LayerDeletionScope(membership.DeletedLayerIds, storageScope) { ServiceName = serviceName };
        var plan = new DeletionPlan(scope, PlanLayerDeletionGraph(graph, scope), membership);
        var references = await FindReferencesAsync(session, new ReferenceScan(graph, plan), cancellationToken)
            .ConfigureAwait(false);
        return references.Count > 0 ? throw new LayerInUseException(references) : plan;
    }

    private sealed record ReferenceScan(MetadataV2Graph Graph, DeletionPlan Plan);

    private async Task<List<LayerReference>> FindReferencesAsync(
        DeletionSession session,
        ReferenceScan scan,
        CancellationToken cancellationToken)
    {
        return FindRemainingRelationshipReferences(scan.Graph, scan.Plan.Graph)
            .Concat(await ReadCatalogRelationshipReferencesAsync(session, scan.Plan.Membership.DeletedLayerIds, cancellationToken)
                .ConfigureAwait(false))
            .ToList();
    }

    private async Task<DeletionMembership?> ReadLayerMembershipAsync(
        DeletionSession session,
        int layerId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT sl.service_name
            FROM {LayersTable} l
            LEFT JOIN {ServiceLayersTable} sl ON sl.layer_id = l.layer_id
            WHERE l.layer_id = @layerId
            FOR UPDATE OF l;
            """;
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@layerId", layerId);
        var services = new List<string>();
        var found = false;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            found = true;
            if (!reader.IsDBNull(0))
            {
                services.Add(reader.GetString(0));
            }
        }

        var layerIds = new HashSet<int> { layerId };
        return found ? new DeletionMembership(layerIds, layerIds) { ServiceNames = services } : null;
    }

    // Layers the service shares with another service are unlinked, not deleted.
    private async Task<DeletionMembership?> ReadServiceMembershipAsync(
        DeletionSession session,
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (!await LockServiceForDeletionAsync(session, serviceName, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var sql = $"""
            SELECT s.service_name IS NOT NULL AS service_exists,
                   sl.layer_id,
                   EXISTS (SELECT 1 FROM {ServiceLayersTable} other
                           WHERE other.layer_id = sl.layer_id AND other.service_name <> @serviceName) AS shared
            FROM (SELECT @serviceName::text AS name) target
            LEFT JOIN {ServicesTable} s ON s.service_name = target.name
            LEFT JOIN {ServiceLayersTable} sl ON sl.service_name = target.name;
            """;
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@serviceName", serviceName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await ReadServiceMembershipRowsAsync(reader, serviceName, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<DeletionMembership?> ReadServiceMembershipRowsAsync(
        NpgsqlDataReader reader,
        string serviceName,
        CancellationToken cancellationToken)
    {
        var all = new HashSet<int>();
        var deleted = new HashSet<int>();
        var serviceExists = false;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            serviceExists |= reader.GetBoolean(0);
            if (reader.IsDBNull(1))
            {
                continue;
            }

            all.Add(reader.GetInt32(1));
            if (!reader.GetBoolean(2))
            {
                deleted.Add(reader.GetInt32(1));
            }
        }

        return serviceExists || all.Count > 0
            ? new DeletionMembership(all, deleted) { ServiceNames = [serviceName] }
            : null;
    }

    internal static string ServiceOwnershipPredicate => """
        COALESCE(
            CASE
                WHEN @foreignConnectionId IS NOT NULL THEN s.connection_id = @foreignConnectionId
                ELSE s.connection_id IS NULL OR s.connection_id = @connectionId
            END,
            FALSE)
        """;

    internal static bool ReadServiceOwnershipResult(object? scalarValue) => scalarValue is true;

    // Locks the service row and its layers so a concurrent delete of a service sharing a layer
    // sees this one's outcome before deciding whether the layer is still shared. A service
    // registered to another connection is not found.
    private async Task<bool> LockServiceForDeletionAsync(
        DeletionSession session,
        string serviceName,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT {ServiceOwnershipPredicate}
            FROM {ServicesTable} s
            WHERE s.service_name = @serviceName
            FOR UPDATE;
            SELECT l.layer_id
            FROM {LayersTable} l
            JOIN {ServiceLayersTable} sl ON sl.layer_id = l.layer_id
            WHERE sl.service_name = @serviceName
            ORDER BY l.layer_id
            FOR UPDATE OF l;
            """;
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@serviceName", serviceName);
        command.Parameters.Add(new NpgsqlParameter("@connectionId", NpgsqlTypes.NpgsqlDbType.Uuid)
        {
            Value = session.ConnectionId is { } connectionId ? connectionId : DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter("@foreignConnectionId", NpgsqlTypes.NpgsqlDbType.Uuid)
        {
            Value = session.ForeignConnectionId is { } foreignConnectionId ? foreignConnectionId : DBNull.Value
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var ownedByConnection = true;
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ownedByConnection = ReadServiceOwnershipResult(reader.GetValue(0));
        }

        return ownedByConnection;
    }

    private async Task<IReadOnlyList<LayerReference>> ReadCatalogRelationshipReferencesAsync(
        DeletionSession session,
        IReadOnlySet<int> deletedLayerIds,
        CancellationToken cancellationToken)
    {
        var relationshipsTable = SchemaSearchPath.QualifyTable("relationships", MetadataSchemaName);
        if (deletedLayerIds.Count == 0
            || !await RelationExistsAsync(session, relationshipsTable, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var sql = $"""
            SELECT r.id, l.layer_name, r.name
            FROM {relationshipsTable} r
            JOIN {LayersTable} l ON l.layer_id = r.layer_id
            WHERE r.related_layer_id = ANY(@layerIds)
              AND NOT (r.layer_id = ANY(@layerIds))
            ORDER BY r.id;
            """;
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@layerIds", deletedLayerIds.ToArray());
        var references = new List<LayerReference>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            references.Add(new LayerReference
            {
                Kind = "relationship",
                Id = reader.GetInt32(0).ToString(CultureInfo.InvariantCulture),
                Name = $"{reader.GetString(1)}/{reader.GetString(2)}"
            });
        }

        return references;
    }

    private static async Task<bool> RelationExistsAsync(
        DeletionSession session,
        string qualifiedTable,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT to_regclass(@table) IS NOT NULL", session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@table", qualifiedTable);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private async Task<MetadataV2GraphMutation?> PersistLayerDeletionAsync(
        LayerDeletionScope scope,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        var (graph, expectedEtag) = await LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        var plan = PlanLayerDeletionGraph(graph, scope);
        if (plan.BindingIds.Count == 0 && plan.Publications.Count == 0 && plan.Service is null)
        {
            return null;
        }

        var references = FindRemainingRelationshipReferences(graph, plan);
        if (references.Count > 0)
        {
            throw new LayerInUseException(references);
        }

        var updatedGraph = BuildLayerDeletionMetadataV2Graph(graph, plan, DateTimeOffset.UtcNow);
        var validation = MetadataV2GraphValidator.Validate(updatedGraph);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(
                $"Layer deletion metadata v2 graph is invalid: {string.Join("; ", validation.Errors)}");
        }

        return await PersistMetadataV2MutationAsync(
                new MetadataV2GraphChange(graph, updatedGraph, expectedEtag),
                sharedMetadataTransaction,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private sealed class ExistingLayerConflictCheck
    {
        public required TablePublishValidationRequest Request { get; init; }
        public MetadataV2Graph? ValidationGraph { get; init; }
        public required string Schema { get; init; }
        public required string Table { get; init; }
        public string? GeometryType { get; init; }
        public required List<TablePublishValidationCheck> Checks { get; init; }
    }

    private async Task<(MetadataV2Graph Graph, TablePublishValidationResult? Failure)> ValidateServiceForTablePublishAsync(
        TablePublishValidationRequest request,
        List<TablePublishValidationCheck> checks,
        CancellationToken cancellationToken)
    {
        var serviceName = NormalizeServiceName(request.ServiceName);
        var (validationGraph, _) = await LoadCurrentOrEmptyGraphAsync(cancellationToken).ConfigureAwait(false);
        ValidateTenantAccess(validationGraph, serviceName, null, _tenantContext?.TenantId, null);
        if (PublishedServiceOrganization.NewServiceNameProblem(validationGraph, serviceName, request.PublicName) is { } problem)
        {
            return (validationGraph, BuildValidationResult(
                request, serviceName, null, null, null,
                [.. checks, Error("service-name", problem, null, request.PublicName ?? serviceName)]));
        }

        return (validationGraph, null);
    }

    private async Task CheckExistingSourceLayerConflictAsync(
        PublicationDatabases databases,
        ExistingLayerConflictCheck context,
        CancellationToken cancellationToken)
    {
        // A layer published from one geometry type of a mixed or generic table is keyed by its view.
        var publishedFamily = context.Checks.Any(check => check.Code == "mixed-geometry" && check.Severity == SeverityWarning)
            ? MixedGeometryFamily(context.Request.GeometryType) ?? MixedGeometryFamily(context.GeometryType)
            : null;
        var publishedTable = databases.PublishedTable ?? context.Table;
        var layerTable = publishedFamily is null ? publishedTable : GeometryFamilyViews.ViewName(publishedTable, publishedFamily);
        await AddExistingLayerCheckAsync(
                databases.Catalog,
                new SourceTableKey(databases.ForeignConnectionId, context.Schema, layerTable),
                context.Checks,
                cancellationToken)
            .ConfigureAwait(false);
        if (context.ValidationGraph is not null)
        {
            RedactInaccessibleExistingLayerId(context.ValidationGraph, context.Request.ConnectionId, context.Checks);
        }
    }

    private void RedactInaccessibleExistingLayerId(
        MetadataV2Graph graph,
        Guid? connectionId,
        List<TablePublishValidationCheck> checks)
    {
        for (var i = 0; i < checks.Count; i++)
        {
            var check = checks[i];
            if (check.Code != LayerConflictCheckCode
                || check.Severity != SeverityError
                || !int.TryParse(check.Actual, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var layerId))
            {
                continue;
            }

            if (SelectPublicationMetadata(graph, null, new HashSet<int> { layerId }, new LayerStorageScope(connectionId))
                .Any(metadata => !MetadataV2TenantVisibility.IsVisibleToTenant(metadata.Tenant, _tenantContext?.TenantId)))
            {
                checks[i] = Error(check.Code, check.Message, check.Expected, null);
            }
        }
    }
}
