// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Partial: Metadata v2 graph projection.
//
// Houses the logic that mirrors v1 honua.layers/services state into the canonical
// Metadata v2 graph (services, resources, storage bindings, publications, connections)
// and keeps refreshed layer extents in sync across both stores. Lives in its own file
// because the V2 builders + UpsertById/UpsertPublication helpers form a self-contained
// projection layer that is large, shared across the publish and extent-refresh paths,
// and easier to audit independently from the SQL-heavy persistence code.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Db.Postgres.Features.Admin;

[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
internal sealed partial class LayerPublishingStorageOptionJsonContext : JsonSerializerContext
{
}

internal sealed partial class PostgreSqlLayerPublishingService
{
    internal const int MetadataGraphConflictAttempts = 4;

    private enum MetadataGraphConflictPolicy { Retry, Reject }

    private static async Task<T> RetryMetadataGraphConflictAsync<T>(
        Func<Task<T>> mutation, MetadataGraphConflictPolicy conflictPolicy = MetadataGraphConflictPolicy.Retry)
    {
        var attempt = 1;
        while (true)
        {
            try
            {
                return await mutation().ConfigureAwait(false);
            }
            catch (MetadataV2GraphConcurrencyException) when (conflictPolicy == MetadataGraphConflictPolicy.Reject)
            {
                // A bootstrap and its first persisted snapshot can share a revision number.
                // A pinned preview must never be rebound to a different write base on retry.
                throw LayerPublicationBaseChanged.Create();
            }
            catch (MetadataV2GraphConcurrencyException) when (attempt < MetadataGraphConflictAttempts)
            {
                // The next attempt reloads the persisted graph and rebuilds the mutation.
                attempt++;
            }
        }
    }

    private static async Task RetryMetadataGraphConflictAsync(Func<Task> mutation)
    {
        var attempt = 1;
        while (true)
        {
            try
            {
                await mutation().ConfigureAwait(false);
                return;
            }
            catch (MetadataV2GraphConcurrencyException) when (attempt < MetadataGraphConflictAttempts)
            {
                // The next attempt reloads the persisted graph and rebuilds the mutation.
                attempt++;
            }
        }
    }

    private Task<MetadataV2GraphMutation> UpsertPublishedLayerMetadataV2Async(
        string serviceName,
        LayerPublishRequest request,
        int layerId,
        PublishedLayerStorage storage,
        string resourcePrimaryKeyColumn,
        string? resourceGeometryColumn,
        string geometryType,
        int srid,
        double? storageCoordinateEpoch,
        IReadOnlyList<LayerFieldInsert> fields,
        LayerDataExtent extent,
        IReadOnlyList<string> capabilities,
        PublicationScope publicationScope,
        bool requireExistingScopedService,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        Task<MetadataV2GraphMutation> Execute() => UpsertPublishedLayerMetadataV2CoreAsync(
            serviceName,
            request,
            layerId,
            storage,
            resourcePrimaryKeyColumn,
            resourceGeometryColumn,
            geometryType,
            srid,
            storageCoordinateEpoch,
            fields,
            extent,
            capabilities,
            publicationScope,
            requireExistingScopedService,
            sharedMetadataTransaction,
            cancellationToken);

        // When executing inside a shared RepeatableRead transaction, retry happens at the outer
        // transaction boundary so a fresh snapshot is taken.
        if (sharedMetadataTransaction is not null)
        {
            return Execute();
        }

        return RetryMetadataGraphConflictAsync(
            Execute,
            request.ExpectedMetadataRevision is not null
                ? MetadataGraphConflictPolicy.Reject
                : MetadataGraphConflictPolicy.Retry);
    }

    private async Task<MetadataV2GraphMutation> UpsertPublishedLayerMetadataV2CoreAsync(
        string serviceName,
        LayerPublishRequest request,
        int layerId,
        PublishedLayerStorage storage,
        string resourcePrimaryKeyColumn,
        string? resourceGeometryColumn,
        string geometryType,
        int srid,
        double? storageCoordinateEpoch,
        IReadOnlyList<LayerFieldInsert> fields,
        LayerDataExtent extent,
        IReadOnlyList<string> capabilities,
        PublicationScope publicationScope,
        bool requireExistingScopedService,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        var (graph, expectedEtag) = await LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        var writeBaseEtag = expectedEtag;
        if (expectedEtag is null && (request.ImportTarget is not null || request.ExpectedMetadataRevision is not null))
        {
            // Planned imports retain seeded services; pinned first publications also need
            // the synthesized bootstrap ETag so SaveAsync checks it under the store lock.
            var bootstrap = await _metadataGraphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            graph = bootstrap.Graph;
            expectedEtag = bootstrap.Etag;
            // Inside the shared transaction the catalog behind the bootstrap already holds this
            // publish's own rows, so its ETag cannot be checked again there. The repeatable-read
            // snapshot rejects a first snapshot another writer commits in the meantime.
            writeBaseEtag = sharedMetadataTransaction is null ? bootstrap.Etag : null;
        }
        ValidatePublicationRevision(graph, expectedEtag, request);
        // Recheck the exact persisted write base. A concurrent graph change is then protected
        // by its ETag; a rejected scope leaves the SQL layer transaction uncommitted.
        ValidatePublicationScope(graph, serviceName, publicationScope, requireExistingScopedService);
        var now = DateTimeOffset.UtcNow;
        // Managed storage belongs to the server, even when the source route has a connection ID.
        var storageConnectionId = storage.IsManagedStore ? null : request.ConnectionId;
        var graphLayerKey = BuildLayerGraphId("layer", layerId, storageConnectionId);
        var service = BuildPublishedService(graph, serviceName, srid, now);
        service = service with { Metadata = ApplyPublicationScope(service.Metadata, publicationScope) };
        var organizedGraph = PublishedImportTarget.PrepareFolder(graph, request, service.Metadata.Tenant);
        service = PublishedImportTarget.BindService(organizedGraph, service, request);
        service = PublishedServiceOrganization.Apply(organizedGraph, service, request);
        var resource = BuildPublishedResource(
            request,
            layerId,
            storageConnectionId,
            resourcePrimaryKeyColumn,
            resourceGeometryColumn,
            geometryType,
            srid,
            storage.StorageSrid,
            storageCoordinateEpoch,
            fields,
            extent,
            now);
        var binding = BuildPublishedStorageBinding(
            request,
            storage,
            new PublishedStorageBindingContext(layerId, resource.Metadata.Id, now)
            {
                TemporalColumn = ResolveTemporalColumnForPublish(request.TemporalColumn, fields)
            });
        var serviceLayerIndex = ResolvePublishedLayerIndex(
            graph, (service.Metadata.Id, serviceName, request.ServiceLayerIndex, request.PreferredServiceLayerIndex), (resource.Metadata.Id, binding.Metadata.Id));
        var layerIndexText = serviceLayerIndex.ToString(CultureInfo.InvariantCulture);
        var featurePublication = BuildPublishedPublication(
            service,
            resource,
            binding,
            layerIndexText,
            graphLayerKey,
            request.LayerName.Trim(),
            MetadataV2LayerType.EsriFeatureLayer,
            isPrimary: true,
            idPrefix: "pub",
            request.Enabled,
            now,
            capabilities);
        var stacPublication = string.IsNullOrWhiteSpace(storage.GeometryColumn) ? null : BuildPublishedPublication(
            service,
            resource,
            binding,
            layerIndexText,
            graphLayerKey,
            request.LayerName.Trim(),
            MetadataV2LayerType.StacCollection,
            isPrimary: false,
            idPrefix: "pub-stac",
            request.Enabled,
            now);
        var connection = BuildPublishedConnection(storageConnectionId, now);
        if (connection is not null)
        {
            connection = connection with
            {
                Metadata = PreserveDependencyMetadata(
                    graph.Connections.FirstOrDefault(candidate => candidate.Metadata.Id == connection.Metadata.Id)?.Metadata,
                    connection.Metadata,
                    publicationScope)
            };
        }
        resource = resource with { Metadata = ApplyPublicationScope(resource.Metadata, publicationScope) };
        binding = binding with { Metadata = ApplyPublicationScope(binding.Metadata, publicationScope) };
        featurePublication = featurePublication with { Metadata = ApplyPublicationScope(featurePublication.Metadata, publicationScope) };
        if (stacPublication is not null)
        {
            stacPublication = stacPublication with { Metadata = ApplyPublicationScope(stacPublication.Metadata, publicationScope) };
        }
        service = service with
        {
            PublicationIds = service.PublicationIds
                .Append(featurePublication.Metadata.Id)
                .Concat(stacPublication is null ? [] : new[] { stacPublication.Metadata.Id })
                .Distinct(StringComparer.Ordinal)
                .ToArray()
        };

        // ADR-0048 Phase 2: project the independent style catalog into the
        // canonical graph. Emit a Type=Style resource per associated catalog style and
        // point the data resource's StyleResourceIds at them ([0] = primary), so the
        // FeatureServer/MapServer StyleResourceIds read path lights up with real data
        // and one style can be shared by many resources.
        var (styleResources, styleResourceIds) =
            await BuildStyleResourcesForLayerAsync(layerId, now, cancellationToken).ConfigureAwait(false);
        if (styleResourceIds.Count > 0)
        {
            resource = resource with { StyleResourceIds = styleResourceIds };
        }

        var resourcesWithStyles = UpsertById(graph.Resources, resource, static item => item.Metadata.Id);
        // codeql[cs/linq/missed-select]: folds each style into the graph with UpsertById and preserved dependency metadata
        foreach (var styleResource in styleResources)
        {
            var scopedStyle = styleResource with
            {
                Metadata = PreserveDependencyMetadata(
                    graph.Resources.FirstOrDefault(candidate => candidate.Metadata.Id == styleResource.Metadata.Id)?.Metadata,
                    styleResource.Metadata,
                    publicationScope)
            };
            resourcesWithStyles = UpsertById(resourcesWithStyles, scopedStyle, static item => item.Metadata.Id);
        }

        var updatedGraph = graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = now,
            Folders = organizedGraph.Folders,
            Services = UpsertById(graph.Services, service, static item => item.Metadata.Id),
            Resources = resourcesWithStyles,
            StorageBindings = UpsertById(graph.StorageBindings, binding, static item => item.Metadata.Id),
            Publications = stacPublication is null
                ? UpsertPublication(graph.Publications, featurePublication)
                : UpsertPublication(
                UpsertPublication(graph.Publications, featurePublication),
                stacPublication),
            Connections = connection is null
                ? graph.Connections
                : UpsertById(graph.Connections, connection, static item => item.Metadata.Id)
        };

        var validation = MetadataV2GraphValidator.Validate(updatedGraph);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(
                $"Published layer metadata v2 graph is invalid: {string.Join("; ", validation.Errors)}");
        }

        var mutation = await PersistMetadataV2MutationAsync(
                new MetadataV2GraphChange(graph, updatedGraph, writeBaseEtag),
                sharedMetadataTransaction,
                cancellationToken)
            .ConfigureAwait(false);
        return mutation with { ServiceLayerIndex = serviceLayerIndex };
    }

    internal sealed record LinkedLayerChange(string ServiceName, PublishedLayerSummary Layer, LayerStorageScope StorageScope);

    private Task<MetadataV2GraphMutation> UpsertLinkedLayerMetadataV2Async(
        LinkedLayerChange change,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
        => RetryMetadataGraphConflictAsync(() => UpsertLinkedLayerMetadataV2CoreAsync(
            change,
            sharedMetadataTransaction,
            cancellationToken));

    private async Task<MetadataV2GraphMutation> UpsertLinkedLayerMetadataV2CoreAsync(
        LinkedLayerChange change,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        var (serviceName, layer, storageScope) = change;
        var (graph, expectedEtag) = await LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        var updatedGraph = BuildLinkedLayerMetadataV2Graph(
            graph,
            serviceName,
            layer.StorageLayerId,
            layer.LayerName,
            layer.Srid,
            DateTimeOffset.UtcNow,
            layer.Enabled, storageScope);

        var validation = MetadataV2GraphValidator.Validate(updatedGraph);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(
                $"Linked layer metadata v2 graph is invalid: {string.Join("; ", validation.Errors)}");
        }

        var mutation = await PersistMetadataV2MutationAsync(
                new MetadataV2GraphChange(graph, updatedGraph, expectedEtag),
                sharedMetadataTransaction,
                cancellationToken)
            .ConfigureAwait(false);
        return mutation with
        {
            ServiceLayerIndex = FindLinkedServiceLayerIndex(updatedGraph, serviceName, layer.StorageLayerId)
        };
    }

    internal sealed record LayerLifecycleChange(HashSet<int> LayerIds, bool Enabled, LayerStorageScope? StorageScope)
    {
        public string? ServiceName { get; init; }
    }

    private async Task<MetadataV2GraphMutation?> ApplyLayerLifecycleAsync(
        NpgsqlTransaction transaction,
        LayerLifecycleChange change,
        CancellationToken cancellationToken)
    {
        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        var metadataMutation = await UpdateLayerLifecycleMetadataV2Async(change, sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        var graph = metadataMutation?.PersistedGraph
                    ?? (await LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction, cancellationToken).ConfigureAwait(false)).Graph;
        await WriteLayersEnabledFromGraphAsync(new LayerEnabledWrite(transaction, change, graph), cancellationToken)
            .ConfigureAwait(false);
        return metadataMutation;
    }

    private Task<MetadataV2GraphMutation?> UpdateLayerLifecycleMetadataV2Async(
        LayerLifecycleChange change,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
        => RetryMetadataGraphConflictAsync(() => UpdateLayerLifecycleMetadataV2CoreAsync(
            change,
            sharedMetadataTransaction,
            cancellationToken));

    private async Task<MetadataV2GraphMutation?> UpdateLayerLifecycleMetadataV2CoreAsync(
        LayerLifecycleChange change,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        if (change.LayerIds.Count == 0)
        {
            return null;
        }

        var (graph, expectedEtag) = await LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        ValidateTenantAccess(graph, serviceName: null, change.LayerIds, _tenantContext?.TenantId, change.StorageScope);
        var updatedGraph = BuildLayerEnabledMetadataV2Graph(graph, change, DateTimeOffset.UtcNow);
        if (ReferenceEquals(updatedGraph, graph))
        {
            return null;
        }

        var validation = MetadataV2GraphValidator.Validate(updatedGraph);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(
                $"Layer lifecycle metadata v2 graph is invalid: {string.Join("; ", validation.Errors)}");
        }

        return await PersistMetadataV2MutationAsync(
                new MetadataV2GraphChange(graph, updatedGraph, expectedEtag),
                sharedMetadataTransaction,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal sealed record MetadataV2GraphChange(MetadataV2Graph Previous, MetadataV2Graph Updated, string? ExpectedEtag);

    private async Task<MetadataV2GraphMutation> PersistMetadataV2MutationAsync(
        MetadataV2GraphChange change,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        var (previousGraph, updatedGraph, expectedEtag) = change;
        if (sharedMetadataTransaction is not null && _transactionalMetadataGraphStore is not null)
        {
            var staged = await _transactionalMetadataGraphStore
                .SaveInTransactionAsync(sharedMetadataTransaction, new Features.Metadata.MetadataV2GraphWrite(updatedGraph, expectedEtag), cancellationToken)
                .ConfigureAwait(false);
            return new MetadataV2GraphMutation(previousGraph, staged.Graph, staged.Etag)
            {
                PendingCommitSnapshot = staged
            };
        }

        var persisted = await _metadataGraphStore
            .SaveAsync(updatedGraph, expectedEtag, cancellationToken)
            .ConfigureAwait(false);
        return new MetadataV2GraphMutation(previousGraph, persisted.Graph, persisted.Etag);
    }

    // The layer rows and the metadata graph commit in one transaction or not at all. The PostgreSQL
    // graph store joins this transaction; when it writes to another database it cannot, so the change
    // is refused before anything is written. A store with no database of its own (an in-memory host
    // catalog) has no transaction to join and saves through its own SaveAsync.
    private async Task<NpgsqlTransaction?> TryResolveSharedMetadataTransactionAsync(
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (_transactionalMetadataGraphStore is null)
        {
            return null;
        }

        if (!await _transactionalMetadataGraphStore
                .CanParticipateInTransactionAsync(transaction, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "The layer catalog and the metadata catalog must be in the same database.");
        }

        return transaction;
    }

    private Task NotifyMetadataTransactionCommittedAsync(
        MetadataV2GraphMutation? mutation,
        CancellationToken cancellationToken)
        => NotifyMetadataTransactionCommittedAsync(mutation?.PendingCommitSnapshot, cancellationToken);

    private async Task NotifyMetadataTransactionCommittedAsync(
        MetadataV2GraphSnapshot? committedSnapshot,
        CancellationToken cancellationToken)
    {
        if (committedSnapshot is not null && _transactionalMetadataGraphStore is not null)
        {
            await _transactionalMetadataGraphStore
                .NotifyTransactionCommittedAsync(committedSnapshot, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // A link reuses an existing resource, so it is primary only when nothing else is. The
    // resource's first primary publication stays its canonical service, and writes through
    // the linked publication must also satisfy that service's data-editor grant.
    private static bool HasPrimaryPublication(MetadataV2Graph graph, string resourceId)
        => PrimaryPublications(graph, resourceId).Any();

    // Deterministic survivor when a legacy graph holds several primaries for one resource:
    // the oldest by creation time (undated last), then by publication id.
    private static bool IsEarliestPrimaryPublication(MetadataV2Graph graph, MetadataV2Layer publication)
        => PrimaryPublications(graph, publication.ResourceId)
            .OrderBy(candidate => candidate.Metadata.CreatedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(candidate => candidate.Metadata.Id, StringComparer.Ordinal)
            .Select(candidate => candidate.Metadata.Id)
            .FirstOrDefault() is { } earliestId
           && string.Equals(earliestId, publication.Metadata.Id, StringComparison.Ordinal);

    private static IEnumerable<MetadataV2Layer> PrimaryPublications(MetadataV2Graph graph, string resourceId)
        => graph.Publications.Where(publication =>
            publication.IsPrimary &&
            string.Equals(publication.ResourceId, resourceId, StringComparison.Ordinal));

    internal static MetadataV2Graph BuildLinkedLayerMetadataV2Graph(
        MetadataV2Graph graph,
        string serviceName,
        int layerId,
        string layerName,
        int srid,
        DateTimeOffset now,
        bool enabled = true, LayerStorageScope? storageScope = null)
    {
        ValidateLegacyLinkScope(graph, serviceName, layerId, storageScope);
        var storageLayerBindings = graph.StorageBindings
            .Where(candidate => candidate.StorageLayerId == layerId && BindingMatchesStorageScope(candidate, storageScope))
            .ToArray();
        var canonicalBindingId = BuildStorageBindingId(layerId,
            storageScope?.ManagedLayerIds?.Contains(layerId) == true ? null : storageScope?.ConnectionId);
        var binding = storageLayerBindings.FirstOrDefault(candidate =>
            string.Equals(candidate.Metadata.Id, canonicalBindingId, StringComparison.Ordinal));
        if (binding is null && storageLayerBindings.Length > 1)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Conflict,
                $"Layer {layerId} has multiple legacy storage bindings and no canonical '{canonicalBindingId}' binding.",
                layerId);
        }

        binding ??= storageLayerBindings.SingleOrDefault();
        var resource = binding is null
            ? null
            : graph.Resources.FirstOrDefault(candidate =>
                string.Equals(candidate.Metadata.Id, binding.ResourceId, StringComparison.Ordinal));
        if (binding is null)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Conflict,
                $"Layer {layerId} is absent from the canonical metadata graph and cannot be linked to service '{serviceName}'.",
                layerId);
        }

        if (resource is null)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Conflict,
                $"Layer {layerId} references missing canonical resource '{binding.ResourceId}' and cannot be linked to service '{serviceName}'.",
                layerId);
        }

        var readyStatus = LayerReadyStatus(enabled, now);
        var service = ResolveUniquePublishedFeatureService(graph, serviceName, layerId);
        service ??= BuildPublishedService(graph, serviceName, srid, now);
        var existingFeaturePublication = graph.Publications.FirstOrDefault(publication =>
            string.Equals(publication.ServiceId, service.Metadata.Id, StringComparison.Ordinal) &&
            string.Equals(publication.ResourceId, resource.Metadata.Id, StringComparison.Ordinal) &&
            string.Equals(publication.StorageBindingId, binding.Metadata.Id, StringComparison.Ordinal) &&
            publication.PublicationType == MetadataV2LayerType.EsriFeatureLayer);
        MetadataV2Layer featurePublication;
        if (existingFeaturePublication is not null)
        {
            featurePublication = existingFeaturePublication with
            {
                Status = WithReadyStatus(existingFeaturePublication.Status, readyStatus),
                // Re-linking repairs a graph written before links became secondary: only the
                // resource's earliest primary publication keeps the canonical role.
                IsPrimary = existingFeaturePublication.IsPrimary &&
                            IsEarliestPrimaryPublication(graph, existingFeaturePublication)
            };
        }
        else
        {
            var serviceLayerIndex = ResolvePublishedLayerIndex(
                graph, (service.Metadata.Id, serviceName, null, null), (resource.Metadata.Id, binding.Metadata.Id));
            var layerIndexText = serviceLayerIndex.ToString(CultureInfo.InvariantCulture);
            featurePublication = BuildPublishedPublication(
                service,
                resource,
                binding,
                layerIndexText,
                BuildLayerGraphId("layer", layerId, storageScope?.ManagedLayerIds?.Contains(layerId) == true ? null : storageScope?.ConnectionId),
                layerName,
                MetadataV2LayerType.EsriFeatureLayer,
                isPrimary: !HasPrimaryPublication(graph, resource.Metadata.Id),
                idPrefix: "pub",
                enabled,
                now);
        }
        service = service with
        {
            PublicationIds = service.PublicationIds
                .Append(featurePublication.Metadata.Id)
                .Distinct(StringComparer.Ordinal)
                .ToArray()
        };
        var bindingLookup = PublicationBindingLookup.For(graph);
        var targetServiceId = service.Metadata.Id;
        var bindingId = binding.Metadata.Id;
        var publications = UpsertPublication(
            graph.Publications
                .Select(publication =>
                    string.Equals(publication.ServiceId, targetServiceId, StringComparison.Ordinal) &&
                    string.Equals(bindingLookup.Resolve(publication), bindingId, StringComparison.Ordinal)
                        ? publication with { Status = WithReadyStatus(publication.Status, readyStatus) }
                        : publication)
                .ToArray(),
            featurePublication);
        binding = binding with
        {
            Status = WithReadyStatus(binding.Status, readyStatus with
            {
                Lifecycle = DeriveBindingLifecycleFromPublications(publications, bindingId, bindingLookup)
                            ?? readyStatus.Lifecycle
            })
        };
        var storageBindings = UpsertById(
            graph.StorageBindings,
            binding,
            static item => item.Metadata.Id);
        resource = resource with
        {
            Status = WithReadyStatus(resource.Status, readyStatus with
            {
                Lifecycle = DeriveResourceLifecycleFromBindings(storageBindings, resource.Metadata.Id)
            }),
        };

        return graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = now,
            Services = UpsertById(graph.Services, service, static item => item.Metadata.Id),
            Resources = UpsertById(graph.Resources, resource, static item => item.Metadata.Id),
            StorageBindings = storageBindings,
            Publications = publications
        };
    }

    internal static MetadataV2Graph BuildLayerEnabledMetadataV2Graph(
        MetadataV2Graph graph,
        HashSet<int> layerIds,
        bool enabled,
        DateTimeOffset now, LayerStorageScope? storageScope = null)
        => BuildLayerEnabledMetadataV2Graph(graph, new LayerLifecycleChange(layerIds, enabled, storageScope), now);

    // A service-scoped change retires or restores only that service's publications; the binding
    // and resource stay live while any other service still publishes them.
    internal static MetadataV2Graph BuildLayerEnabledMetadataV2Graph(
        MetadataV2Graph graph,
        LayerLifecycleChange change,
        DateTimeOffset now)
    {
        var affectedBindingIds = graph.StorageBindings
            .Where(binding => binding.StorageLayerId is { } storageLayerId &&
                              change.LayerIds.Contains(storageLayerId) &&
                              BindingMatchesStorageScope(binding, change.StorageScope))
            .Select(binding => binding.Metadata.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (affectedBindingIds.Count == 0)
        {
            return graph;
        }

        var targetServiceIds = change.ServiceName is null
            ? null
            : ResolveLifecycleServiceIds(graph, change.ServiceName);
        var readyStatus = LayerReadyStatus(change.Enabled, now);
        var bindingLookup = PublicationBindingLookup.For(graph);
        var publicationChanged = false;
        var publications = graph.Publications
            .Select(publication =>
            {
                var storageBindingId = bindingLookup.Resolve(publication);
                if (storageBindingId is null || !affectedBindingIds.Contains(storageBindingId) ||
                    targetServiceIds?.Contains(publication.ServiceId) == false)
                {
                    return publication;
                }

                publicationChanged = true;
                return publication with { Status = WithReadyStatus(publication.Status, readyStatus) };
            })
            .ToArray();
        if (targetServiceIds is not null && !publicationChanged)
        {
            return graph;
        }

        var storageBindings = graph.StorageBindings
            .Select(binding => affectedBindingIds.Contains(binding.Metadata.Id)
                ? binding with
                {
                    Status = WithReadyStatus(binding.Status, readyStatus with
                    {
                        Lifecycle = DeriveBindingLifecycleFromPublications(
                            publications, binding.Metadata.Id, bindingLookup) ?? readyStatus.Lifecycle
                    })
                }
                : binding)
            .ToArray();
        var affectedResourceIds = storageBindings
            .Where(binding => affectedBindingIds.Contains(binding.Metadata.Id))
            .Select(binding => binding.ResourceId)
            .ToHashSet(StringComparer.Ordinal);
        var resources = graph.Resources
            .Select(resource => affectedResourceIds.Contains(resource.Metadata.Id)
                ? resource with
                {
                    Status = WithReadyStatus(resource.Status, readyStatus with
                    {
                        Lifecycle = DeriveResourceLifecycleFromBindings(storageBindings, resource.Metadata.Id)
                    })
                }
                : resource)
            .ToArray();

        return graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = now,
            StorageBindings = storageBindings,
            Resources = resources,
            Publications = publications,
        };
    }

    // The service the admin surface addresses: the unique FeatureServer service of that name or ID, else every
    // service carrying the name.
    private static HashSet<string> ResolveLifecycleServiceIds(MetadataV2Graph graph, string serviceName)
    {
        if (ResolveUniquePublishedFeatureService(graph, serviceName, layerId: null) is { } featureService)
        {
            return new HashSet<string>(StringComparer.Ordinal) { featureService.Metadata.Id };
        }

        return graph.Services
            .Where(service =>
                string.Equals(service.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(service.Metadata.Id, serviceName, StringComparison.Ordinal))
            .Select(service => service.Metadata.Id)
            .ToHashSet(StringComparer.Ordinal);
    }

    // Resolves a publication's storage binding the way routing does: explicit binding, then the resource's
    // primary binding, then the resource's first binding.
    private sealed record PublicationBindingLookup(
        IReadOnlyDictionary<string, MetadataV2Object> ResourcesById,
        IReadOnlyDictionary<string, string> FirstBindingIdByResource)
    {
        public static PublicationBindingLookup For(MetadataV2Graph graph)
        {
            var firstBindingIdByResource = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var binding in graph.StorageBindings)
            {
                firstBindingIdByResource.TryAdd(binding.ResourceId, binding.Metadata.Id);
            }

            return new PublicationBindingLookup(
                graph.Resources.ToDictionary(resource => resource.Metadata.Id, StringComparer.Ordinal),
                firstBindingIdByResource);
        }

        public string? Resolve(MetadataV2Layer publication)
        {
            if (!string.IsNullOrEmpty(publication.StorageBindingId))
            {
                return publication.StorageBindingId;
            }

            if (!ResourcesById.TryGetValue(publication.ResourceId, out var resource))
            {
                return null;
            }

            return !string.IsNullOrEmpty(resource.PrimaryStorageBindingId)
                ? resource.PrimaryStorageBindingId
                : FirstBindingIdByResource.GetValueOrDefault(resource.Metadata.Id);
        }
    }

    private static MetadataV2LifecycleStatus? DeriveBindingLifecycleFromPublications(
        IEnumerable<MetadataV2Layer> publications,
        string bindingId,
        PublicationBindingLookup bindingLookup)
    {
        var lifecycles = publications
            .Where(publication => string.Equals(bindingLookup.Resolve(publication), bindingId, StringComparison.Ordinal))
            .Select(publication => publication.Status.Lifecycle)
            .ToHashSet();
        return lifecycles.Count == 0 ? null : MostLiveLifecycle(lifecycles);
    }

    private static MetadataV2Service? ResolveUniquePublishedFeatureService(
        MetadataV2Graph graph,
        string serviceName,
        int? layerId)
    {
        var matchingServices = graph.Services
            .Where(candidate =>
                string.Equals(candidate.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.Metadata.Id, serviceName, StringComparison.Ordinal))
            .ToArray();
        var exactIdService = matchingServices.FirstOrDefault(candidate =>
            string.Equals(candidate.Metadata.Id, serviceName, StringComparison.Ordinal));
        if (exactIdService is not null)
        {
            if (!IsFeatureServerService(graph, exactIdService) ||
                !MetadataV2ServiceProtocols.IsProtocolEnabled(
                    exactIdService,
                    MetadataV2ServiceProtocols.FeatureServer))
            {
                throw new LayerPublishingException(
                    LayerPublishingErrorKind.Conflict,
                    $"Service '{serviceName}' does not resolve to one unique Esri FeatureServer service.",
                    layerId);
            }

            return exactIdService;
        }

        var matchingFeatureServices = matchingServices
            .Where(candidate => IsFeatureServerService(graph, candidate))
            .ToArray();

        var protocolEnabledServices = matchingFeatureServices
            .Where(candidate => MetadataV2ServiceProtocols.IsProtocolEnabled(
                candidate,
                MetadataV2ServiceProtocols.FeatureServer))
            .ToArray();
        // Protocol-disabled compatibility candidates can retain FeatureServer-shaped
        // publications. Exclude them from name-based resolution even when none remain,
        // so graph mutation and governance hydration match runtime routing.
        matchingFeatureServices = protocolEnabledServices;

        MetadataV2Service? service = null;
        if (matchingFeatureServices.Length > 1)
        {
            var snapshot = new MetadataV2GraphSnapshot(graph, "\"admin-resolution\"", DateTimeOffset.UtcNow);
            var preferredFeatureServices = matchingFeatureServices
                .Where(candidate => graph.Publications.Any(publication =>
                    string.Equals(publication.ServiceId, candidate.Metadata.Id, StringComparison.Ordinal) &&
                    MetadataV2ServiceProtocols.IsPreferredPublicationType(
                        MetadataV2ServiceProtocols.FeatureServer,
                        publication.PublicationType) &&
                    snapshot.IsRoutable(publication)))
                .ToArray();
            service = preferredFeatureServices.Length == 1 ? preferredFeatureServices[0] : null;
        }

        service ??= matchingFeatureServices.Length == 1 ? matchingFeatureServices[0] : null;
        if (service is null && matchingServices.Length > 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Conflict,
                $"Service '{serviceName}' does not resolve to one unique Esri FeatureServer service.",
                layerId);
        }

        return service;
    }

    private static bool IsFeatureServerService(MetadataV2Graph graph, MetadataV2Service service)
        => service.ServiceType == MetadataV2ServiceType.EsriFeatureService ||
           service.Protocols.Contains(MetadataV2ServiceProtocols.FeatureServer, StringComparer.OrdinalIgnoreCase) ||
           graph.Publications.Any(publication =>
               string.Equals(publication.ServiceId, service.Metadata.Id, StringComparison.Ordinal) &&
               publication.PublicationType == MetadataV2LayerType.EsriFeatureLayer);

    // Loads the active Metadata v2 graph for mutation, tolerating a fresh-DB
    // container where no snapshot has been activated yet (e.g. migration 031 ran
    // but the compat/bootstrap compile has not). In that case we start from an
    // empty graph and force the first write (null expectedEtag) instead of 500ing
    // the admin layer-publish path.
    //
    // This deliberately reads only the persisted snapshot via the write-base reader,
    // NOT GetCurrentAsync. GetCurrentAsync synthesizes a graph from the V1 catalog when
    // no snapshot is activated; building a publish on top of that
    // synthesized-but-never-persisted base makes SaveAsync's reconciliation fail, so
    // every AutoPublish import would report "publishing did not complete".
    private Task<(MetadataV2Graph Graph, string? ExpectedEtag)> LoadCurrentOrEmptyGraphAsync(
        CancellationToken cancellationToken)
        => LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction: null, cancellationToken);

    private async Task<(MetadataV2Graph Graph, string? ExpectedEtag)> LoadCurrentOrEmptyGraphAsync(
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        if (sharedMetadataTransaction is not null && _transactionalMetadataGraphStore is not null)
        {
            var persisted = await _transactionalMetadataGraphStore
                .TryGetPersistedCurrentAsync(sharedMetadataTransaction, cancellationToken)
                .ConfigureAwait(false);
            return persisted is null
                ? (new MetadataV2Graph(), null)
                : (persisted.Graph, persisted.Etag);
        }

        if (_metadataWriteBaseReader is not null)
        {
            var persisted = await _metadataWriteBaseReader
                .TryGetPersistedCurrentAsync(cancellationToken)
                .ConfigureAwait(false);
            return persisted is null
                ? (new MetadataV2Graph(), null)
                : (persisted.Graph, persisted.Etag);
        }

        // Test doubles that do not implement the write-base seam: preserve the legacy
        // throw-on-missing behavior (start empty + force first write).
        try
        {
            var snapshot = await _metadataGraphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            return (snapshot.Graph, snapshot.Etag);
        }
        catch (InvalidOperationException)
        {
            return (new MetadataV2Graph(), null);
        }
    }

    private sealed record ExtentRefreshChange(Dictionary<int, LayerExtentInsert?> Extents, LayerStorageScope StorageScope)
    {
        public Action<MetadataV2Graph>? VerifyAccess { get; init; }

        public LayerTimeSource? TimeSource { get; init; }
    }

    private Task<MetadataV2GraphSnapshot?> SyncRefreshedExtentsIntoV2GraphAsync(
        ExtentRefreshChange change,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
        => RetryMetadataGraphConflictAsync(() => SyncRefreshedExtentsIntoV2GraphCoreAsync(
            change,
            sharedMetadataTransaction,
            cancellationToken));

    private async Task<MetadataV2GraphSnapshot?> SyncRefreshedExtentsIntoV2GraphCoreAsync(
        ExtentRefreshChange change,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        if (change.Extents.Count == 0)
        {
            return null;
        }

        var snapshot = await LoadExtentWriteBaseAsync(sharedMetadataTransaction, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return null;
        }

        var graph = snapshot.Graph;
        change.VerifyAccess?.Invoke(graph);
        var extentByResourceId = await MapRefreshedExtentsToResourcesAsync(graph, change, cancellationToken).ConfigureAwait(false);
        RemoveUnchangedExtents(graph, extentByResourceId);
        if (extentByResourceId.Count == 0)
        {
            return null;
        }

        var mutation = await PersistMetadataV2MutationAsync(
                new MetadataV2GraphChange(graph, WithRefreshedExtents(graph, extentByResourceId), snapshot.Etag),
                sharedMetadataTransaction,
                cancellationToken)
            .ConfigureAwait(false);
        return mutation.PendingCommitSnapshot;
    }

    // Extent refresh mutates the current graph and saves it, so it reads the persisted snapshot only
    // (same rationale as LoadCurrentOrEmptyGraphAsync): a synthesized V1-compat graph is never
    // persisted. With no activated snapshot there is nothing to update, since extents are served
    // straight from the V1 catalog.
    private async Task<MetadataV2GraphSnapshot?> LoadExtentWriteBaseAsync(
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        if (sharedMetadataTransaction is not null && _transactionalMetadataGraphStore is not null)
        {
            return await _transactionalMetadataGraphStore
                .TryGetPersistedCurrentAsync(sharedMetadataTransaction, cancellationToken)
                .ConfigureAwait(false);
        }

        if (_metadataWriteBaseReader is not null)
        {
            return await _metadataWriteBaseReader.TryGetPersistedCurrentAsync(cancellationToken).ConfigureAwait(false);
        }

        return await _metadataGraphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
    }

    // Extents follow the physical storage handle, not a protocol's route index.
    private async Task<Dictionary<string, LayerDataExtent>> MapRefreshedExtentsToResourcesAsync(
        MetadataV2Graph graph,
        ExtentRefreshChange change,
        CancellationToken cancellationToken)
    {
        var resourcesById = graph.Resources
            .DistinctBy(resource => resource.Metadata.Id, StringComparer.Ordinal)
            .ToDictionary(resource => resource.Metadata.Id, StringComparer.Ordinal);
        var extentByResourceId = new Dictionary<string, LayerDataExtent>(StringComparer.Ordinal);
        // codeql[cs/linq/missed-where]: records each affected resource id with its refreshed extent
        foreach (var binding in graph.StorageBindings.Where(binding => BindingMatchesStorageScope(binding, change.StorageScope)))
        {
            if (binding.StorageLayerId is { } layerId && change.Extents.TryGetValue(layerId, out var extent) &&
                resourcesById.TryGetValue(binding.ResourceId, out var resource))
            {
                var timeSpan = await RefreshedTimeSpanAsync(
                    change.TimeSource, new RefreshedResourceBinding(resource, binding, layerId), cancellationToken).ConfigureAwait(false);
                extentByResourceId[binding.ResourceId] = new LayerDataExtent(extent, timeSpan);
            }
        }

        return extentByResourceId;
    }

    private static void RemoveUnchangedExtents(MetadataV2Graph graph, Dictionary<string, LayerDataExtent> extentByResourceId)
    {
        foreach (var resource in graph.Resources)
        {
            if (extentByResourceId.TryGetValue(resource.Metadata.Id, out var extent)
                && SameBbox(resource.Spatial?.Bbox, ToBbox(extent.Spatial))
                && SameTimeSpan(resource.Temporal?.Extent, extent.Temporal))
            {
                extentByResourceId.Remove(resource.Metadata.Id);
            }
        }
    }

    private static bool SameBbox(MetadataV2Bbox? stored, MetadataV2Bbox? refreshed)
        => stored is null || refreshed is null
            ? stored is null && refreshed is null
            : (stored.West, stored.South, stored.East, stored.North).Equals((refreshed.West, refreshed.South, refreshed.East, refreshed.North));

    private static MetadataV2Graph WithRefreshedExtents(
        MetadataV2Graph graph,
        Dictionary<string, LayerDataExtent> extentByResourceId)
    {
        // A changed extent changes the dataset's description, so its metadata date moves for harvesters.
        var refreshedAt = DateTimeOffset.UtcNow;
        var updatedResources = graph.Resources
            .Select(resource => extentByResourceId.TryGetValue(resource.Metadata.Id, out var extent)
                ? resource with
                {
                    Metadata = resource.Metadata with { UpdatedAt = refreshedAt },
                    Spatial = (resource.Spatial ?? new MetadataV2ObjectSpatial()) with { Bbox = ToBbox(extent.Spatial) },
                    Temporal = WithTimeSpan(resource.Temporal, extent.Temporal),
                }
                : resource)
            .ToArray();
        return graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = refreshedAt,
            Resources = updatedResources,
        };
    }

    private static MetadataV2Bbox? ToBbox(LayerExtentInsert? extent)
        => extent is null
            ? null
            : new MetadataV2Bbox { West = extent.MinX, South = extent.MinY, East = extent.MaxX, North = extent.MaxY };

    internal static MetadataV2Service BuildPublishedService(
        MetadataV2Graph graph,
        string serviceName,
        int srid,
        DateTimeOffset now)
    {
        var existing = graph.Services.FirstOrDefault(service =>
            string.Equals(service.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(service.Metadata.Id, serviceName, StringComparison.Ordinal));

        // Hoist to a local so every access below narrows through the same null check
        // instead of repeating `existing?.Metadata` (which CodeQL cannot correlate with
        // the later null-forgiving access to `existing!.Metadata`).
        var existingMetadata = existing?.Metadata;
        var publicName = existing?.EffectivePublicName ?? serviceName;
        var serviceId = existingMetadata?.Id ?? BuildNewPublishedServiceId(graph, serviceName);
        var metadata = (existingMetadata ?? new MetadataV2ObjectMetadata()) with
        {
            Id = serviceId,
            Name = existingMetadata is not null && !string.IsNullOrWhiteSpace(existingMetadata.Name)
                ? existingMetadata.Name
                : serviceName,
            Title = existingMetadata?.Title ?? publicName,
            Description = existingMetadata?.Description ?? $"Honua service '{publicName}'",
            CreatedAt = existingMetadata?.CreatedAt ?? now,
            UpdatedAt = now
        };

        if (existing is not null)
        {
            // Publishing a layer into an existing service only adds a publication. The
            // operator-owned service configuration (protocol restrictions, lifecycle
            // status, route, type, output CRS) must survive; rebuilding it from defaults
            // would silently re-enable closed protocols and restart stopped services.
            return existing with
            {
                Metadata = metadata,
                Route = string.IsNullOrWhiteSpace(existing.Route)
                    ? $"/rest/services/{Uri.EscapeDataString(publicName)}/FeatureServer"
                    : existing.Route,
                SpatialReference = existing.SpatialReference ?? CreateSpatialReference(srid),
            };
        }

        return new MetadataV2Service
        {
            Metadata = metadata,
            ServiceType = MetadataV2ServiceType.EsriFeatureService,
            Route = $"/rest/services/{serviceName}/FeatureServer",
            Protocols = MetadataV2ServiceProtocols.All,
            SpatialReference = CreateSpatialReference(srid),
            Status = ActiveReadyStatus(now)
        };
    }

    private static string BuildNewPublishedServiceId(MetadataV2Graph graph, string serviceName)
    {
        var trimmed = serviceName.Trim();
        if (!trimmed.Any(static ch => char.IsLetterOrDigit(ch)))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Service name must contain at least one letter or digit.");
        }

        // The id is derived from a lossy sanitisation ("Roads A" and "Roads-A" both map to
        // "svc-publish-Roads-A"). A new service must never take over another service's id:
        // UpsertById would replace that record wholesale (access policy, settings, name).
        var serviceId = $"svc-publish-{SanitizeMetadataId(trimmed)}";
        var colliding = graph.Services.FirstOrDefault(service =>
            string.Equals(service.Metadata.Id, serviceId, StringComparison.Ordinal));
        if (colliding is not null)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Conflict,
                $"Service name '{trimmed}' conflicts with existing service '{colliding.Metadata.Name}'; choose a distinct service name.");
        }

        return serviceId;
    }

    private static MetadataV2Object BuildPublishedResource(
        LayerPublishRequest request,
        int layerId,
        Guid? connectionId,
        string primaryKeyColumn,
        string? geometryColumn,
        string geometryType,
        int srid,
        int storageSrid,
        double? storageCoordinateEpoch,
        IReadOnlyList<LayerFieldInsert> fields,
        LayerDataExtent extent,
        DateTimeOffset now)
    {
        var bindingId = BuildStorageBindingId(layerId, connectionId);
        return new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = BuildResourceId(layerId, connectionId),
                Name = request.LayerName.Trim(),
                Title = request.LayerName.Trim(),
                Description = request.Description,
                License = request.SourceGovernance?.License,
                Attribution = request.SourceGovernance?.Attribution,
                Publisher = request.SourceGovernance?.Publisher,
                Links = request.SourceGovernance?.ToMetadataLinks() ?? [],
                CreatedAt = now,
                UpdatedAt = now
            },
            Type = string.IsNullOrWhiteSpace(geometryColumn) ? MetadataV2ObjectType.Table : MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = [bindingId],
            PrimaryStorageBindingId = bindingId,
            SchemaFields = fields
                .Select(field =>
                {
                    var mapped = MapLayerFieldToMetadataV2(field, primaryKeyColumn, geometryColumn);
                    return request.CreateEditableCopy &&
                        (field.Name.Equals(primaryKeyColumn, StringComparison.OrdinalIgnoreCase) || field.Name == ManagedSourceIdField)
                        ? mapped with { Editable = false }
                        : mapped;
                })
                .ToArray(),
            Spatial = string.IsNullOrWhiteSpace(geometryColumn) ? null : new MetadataV2ObjectSpatial
            {
                SpatialReference = CreateSpatialReference(srid),
                GeometryType = MapMetadataV2GeometryType(geometryType),
                Bbox = extent.Spatial is { } spatial && spatial.Srid == srid ? ToBbox(spatial) : null,
                PrimaryGeometryField = geometryColumn,
                StorageCrs = CreateSpatialReference(storageSrid),
                StorageCrsCoordinateEpoch = storageCoordinateEpoch
            },
            Display = new MetadataV2ObjectDisplay
            {
                DisplayField = fields
                    .FirstOrDefault(field =>
                        field.Type != MetadataV2FieldType.Geometry &&
                        !string.Equals(field.Name, primaryKeyColumn, StringComparison.OrdinalIgnoreCase))
                    ?.Name,
                Queryable = true,
                DefaultVisibility = request.Enabled,
                HasZ = request.HasZ,
                HasM = request.HasM
            },
            // Carry the captured Esri subtypes into the canonical graph so they survive
            // the compat-compile snapshot and are served on the FeatureServer layer
            // metadata (subtypeField / subtypes / defaultSubtypeCode).
            Subtypes = ResolveSubtypesForPublish(request.Subtypes, fields),
            Editing = ResolveEditingForPublish(request, fields),
            // Carry the captured Esri attribute rules into the canonical graph so they
            // fire on the shared edit path (FeatureServer applyEdits). Calculation rules
            // whose target column was not published are dropped.
            AttributeRules = ResolveAttributeRulesForPublish(request.AttributeRules, fields),
            Temporal = WithDataTimeSpan(ResolveTemporalForPublish(request.Temporal, fields), extent.Temporal),
            AccessPolicy = request.AccessPolicy,
            Extensions = request.Extensions is { Count: > 0 }
                ? new Dictionary<string, JsonElement>(request.Extensions, StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(StringComparer.Ordinal),
            Status = LayerReadyStatus(request.Enabled, now)
        };
    }

    private static MetadataV2ObjectTemporal? ResolveTemporalForPublish(
        MetadataV2ObjectTemporal? requested, IReadOnlyList<LayerFieldInsert> fields)
    {
        if (requested is null)
        {
            return null;
        }

        var startField = string.IsNullOrWhiteSpace(requested.StartTimeField)
            ? null
            : ResolveTemporalColumnForPublish(requested.StartTimeField, fields);
        var endField = string.IsNullOrWhiteSpace(requested.EndTimeField)
            ? null
            : ResolveTemporalColumnForPublish(requested.EndTimeField, fields);

        return requested with
        {
            StartTimeField = startField,
            EndTimeField = endField
        };
    }

    // Accepts only a published date or date-time column and returns its canonical name.
    private static string? ResolveTemporalColumnForPublish(
        string? requested, IReadOnlyList<LayerFieldInsert> fields)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            return null;
        }

        return FindPublishedTemporalField(fields, requested.Trim())?.Name
            ?? throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                "TemporalColumn must reference a published date or date-time column.");
    }

    private static LayerFieldInsert? FindPublishedTemporalField(IReadOnlyList<LayerFieldInsert> fields, string? requested)
        => requested is not null && fields.FirstOrDefault(candidate => candidate.Publishes(requested)) is { } field &&
           IsPublishableTimeType(field.Type)
            ? field
            : null;

    private static bool IsPublishableTimeType(MetadataV2FieldType type)
        => type is MetadataV2FieldType.Date or MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset;

    private static MetadataV2ObjectEditing? ResolveEditingForPublish(
        LayerPublishRequest request, IReadOnlyList<LayerFieldInsert> fields)
    {
        if (string.IsNullOrWhiteSpace(request.GlobalIdField) && !request.SupportsAttachments && !request.CreateEditableCopy)
        {
            return null;
        }

        var globalId = string.IsNullOrWhiteSpace(request.GlobalIdField) ? null : fields.FirstOrDefault(field =>
            field.Publishes(request.GlobalIdField));
        if (!string.IsNullOrWhiteSpace(request.GlobalIdField) && globalId?.Type != MetadataV2FieldType.Uuid)
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                "GlobalIdField must reference a published UUID column.");
        }

        var isManagedStore = request.StorageMode == LayerStorageMode.Managed || request.CreateEditableCopy;
        var hasEditCapabilities = request.Capabilities is { Count: > 0 }
            ? request.Capabilities.Any(static capability =>
                !string.IsNullOrWhiteSpace(capability) &&
                Array.Exists(_editCapabilityTokens, token => token.Equals(capability.Trim(), StringComparison.OrdinalIgnoreCase)))
            : request.CreateEditableCopy;

        return new MetadataV2ObjectEditing
        {
            GlobalIdField = globalId?.Name,
            SupportsAttachments = request.SupportsAttachments,
            CanModify = isManagedStore && hasEditCapabilities,
            SupportsRelatedRecords = false
        };
    }

    // Attaches captured attribute rules, dropping calculation rules whose target field
    // was not published. A calculation rule pointing at a column the layer did not publish
    // could never be applied and would fail graph validation, so it is omitted rather than
    // persisted against a missing field. Constraint/validation rules are carried as-is;
    // their expressions are evaluated against the published attribute set at edit time and
    // unsupported expressions are routed out of scope, so a stale field reference simply
    // skips rather than breaking the edit.
    private static MetadataV2AttributeRule[] ResolveAttributeRulesForPublish(
        IReadOnlyList<MetadataV2AttributeRule>? attributeRules,
        IReadOnlyList<LayerFieldInsert> fields)
    {
        if (attributeRules is null || attributeRules.Count == 0)
        {
            return [];
        }

        var publishedNames = new HashSet<string>(
            fields.Select(field => field.Name),
            StringComparer.OrdinalIgnoreCase);

        return attributeRules
            .Where(rule => rule.Type != MetadataV2AttributeRuleType.Calculation
                || (!string.IsNullOrWhiteSpace(rule.FieldName) && publishedNames.Contains(rule.FieldName!)))
            .ToArray();
    }

    // Attaches the captured subtype set only when its subtype field was actually
    // published as a column on the layer. A subtype set referencing a column that was
    // not published (e.g. dropped during selection) is omitted rather than persisted
    // against a missing field, which would fail graph validation and false-fail later
    // reconciliation.
    private static MetadataV2Subtypes? ResolveSubtypesForPublish(
        MetadataV2Subtypes? subtypes,
        IReadOnlyList<LayerFieldInsert> fields)
    {
        if (subtypes is null || string.IsNullOrWhiteSpace(subtypes.SubtypeField))
        {
            return null;
        }

        var publishedField = fields.FirstOrDefault(field =>
            string.Equals(field.Name, subtypes.SubtypeField, StringComparison.OrdinalIgnoreCase));
        if (publishedField is null)
        {
            return null;
        }

        // Drop per-subtype overrides that reference columns the layer did not publish so
        // graph validation (which requires every override field be declared) passes.
        var publishedNames = fields.ToDictionary(field => field.Name, field => field.Name,
            StringComparer.OrdinalIgnoreCase);

        var prunedSubtypes = subtypes.Subtypes
            .Select(subtype =>
            {
                if (subtype.FieldOverrides.Count == 0)
                {
                    return subtype;
                }

                var keptOverrides = subtype.FieldOverrides
                    .Where(pair => publishedNames.ContainsKey(pair.Key))
                    .ToDictionary(pair => publishedNames[pair.Key], pair => pair.Value, StringComparer.OrdinalIgnoreCase);

                return subtype with { FieldOverrides = keptOverrides };
            })
            .ToArray();

        return subtypes with { SubtypeField = publishedField.Name, Subtypes = prunedSubtypes };
    }

    private sealed record PublishedStorageBindingContext(int LayerId, string ResourceId, DateTimeOffset Now)
    {
        public string? TemporalColumn { get; init; }
    }

    private MetadataV2StorageBinding BuildPublishedStorageBinding(
        LayerPublishRequest request,
        PublishedLayerStorage storage,
        PublishedStorageBindingContext context)
    {
        var layerId = context.LayerId;
        var resourceId = context.ResourceId;
        var now = context.Now;
        var schema = storage.Schema;
        var table = storage.Table;

        // A managed-store binding is deliberately NOT source-backed and names exactly the
        // table the managed feature writer writes: no connection of its own (reads use the
        // server connection the writer uses) and the writer's schema qualification, if any.
        // That is what lets the storage-routing guard admit edits and makes every accepted
        // edit readable back.
        var storageConnectionId = storage.IsManagedStore ? null : request.ConnectionId;
        var connectionId = storageConnectionId?.ToString("D");
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (!storage.IsManagedStore)
        {
            options[FeatureStorageMapping.SourceBackedOption] = BoolOption(true);
            foreach (var column in storage.SmallintColumns ?? [])
            {
                options[PostgresColumnTypeHints.SmallintColumnPrefix + column] = BoolOption(true);
            }
        }

        if (storage.BindingSchemaName is not null)
        {
            options["schemaName"] = StringOption(storage.BindingSchemaName);
        }
        options["tableName"] = StringOption(table);
        options["primaryKeyColumn"] = StringOption(storage.PrimaryKeyColumn);
        if (!string.IsNullOrWhiteSpace(storage.GeometryColumn))
        {
            options["geometryColumn"] = StringOption(storage.GeometryColumn);
            options["storageSrid"] = IntOption(storage.StorageSrid);
        }

        // Layers published onto the shared Honua 'features' table store their non-key
        // attributes as keys inside the 'features.attributes' JSONB column (not as
        // physical columns) and share the table across layers via the 'layer_id'
        // discriminator column. Declare both so the storage-mapped reader projects
        // attributes->>'field' instead of bare columns (Postgres 42703) AND constrains
        // reads to this layer's rows (WHERE layer_id = StorageLayerId) — without the
        // discriminator a query for layer A would return layer B's features.
        //
        // Gate on the ACTUAL shared table: name == 'features' AND schema == the Honua
        // metadata schema. A user source table that merely happens to be named
        // 'features' in another schema (e.g. public.features) has neither the JSONB
        // 'attributes' column nor 'layer_id', so applying these options there would make
        // the reader emit columns the table lacks and fail with 42703.
        //
        // A managed-store layer is bound to the managed features table by construction (its
        // schema is resolved from the connection, e.g. public.features), so it always gets
        // both options.
        if (storage.IsManagedStore
            || (string.Equals(table, DatabaseSchema.FeaturesTable, StringComparison.OrdinalIgnoreCase)
                && string.Equals(schema, _metadataSchema, StringComparison.OrdinalIgnoreCase)))
        {
            options["attributesColumn"] = StringOption(DatabaseSchema.AttributesColumn);
            options["layerDiscriminatorColumn"] = StringOption(DatabaseSchema.LayerIdColumn);
        }

        // The temporal history API reports history only for bindings that name a temporal
        // column (FeatureStorageMapping.FromMetadata).
        if (context.TemporalColumn is not null)
        {
            options["temporalColumn"] = StringOption(context.TemporalColumn);
        }

        return new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = BuildStorageBindingId(layerId, storageConnectionId),
                Name = BuildStorageBindingId(layerId, storageConnectionId),
                Title = $"{schema}.{table}",
                CreatedAt = now,
                UpdatedAt = now
            },
            ResourceId = resourceId,
            ConnectionId = connectionId,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = storage.BindingSchemaName is null ? table : $"{storage.BindingSchemaName}.{table}",
            StorageLayerId = layerId,
            Capabilities = storage.IsManagedStore
                ?
                [
                    MetadataV2StorageBindingCapability.Query,
                    MetadataV2StorageBindingCapability.Filter,
                    MetadataV2StorageBindingCapability.Sort,
                    MetadataV2StorageBindingCapability.Aggregate,
                    MetadataV2StorageBindingCapability.Edit,
                    MetadataV2StorageBindingCapability.Transactions
                ]
                :
                [
                    MetadataV2StorageBindingCapability.Query,
                    MetadataV2StorageBindingCapability.Filter,
                    MetadataV2StorageBindingCapability.Sort,
                    MetadataV2StorageBindingCapability.Aggregate
                ],
            Options = options,
            Status = LayerReadyStatus(request.Enabled, now)
        };
    }

    private static MetadataV2Layer BuildPublishedPublication(
        MetadataV2Service service,
        MetadataV2Object resource,
        MetadataV2StorageBinding binding,
        string layerIdText,
        string graphLayerKey,
        string layerTitle,
        MetadataV2LayerType publicationType,
        bool isPrimary,
        string idPrefix,
        bool enabled,
        DateTimeOffset now,
        IReadOnlyList<string>? capabilities = null)
    {
        return new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = $"{idPrefix}-{service.Metadata.Id}-{graphLayerKey}",
                Name = layerIdText,
                Title = layerTitle,
                CreatedAt = now,
                UpdatedAt = now
            },
            ResourceId = resource.Metadata.Id,
            ServiceId = service.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
            PublicationType = publicationType,
            Identifier = new MetadataV2LayerIdentifier
            {
                Value = layerIdText,
                IsNumeric = true
            },
            IsPrimary = isPrimary,
            SupportedFormats = _defaultFormats,
            Capabilities = capabilities ?? _defaultCapabilities,
            Status = LayerReadyStatus(enabled, now)
        };
    }

    private static MetadataV2Connection? BuildPublishedConnection(Guid? connectionId, DateTimeOffset now)
    {
        if (!connectionId.HasValue)
        {
            return null;
        }

        var id = connectionId.Value.ToString("D");
        return new MetadataV2Connection
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = id,
                Name = id,
                Title = "PostGIS secure connection",
                CreatedAt = now,
                UpdatedAt = now
            },
            Type = MetadataV2ConnectionType.Database,
            Provider = DataProviderNames.Postgis,
            Status = ActiveReadyStatus(now)
        };
    }

    private static MetadataV2Field MapLayerFieldToMetadataV2(
        LayerFieldInsert field,
        string primaryKeyColumn,
        string? geometryColumn)
    {
        var semanticRoles = new List<string>(capacity: 2);
        if (string.Equals(field.Name, primaryKeyColumn, StringComparison.OrdinalIgnoreCase))
        {
            semanticRoles.Add("id.primary");
        }
        if (string.Equals(field.Name, geometryColumn, StringComparison.OrdinalIgnoreCase))
        {
            semanticRoles.Add("geometry.primary");
        }

        return new MetadataV2Field
        {
            Name = field.Name,
            Type = MapMetadataV2FieldType(field.Type),
            Title = field.SourceColumn ?? field.Name,
            Description = field.Description,
            Nullable = field.Nullable,
            SemanticRoles = semanticRoles.ToArray(),
            Alias = field.SourceColumn ?? field.Name,
            SourceColumn = field.SourceColumn,
            Editable = field.Type != MetadataV2FieldType.Geometry,
            Length = field.MaxLength,
            // Carry the captured Esri coded-value/range domain into the canonical
            // graph so it survives the compat-compile snapshot and is served via the
            // FeatureServer field domain and queryDomains surfaces.
            Domain = field.Domain
        };
    }

    private static MetadataV2FieldType MapMetadataV2FieldType(MetadataV2FieldType fieldType)
        => fieldType switch
        {
            MetadataV2FieldType.String => MetadataV2FieldType.String,
            MetadataV2FieldType.Integer => MetadataV2FieldType.Integer,
            MetadataV2FieldType.BigInteger => MetadataV2FieldType.BigInteger,
            MetadataV2FieldType.Double => MetadataV2FieldType.Double,
            MetadataV2FieldType.Decimal => MetadataV2FieldType.Decimal,
            MetadataV2FieldType.Float => MetadataV2FieldType.Float,
            MetadataV2FieldType.Boolean => MetadataV2FieldType.Boolean,
            MetadataV2FieldType.DateTime => MetadataV2FieldType.DateTime,
            MetadataV2FieldType.TimestampOffset => MetadataV2FieldType.TimestampOffset,
            MetadataV2FieldType.Date => MetadataV2FieldType.Date,
            MetadataV2FieldType.Time => MetadataV2FieldType.Time,
            MetadataV2FieldType.Geometry => MetadataV2FieldType.Geometry,
            MetadataV2FieldType.Json => MetadataV2FieldType.Json,
            MetadataV2FieldType.Binary => MetadataV2FieldType.Binary,
            MetadataV2FieldType.Uuid => MetadataV2FieldType.Uuid,
            _ => MetadataV2FieldType.Unknown
        };

    private static MetadataV2GeometryType MapMetadataV2GeometryType(string geometryType)
        => geometryType.Trim().ToLowerInvariant() switch
        {
            "point" => MetadataV2GeometryType.Point,
            "multipoint" => MetadataV2GeometryType.MultiPoint,
            "linestring" => MetadataV2GeometryType.LineString,
            "multilinestring" => MetadataV2GeometryType.MultiLineString,
            "polygon" => MetadataV2GeometryType.Polygon,
            "multipolygon" => MetadataV2GeometryType.MultiPolygon,
            "geometrycollection" => MetadataV2GeometryType.GeometryCollection,
            _ => MetadataV2GeometryType.Mixed
        };

    private static MetadataV2SpatialReference CreateSpatialReference(int srid)
        => new()
        {
            Srid = srid,
            Crs = $"EPSG:{srid.ToString(CultureInfo.InvariantCulture)}",
            IsGeographic = srid == 4326
        };

    private static MetadataV2Status ActiveReadyStatus(DateTimeOffset now)
        => LayerReadyStatus(enabled: true, now);

    private static MetadataV2Status LayerReadyStatus(bool enabled, DateTimeOffset now)
        => new()
        {
            Lifecycle = enabled
                ? MetadataV2LifecycleStatus.Active
                : MetadataV2LifecycleStatus.Retired,
            State = MetadataV2OperationalState.Ready,
            ObservedAt = now
        };

    private static MetadataV2Status WithReadyStatus(
        MetadataV2Status? status, MetadataV2Status readyStatus)
        => (status ?? new MetadataV2Status()) with
        {
            LifecycleValue = readyStatus.LifecycleValue,
            StateValue = readyStatus.StateValue,
            ObservedAt = readyStatus.ObservedAt
        };

    private static MetadataV2LifecycleStatus DeriveResourceLifecycleFromBindings(
        IEnumerable<MetadataV2StorageBinding> bindings,
        string resourceId)
    {
        var lifecycles = bindings
            .Where(binding => string.Equals(binding.ResourceId, resourceId, StringComparison.Ordinal))
            .Select(binding => binding.Status.Lifecycle)
            .ToHashSet();
        return MostLiveLifecycle(lifecycles);
    }

    private static MetadataV2LifecycleStatus MostLiveLifecycle(IReadOnlySet<MetadataV2LifecycleStatus> lifecycles)
    {
        if (lifecycles.Contains(MetadataV2LifecycleStatus.Active))
        {
            return MetadataV2LifecycleStatus.Active;
        }
        if (lifecycles.Contains(MetadataV2LifecycleStatus.Deprecated))
        {
            return MetadataV2LifecycleStatus.Deprecated;
        }
        if (lifecycles.Contains(MetadataV2LifecycleStatus.Draft))
        {
            return MetadataV2LifecycleStatus.Draft;
        }
        if (lifecycles.Contains(MetadataV2LifecycleStatus.Archived))
        {
            return MetadataV2LifecycleStatus.Archived;
        }

        return MetadataV2LifecycleStatus.Retired;
    }

    private static List<T> UpsertById<T>(
        IReadOnlyList<T> items,
        T item,
        Func<T, string> idSelector)
    {
        var itemId = idSelector(item);
        var result = new List<T>(items.Count + 1);
        var replaced = false;

        foreach (var existing in items)
        {
            if (string.Equals(idSelector(existing), itemId, StringComparison.Ordinal))
            {
                if (!replaced)
                {
                    result.Add(item);
                    replaced = true;
                }
                continue;
            }

            result.Add(existing);
        }

        if (!replaced)
        {
            result.Add(item);
        }

        return result;
    }

    private static List<MetadataV2Layer> UpsertPublication(
        IReadOnlyList<MetadataV2Layer> publications,
        MetadataV2Layer publication)
    {
        var result = new List<MetadataV2Layer>(publications.Count + 1);
        var replaced = false;

        foreach (var existing in publications)
        {
            var sameIdentity = string.Equals(
                existing.Metadata.Id,
                publication.Metadata.Id,
                StringComparison.Ordinal);
            var sameServiceLayer = string.Equals(
                existing.ServiceId,
                publication.ServiceId,
                StringComparison.Ordinal) &&
                existing.LayerIndex == publication.LayerIndex &&
                existing.PublicationType == publication.PublicationType;

            if (sameIdentity || sameServiceLayer)
            {
                if (!replaced)
                {
                    result.Add(publication);
                    replaced = true;
                }
                continue;
            }

            result.Add(existing);
        }

        if (!replaced)
        {
            result.Add(publication);
        }

        return result;
    }

    // Builds the Type=Style graph resources for a layer's associated catalog styles
    // and the ordered StyleResourceIds the data resource should reference. Returns
    // empty when the style catalog is unavailable or the layer has no associations
    // (e.g. a freshly published, not-yet-styled layer), so the publish path degrades
    // gracefully and the data resource simply carries no StyleResourceIds.
    private async Task<(IReadOnlyList<MetadataV2Object> Styles, IReadOnlyList<string> StyleResourceIds)>
        BuildStyleResourcesForLayerAsync(int layerId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_styleCatalog is null)
        {
            return (Array.Empty<MetadataV2Object>(), Array.Empty<string>());
        }

        var styles = await _styleCatalog.GetStylesForLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (styles.Count == 0)
        {
            return (Array.Empty<MetadataV2Object>(), Array.Empty<string>());
        }

        var resources = new List<MetadataV2Object>(styles.Count);
        var ids = new List<string>(styles.Count);
        foreach (var style in styles)
        {
            var resourceId = MetadataV2StyleResourceFactory.BuildStyleResourceId(style.StyleId);
            resources.Add(MetadataV2StyleResourceFactory.BuildStyleResource(
                style.StyleId,
                style.MapLibreStyleJson,
                style.Title,
                style.Description,
                style.DrawingInfoJson,
                style.StyleVersion,
                style.CreatedAt == default ? now : style.CreatedAt,
                style.UpdatedAt == default ? now : style.UpdatedAt));
            ids.Add(resourceId);
        }

        return (resources, ids);
    }

    private static string BuildResourceId(int layerId, Guid? connectionId = null)
        => BuildLayerGraphId("res-layer", layerId, connectionId);

    private static string BuildStorageBindingId(int layerId, Guid? connectionId = null)
        => BuildLayerGraphId("binding-layer", layerId, connectionId);

    internal static string BuildLayerGraphId(string prefix, int layerId, Guid? connectionId)
    {
        var layerSuffix = layerId.ToString(CultureInfo.InvariantCulture);
        return connectionId.HasValue
            ? $"{prefix}-{connectionId.Value:D}-{layerSuffix}"
            : $"{prefix}-{layerSuffix}";
    }

    private static JsonElement BoolOption(bool value)
        => JsonSerializer.SerializeToElement(value, LayerPublishingStorageOptionJsonContext.Default.Boolean);

    private static JsonElement IntOption(int value)
        => JsonSerializer.SerializeToElement(value, LayerPublishingStorageOptionJsonContext.Default.Int32);

    private static JsonElement StringOption(string value)
        => JsonSerializer.SerializeToElement(value, LayerPublishingStorageOptionJsonContext.Default.String);

    private static string SanitizeMetadataId(string value)
    {
        var trimmed = value.Trim();
        var chars = trimmed.Select(ch =>
            char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'
                ? ch
                : '-');
        var sanitized = new string(chars.ToArray()).Trim('-');
        return string.IsNullOrWhiteSpace(sanitized) ? "default" : sanitized;
    }
}
