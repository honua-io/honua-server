// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    // What the catalog transaction records for rows a publish has already copied under its reserved layer id.
    private sealed record PublicationCatalogPlan
    {
        public required LayerPublishRequest Request { get; init; }

        public required string ServiceName { get; init; }

        public required string SourceSchema { get; init; }

        public required string PublishedTable { get; init; }

        public required int LayerId { get; init; }

        public required PublishedLayerStorage Storage { get; init; }

        public LayerExtentInsert? Extent { get; init; }

        public required string GeometryType { get; init; }

        public required int Srid { get; init; }

        public required List<LayerFieldInsert> Fields { get; init; }

        public string? ManagedCopySchema { get; init; }

        public required string ResourcePrimaryKeyColumn { get; init; }

        public string? ResourceGeometryColumn { get; init; }

        public double? StorageCoordinateEpoch { get; init; }

        public required IReadOnlyList<string> Capabilities { get; init; }

        public required PublicationScope Scope { get; init; }

        public IReadOnlyList<string>? FieldNameWarnings { get; init; }

        public TablePublishValidationCheck? InvalidGeometryCheck { get; init; }

        public required Func<NpgsqlTransaction, Task> RequireSourceSchemaUnchanged { get; init; }

        public required Func<NpgsqlTransaction, Task> RequireSourceTableUnpublished { get; init; }
    }

    private sealed record PublicationCatalogWrite
    {
        public required PublicationCatalogPlan Plan { get; init; }

        public required LayerDataExtent DataExtent { get; init; }

        // A new service has no scoped Metadata v2 service yet; a reused one must already have it.
        public required bool ServiceCreated { get; init; }
    }

    // Only this short transaction retries when another catalog change commits meanwhile; the rows stay copied.
    private async Task<PublishedLayerSummary> CommitPublicationCatalogAsync(
        NpgsqlConnection connection, PublicationCatalogPlan plan, CancellationToken cancellationToken)
    {
        var pinned = plan.Request.ExpectedMetadataRevision is not null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CommitPublicationCatalogOnceAsync(connection, plan, cancellationToken).ConfigureAwait(false);
            }
            catch (MetadataV2GraphConcurrencyException) when (pinned)
            {
                throw LayerPublicationBaseChanged.Create();
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure
                && attempt < MetadataGraphConflictAttempts)
            {
                // Any configuration write committed meanwhile can cause this, so a pinned publication
                // retries too: the next attempt rechecks the pinned revision against a new snapshot.
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure && pinned)
            {
                throw LayerPublicationBaseChanged.Create();
            }
            catch (MetadataV2GraphConcurrencyException) when (attempt < MetadataGraphConflictAttempts)
            {
                // The catalog transaction rolled back cleanly; retry against the new snapshot.
            }
        }
    }

    private async Task<PublishedLayerSummary> CommitPublicationCatalogOnceAsync(
        NpgsqlConnection connection, PublicationCatalogPlan plan, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        await plan.RequireSourceSchemaUnchanged(transaction).ConfigureAwait(false);
        await using var connectionLease = await AcquireConnectionPublishLeaseAsync(
                transaction, plan.Request.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        var serviceCreated = await EnsureServiceAsync(
            connection, transaction, plan.ServiceName, plan.Srid, plan.Request.ConnectionId, cancellationToken).ConfigureAwait(false);
        await AcquireLayerPublishLockAsync(connection, transaction, plan.SourceSchema, plan.PublishedTable, cancellationToken)
            .ConfigureAwait(false);
        await plan.RequireSourceTableUnpublished(transaction).ConfigureAwait(false);

        var dataExtent = await WriteLayerCatalogRowsAsync(transaction, plan, cancellationToken).ConfigureAwait(false);
        var metadataMutation = await ProjectPublishedLayerMetadataAsync(
                transaction, new PublicationCatalogWrite { Plan = plan, DataExtent = dataExtent, ServiceCreated = serviceCreated }, cancellationToken)
            .ConfigureAwait(false);

        if (connectionLease is not null)
        {
            await connectionLease.VerifyAliveAsync(cancellationToken).ConfigureAwait(false);
        }

        await FeatureDataAccess.CommitEditTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(metadataMutation, cancellationToken).ConfigureAwait(false);
        return PublishedSummaryFor(plan, metadataMutation);
    }

    private async Task<LayerDataExtent> WriteLayerCatalogRowsAsync(
        NpgsqlTransaction transaction, PublicationCatalogPlan plan, CancellationToken cancellationToken)
    {
        var connection = transaction.Connection!;
        await InsertLayerAsync(transaction, plan, cancellationToken).ConfigureAwait(false);
        await InsertFieldsAsync(connection, transaction, plan.LayerId, plan.Fields, cancellationToken).ConfigureAwait(false);
        if (plan.ManagedCopySchema is not null)
        {
            await PointLayerAtManagedCopyAsync(
                    transaction, new ManagedLayerRows(plan.ManagedCopySchema, plan.LayerId, plan.GeometryType), plan.Srid, cancellationToken)
                .ConfigureAwait(false);
        }

        var refreshedExtent = await RefreshLayerExtentAsync(connection, transaction, plan.LayerId, cancellationToken).ConfigureAwait(false);
        var timeColumns = TimeColumnsForPublish(plan.Request, plan.Fields);
        var timeSpan = refreshedExtent is { Source: var refreshedLayer } && timeColumns is not null
            ? await ReadLayerTimeSpanAsync(transaction, new LayerTimeScan(refreshedLayer, timeColumns), cancellationToken)
                .ConfigureAwait(false)
            : null;

        await EnsureServiceLayerAsync(connection, transaction, plan.ServiceName, plan.LayerId, cancellationToken).ConfigureAwait(false);
        await UpdateServiceExtentAsync(connection, transaction, plan.ServiceName, cancellationToken).ConfigureAwait(false);
        return new LayerDataExtent(refreshedExtent?.Extent, timeSpan);
    }

    // Projects into the Metadata v2 graph inside the same database transaction as the layer rows when the
    // metadata store shares this database, so both commit or roll back atomically.
    private async Task<MetadataV2GraphMutation> ProjectPublishedLayerMetadataAsync(
        NpgsqlTransaction transaction, PublicationCatalogWrite write, CancellationToken cancellationToken)
    {
        var plan = write.Plan;
        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        return await UpsertPublishedLayerMetadataV2Async(
                plan.ServiceName,
                plan.Request,
                plan.LayerId,
                plan.Storage,
                plan.ResourcePrimaryKeyColumn,
                plan.ResourceGeometryColumn,
                plan.GeometryType,
                plan.Srid,
                plan.StorageCoordinateEpoch,
                plan.Fields,
                write.DataExtent,
                plan.Capabilities,
                plan.Scope,
                requireExistingScopedService: !write.ServiceCreated && plan.Scope.Namespace is not null,
                sharedMetadataTransaction,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static PublishedLayerSummary PublishedSummaryFor(PublicationCatalogPlan plan, MetadataV2GraphMutation? metadataMutation)
    {
        var request = plan.Request;
        return new PublishedLayerSummary
        {
            StorageLayerId = plan.LayerId,
            ServiceLayerIndex = metadataMutation?.ServiceLayerIndex,
            LayerName = request.LayerName.Trim(),
            Description = request.Description,
            License = request.SourceGovernance?.License,
            Attribution = request.SourceGovernance?.Attribution,
            Publisher = request.SourceGovernance?.Publisher,
            LicenseUrl = request.SourceGovernance?.EffectiveLicenseUrl,
            SourceUrl = request.SourceGovernance?.SourceUrl,
            Schema = plan.Storage.Schema,
            Table = plan.Storage.Table,
            GeometryType = plan.GeometryType,
            Srid = plan.Srid,
            PrimaryKey = plan.Storage.PrimaryKeyColumn,
            FieldCount = plan.Fields.Count,
            Enabled = request.Enabled,
            ServiceName = plan.ServiceName,
            MetadataRevision = metadataMutation?.PersistedGraph.Revision,
            StorageMode = plan.Storage.IsManagedStore ? ManagedStorageModeName : SourceStorageModeName,
            Capabilities = plan.Capabilities,
            Warnings = plan.FieldNameWarnings is { Count: > 0 } warnings ? warnings : null,
            InvalidGeometryCheck = plan.InvalidGeometryCheck
        };
    }
}
