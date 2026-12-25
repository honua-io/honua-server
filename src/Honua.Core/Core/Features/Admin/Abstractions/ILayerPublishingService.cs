// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.Admin.Abstractions;

public interface ILayerPublishingService
{
    Task<IReadOnlyList<PublishedLayerSummary>> ListPublishedLayersAsync(
        string connectionString,
        string serviceName,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PublishedLayerSummary>> ListPublishedLayersAsync(
        string connectionString,
        string serviceName,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
        => ListPublishedLayersAsync(connectionString, serviceName, cancellationToken);

    Task<PublishedLayerPage> ListPublishedLayersPageAsync(
        string connectionString,
        PublishedLayerPageQuery query,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    Task<PublishedLayerSummary> PublishLayerAsync(
        string connectionString,
        LayerPublishRequest request,
        CancellationToken cancellationToken = default);

    // Removes a layer, or a service with its layers, from the catalog and the served store. The
    // source table and the connection stay. Null when the target does not exist; LayerInUseException
    // when a map, app or relationship still references it.
    Task<LayerDeletionResult?> DeleteAsync(
        string connectionString,
        LayerDeletionRequest request,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    // Deletes one bounded batch of orphaned managed feature rows for layers already removed from the catalog.
    Task<int> DeleteOrphanedFeatureRowsBatchAsync(
        string connectionString,
        FeatureCleanupBatchRequest request,
        CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    Task<long> CountSourceRowsAsync(
        string connectionString,
        string schema,
        string table,
        CancellationToken cancellationToken = default)
        => Task.FromResult(0L);

    // Throws LayerPublishingException when the table an import is about to write could not be published through
    // this connection and request, so the caller refuses the import before any row is replaced.
    Task RequireImportCanBePublishedAsync(
        string connectionString,
        LayerPublishRequest request,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    // Runs inside an import's own transaction, over the rows it is about to commit. Throws LayerPublishingException when
    // those rows could not be published, so the import rolls back. A table that already has a layer is refreshed instead.
    Task RequireImportedTableCanBePublishedAsync(
        ImportCommitScope scope,
        LayerPublishRequest request,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    // Throws LayerPublishingException when a layer published from the table an import replaces belongs to another tenant,
    // because this caller could not refresh it.
    Task RequirePublishedLayersAccessibleAsync(ImportCommitScope scope, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    // The layer already published from this source table, or null. Lets a queued publish refuse
    // a duplicate at admission, as the synchronous path does. A request that refreshes the published layer also finds
    // one published from a geometry-family view of the table.
    Task<int?> FindPublishedSourceLayerAsync(
        string connectionString,
        LayerPublishRequest request,
        CancellationToken cancellationToken = default)
        => Task.FromResult<int?>(null);

    // The name of a cataloged layer whatever service publishes it, or null when it does not exist.
    Task<string?> FindLayerNameAsync(
        string connectionString,
        int layerId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);

    // How the service publishes a cataloged layer, and the layer's access policy. Enabled describes the layer itself
    // when the service does not publish it. Null when the layer does not exist.
    Task<PublishedLayerAccess?> FindLayerAccessAsync(
        string connectionString,
        PublishedLayerReference layer,
        CancellationToken cancellationToken = default)
        => Task.FromResult<PublishedLayerAccess?>(null);

    Task<PublishedLayerSummary?> LinkExistingLayerToServiceAsync(
        string connectionString,
        int layerId,
        string serviceName,
        bool enabled,
        CancellationToken cancellationToken = default);

    Task<PublishedLayerSummary?> LinkExistingLayerToServiceAsync(
        string connectionString,
        int layerId,
        string serviceName,
        bool enabled,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
        => LinkExistingLayerToServiceAsync(connectionString, layerId, serviceName, enabled, cancellationToken);

    Task<TablePublishValidationResult> ValidateTableForPublishAsync(
        string connectionString,
        TablePublishValidationRequest request,
        CancellationToken cancellationToken = default);

    // A null service name selects the one service that publishes the layer.
    Task<PublishedLayerSummary?> SetLayerEnabledAsync(
        string connectionString,
        int layerId,
        string? serviceName,
        bool enabled,
        CancellationToken cancellationToken = default);

    Task<PublishedLayerSummary?> SetLayerEnabledAsync(
        string connectionString,
        int layerId,
        string? serviceName,
        bool enabled,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
        => SetLayerEnabledAsync(connectionString, layerId, serviceName, enabled, cancellationToken);

    Task<IReadOnlyList<PublishedLayerSummary>> SetServiceLayersEnabledAsync(
        string connectionString,
        string serviceName,
        bool enabled,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PublishedLayerSummary>> SetServiceLayersEnabledAsync(
        string connectionString,
        string serviceName,
        bool enabled,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
        => SetServiceLayersEnabledAsync(connectionString, serviceName, enabled, cancellationToken);

    Task<LayerExtentRefreshResult?> RefreshLayerExtentsAsync(
        string connectionString,
        string serviceName,
        CancellationToken cancellationToken = default);

    Task<LayerExtentRefreshResult?> RefreshLayerExtentsAsync(
        string connectionString,
        string serviceName,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
        => RefreshLayerExtentsAsync(connectionString, serviceName, cancellationToken);

    // Folds feature edits committed since the environment's last pass into stored extents; one result per
    // service changed.
    Task<IReadOnlyList<LayerExtentRefreshResult>> RefreshEditedLayerExtentsAsync(
        string connectionString,
        string metadataEnvironment,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<LayerExtentRefreshResult>>([]);

    Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
        string connectionString,
        int layerId,
        CancellationToken cancellationToken = default);

    Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
        string connectionString,
        int layerId,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
        => RefreshMaterializedFeaturesAsync(connectionString, layerId, cancellationToken);

    Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
        SourceLayerRefreshRequest request,
        CancellationToken cancellationToken = default)
        => RefreshMaterializedFeaturesAsync(request.ConnectionString, request.LayerId, request.ConnectionId, cancellationToken);

    Task<IReadOnlyList<MaterializedFeatureRefreshResult>> RefreshMaterializedFeaturesForSourceTableAsync(
        string connectionString,
        string? schema,
        string table,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MaterializedFeatureRefreshResult>> RefreshMaterializedFeaturesForSourceTableAsync(
        string connectionString,
        string? schema,
        string table,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
        => RefreshMaterializedFeaturesForSourceTableAsync(connectionString, schema, table, cancellationToken);

    Task<PublishedLayerSummary?> RewritePublishedLayerFieldsAsync(
        string connectionString,
        int layerId,
        LayerPublishRequest request,
        CancellationToken cancellationToken = default)
        => Task.FromResult<PublishedLayerSummary?>(null);
}
