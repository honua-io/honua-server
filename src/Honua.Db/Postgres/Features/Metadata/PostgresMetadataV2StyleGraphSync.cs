// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Metadata;

internal sealed class PostgresMetadataV2StyleGraphSync : IMetadataV2StyleGraphSync
{
    private readonly IMetadataV2GraphStore _graphStore;

    // Style reconciliation mutates the current graph and saves it, so it loads the base
    // from the persisted snapshot only — never the V1-catalog compat synthesis that
    // GetCurrentAsync performs for serving paths. Building on a
    // synthesized-but-unpersisted base would fail SaveAsync's reconciliation.
    private readonly IMetadataV2GraphWriteBaseReader? _writeBaseReader;
    private readonly IStyleCatalog _styleCatalog;
    private readonly ILogger<PostgresMetadataV2StyleGraphSync> _logger;

    public PostgresMetadataV2StyleGraphSync(
        IMetadataV2GraphStore graphStore,
        IStyleCatalog styleCatalog,
        ILogger<PostgresMetadataV2StyleGraphSync> logger)
    {
        _graphStore = graphStore ?? throw new ArgumentNullException(nameof(graphStore));
        _writeBaseReader = graphStore as IMetadataV2GraphWriteBaseReader;
        _styleCatalog = styleCatalog ?? throw new ArgumentNullException(nameof(styleCatalog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private const int MaxConcurrencyRetries = 3;

    private enum SyncAttemptStatus
    {
        Saved,
        ValidationFailed,
        Conflict,
    }

    public async Task SyncLayerStylesAsync(int layerId, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var snapshot = await ReadBaseSnapshotAsync(layerId, cancellationToken).ConfigureAwait(false);
            if (snapshot is null || !snapshot.Index.ResourcesByStorageLayerId.TryGetValue(layerId, out var dataResource))
            {
                return;
            }

            var (status, styleCount) = await TrySaveSyncedGraphAsync(snapshot, (layerId, dataResource), cancellationToken)
                .ConfigureAwait(false);
            if (status == SyncAttemptStatus.Saved)
            {
                PostgresMetadataV2StyleGraphSyncLog.Synced(_logger, layerId, styleCount);
                return;
            }

            if (status == SyncAttemptStatus.ValidationFailed)
            {
                return;
            }

            if (attempt >= MaxConcurrencyRetries)
            {
                throw new MetadataV2GraphConcurrencyException(
                    $"Failed to sync styles for layer {layerId} after {MaxConcurrencyRetries + 1} concurrent metadata graph updates.",
                    snapshot.Etag,
                    null);
            }
        }
    }

    private async Task<MetadataV2GraphSnapshot?> ReadBaseSnapshotAsync(int layerId, CancellationToken cancellationToken)
    {
        if (_writeBaseReader is not null)
        {
            var persisted = await _writeBaseReader
                .TryGetPersistedCurrentAsync(cancellationToken)
                .ConfigureAwait(false);
            if (persisted is null)
            {
                // No activated snapshot yet (fresh DB / V1-only catalog); nothing to
                // reconcile — styles are served straight from the catalog.
                PostgresMetadataV2StyleGraphSyncLog.NoSnapshot(_logger, layerId);
            }

            return persisted;
        }

        try
        {
            return await _graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            // No activated snapshot yet (fresh DB); nothing to reconcile.
            PostgresMetadataV2StyleGraphSyncLog.NoSnapshot(_logger, layerId);
            return null;
        }
    }

    private async Task<(SyncAttemptStatus Status, int StyleCount)> TrySaveSyncedGraphAsync(
        MetadataV2GraphSnapshot snapshot,
        (int LayerId, MetadataV2Object DataResource) target,
        CancellationToken cancellationToken)
    {
        var styles = await _styleCatalog.GetStylesForLayerAsync(target.LayerId, cancellationToken).ConfigureAwait(false);
        var (updatedGraph, styleCount) = BuildUpdatedGraph(snapshot.Graph, target.DataResource, styles);
        var validation = MetadataV2GraphValidator.Validate(updatedGraph);
        if (!validation.IsValid)
        {
            PostgresMetadataV2StyleGraphSyncLog.ValidationFailed(
                _logger,
                target.LayerId,
                string.Join("; ", validation.Errors));
            return (SyncAttemptStatus.ValidationFailed, styleCount);
        }

        try
        {
            await _graphStore.SaveAsync(updatedGraph, snapshot.Etag, cancellationToken).ConfigureAwait(false);
            return (SyncAttemptStatus.Saved, styleCount);
        }
        catch (MetadataV2GraphConcurrencyException)
        {
            return (SyncAttemptStatus.Conflict, styleCount);
        }
    }

    private static (MetadataV2Graph Graph, int StyleCount) BuildUpdatedGraph(
        MetadataV2Graph graph,
        MetadataV2Object dataResource,
        IReadOnlyList<StyleCatalogRecord> styles)
    {
        var now = DateTimeOffset.UtcNow;
        var styleResources = new List<MetadataV2Object>(styles.Count);
        var styleResourceIds = new List<string>(styles.Count);
        foreach (var style in styles)
        {
            styleResources.Add(MetadataV2StyleResourceFactory.BuildStyleResource(
                style.StyleId,
                style.MapLibreStyleJson,
                style.Title,
                style.Description,
                style.DrawingInfoJson,
                style.StyleVersion,
                style.CreatedAt == default ? now : style.CreatedAt,
                style.UpdatedAt == default ? now : style.UpdatedAt));
            styleResourceIds.Add(MetadataV2StyleResourceFactory.BuildStyleResourceId(style.StyleId));
        }

        var updatedDataResource = dataResource with { StyleResourceIds = styleResourceIds };
        var resources = ReplaceAndUpsertResources(graph.Resources, updatedDataResource, styleResources);
        var updatedGraph = graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = now,
            Resources = resources
        };
        return (updatedGraph, styleResources.Count);
    }

    private static List<MetadataV2Object> ReplaceAndUpsertResources(
        IReadOnlyList<MetadataV2Object> existing,
        MetadataV2Object updatedDataResource,
        List<MetadataV2Object> styleResources)
    {
        var resources = new List<MetadataV2Object>(existing.Count + styleResources.Count);
        foreach (var resource in existing)
        {
            resources.Add(string.Equals(resource.Metadata.Id, updatedDataResource.Metadata.Id, StringComparison.Ordinal)
                ? updatedDataResource
                : resource);
        }

        foreach (var styleResource in styleResources)
        {
            var index = resources.FindIndex(r =>
                string.Equals(r.Metadata.Id, styleResource.Metadata.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                resources[index] = styleResource;
            }
            else
            {
                resources.Add(styleResource);
            }
        }

        // Prune Type=Style resources that are no longer referenced by any resource so
        // a deleted/disassociated style does not linger and trip referential checks.
        var referencedStyleIds = resources
            .SelectMany(r => r.StyleResourceIds)
            .ToHashSet(StringComparer.Ordinal);
        resources.RemoveAll(r =>
            r.Type == MetadataV2ObjectType.Style
            && !referencedStyleIds.Contains(r.Metadata.Id));
        return resources;
    }
}

internal static partial class PostgresMetadataV2StyleGraphSyncLog
{
    [LoggerMessage(EventId = 6100, Level = LogLevel.Debug,
        Message = "No activated metadata-v2 snapshot; skipping style graph sync for layer {LayerId}.")]
    public static partial void NoSnapshot(ILogger logger, int layerId);

    [LoggerMessage(EventId = 6101, Level = LogLevel.Warning,
        Message = "Style graph sync produced an invalid graph for layer {LayerId}: {Errors}")]
    public static partial void ValidationFailed(ILogger logger, int layerId, string errors);

    [LoggerMessage(EventId = 6102, Level = LogLevel.Debug,
        Message = "Synced {StyleCount} style resource(s) into the graph for layer {LayerId}.")]
    public static partial void Synced(ILogger logger, int layerId, int styleCount);
}
