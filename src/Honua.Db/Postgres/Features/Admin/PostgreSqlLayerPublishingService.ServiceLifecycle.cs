// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// A layer shared by several services is enabled and disabled per service. Its storage binding and resource stay
// live while any service still publishes them, and honua.layers.enabled follows the binding.
internal sealed partial class PostgreSqlLayerPublishingService
{
    internal sealed record LayerLifecycleChange
    {
        public required HashSet<int> LayerIds { get; init; }

        public required bool Enabled { get; init; }

        public LayerStorageScope? StorageScope { get; init; }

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

        var rewrite = new LifecycleRewrite(graph, affectedBindingIds, LayerReadyStatus(change.Enabled, now))
        {
            TargetServiceIds = change.ServiceName is null ? null : ResolveLifecycleServiceIds(graph, change.ServiceName)
        };
        if (rewrite.TargetServiceIds is not null && !graph.Publications.Any(rewrite.Targets))
        {
            return graph;
        }

        var publications = graph.Publications
            .Select(publication => rewrite.Targets(publication)
                ? publication with { Status = WithReadyStatus(publication.Status, rewrite.ReadyStatus) }
                : publication)
            .ToArray();
        var storageBindings = rewrite.DeriveBindings(publications);
        return graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = now,
            StorageBindings = storageBindings,
            Resources = rewrite.DeriveResources(storageBindings),
            Publications = publications,
        };
    }

    private sealed record LifecycleRewrite(MetadataV2Graph Graph, HashSet<string> AffectedBindingIds, MetadataV2Status ReadyStatus)
    {
        private readonly PublicationBindingLookup _bindingLookup = PublicationBindingLookup.For(Graph);

        public HashSet<string>? TargetServiceIds { get; init; }

        public bool Targets(MetadataV2Layer publication)
            => _bindingLookup.Resolve(publication) is { } bindingId &&
               AffectedBindingIds.Contains(bindingId) &&
               TargetServiceIds?.Contains(publication.ServiceId) != false;

        public MetadataV2StorageBinding[] DeriveBindings(IReadOnlyList<MetadataV2Layer> publications)
            => Graph.StorageBindings
                .Select(binding => AffectedBindingIds.Contains(binding.Metadata.Id)
                    ? binding with
                    {
                        Status = WithReadyStatus(binding.Status, ReadyStatus with
                        {
                            Lifecycle = DeriveBindingLifecycleFromPublications(
                                publications, binding.Metadata.Id, _bindingLookup) ?? ReadyStatus.Lifecycle
                        })
                    }
                    : binding)
                .ToArray();

        public MetadataV2Object[] DeriveResources(IReadOnlyList<MetadataV2StorageBinding> storageBindings)
        {
            var affectedResourceIds = storageBindings
                .Where(binding => AffectedBindingIds.Contains(binding.Metadata.Id))
                .Select(binding => binding.ResourceId)
                .ToHashSet(StringComparer.Ordinal);
            return Graph.Resources
                .Select(resource => affectedResourceIds.Contains(resource.Metadata.Id)
                    ? resource with
                    {
                        Status = WithReadyStatus(resource.Status, ReadyStatus with
                        {
                            Lifecycle = DeriveResourceLifecycleFromBindings(storageBindings, resource.Metadata.Id)
                        })
                    }
                    : resource)
                .ToArray();
        }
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

    private static MetadataV2LifecycleStatus MostLiveLifecycle(HashSet<MetadataV2LifecycleStatus> lifecycles)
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

    internal sealed record LayerEnabledWrite(
        NpgsqlTransaction Transaction, LayerLifecycleChange Change, MetadataV2Graph Graph);

    // honua.layers.enabled is storage-wide: a layer stays enabled while any service still
    // publishes it, so a per-service disable never takes the layer down elsewhere.
    private async Task WriteLayersEnabledFromGraphAsync(
        LayerEnabledWrite write,
        CancellationToken cancellationToken)
    {
        var enabledLayerIds = write.Change.LayerIds
            .Where(layerId => IsStorageLayerLive(write.Graph, layerId, write.Change))
            .ToArray();
        await WriteLayersEnabledAsync(
                write.Transaction,
                new LayerServingState(enabledLayerIds, write.Change.LayerIds.Except(enabledLayerIds).ToArray()),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task WriteLayersEnabledAsync(
        NpgsqlTransaction transaction, LayerServingState layers, CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE {LayersTable}
            SET enabled = layer_id = ANY(@enabledLayerIds)
            WHERE layer_id = ANY(@enabledLayerIds) OR layer_id = ANY(@disabledLayerIds);
            """;

        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@enabledLayerIds", layers.Enabled);
        command.Parameters.AddWithValue("@disabledLayerIds", layers.Disabled);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static bool IsStorageLayerLive(MetadataV2Graph graph, int layerId, LayerLifecycleChange change)
    {
        var bindings = graph.StorageBindings
            .Where(binding => binding.StorageLayerId == layerId && BindingMatchesStorageScope(binding, change.StorageScope))
            .ToArray();
        return bindings.Length == 0
            ? change.Enabled
            : bindings.Any(binding => binding.IsServed());
    }
}
