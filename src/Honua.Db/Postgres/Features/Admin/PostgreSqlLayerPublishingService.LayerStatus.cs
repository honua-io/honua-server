// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// A layer's lifecycle is written to its publications as well as its resource. Enabling, disabling or linking the
// layer in any service derives the resource lifecycle again from the publications, so a lifecycle kept only on the
// resource would be lost and a draft would go back into service.
internal sealed partial class PostgreSqlLayerPublishingService : ILayerStatusWriter
{
    public async Task<bool> SetLayerStatusAsync(LayerStatusChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var catalog = _managedConnectionProvider
            ?? throw new InvalidOperationException("The layer catalog connection is not configured.");

        await using var connection = await catalog.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        var mutation = await RetryMetadataGraphConflictAsync(
                () => SaveLayerStatusAsync(change, sharedMetadataTransaction, cancellationToken))
            .ConfigureAwait(false);
        if (mutation is null)
        {
            return false;
        }

        if (change.Lifecycle is not null)
        {
            await WriteLayerServingStateAsync(
                    transaction, LayerServingState.Of(mutation.PersistedGraph, change.ResourceId), cancellationToken)
                .ConfigureAwait(false);
        }

        await FeatureDataAccess.CommitEditTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(mutation, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<MetadataV2GraphMutation?> SaveLayerStatusAsync(
        LayerStatusChange change, NpgsqlTransaction? sharedMetadataTransaction, CancellationToken cancellationToken)
    {
        var (graph, expectedEtag) = await LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        if (!graph.Resources.Any(resource => IsChangedResource(resource.Metadata.Id, change)))
        {
            return null;
        }

        var updated = BuildLayerStatusMetadataV2Graph(graph, change, DateTimeOffset.UtcNow);
        var validation = MetadataV2GraphValidator.Validate(updated);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(
                $"Layer status metadata v2 graph is invalid: {string.Join("; ", validation.Errors)}");
        }

        var graphChange = new MetadataV2GraphChange(graph, updated, expectedEtag);
        RequireServable(graphChange);
        return await PersistMetadataV2MutationAsync(graphChange, sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
    }

    // The requested lifecycle leaves a service that disabled the layer on its own alone, unless every service has.
    internal static MetadataV2Graph BuildLayerStatusMetadataV2Graph(
        MetadataV2Graph graph, LayerStatusChange change, DateTimeOffset now)
    {
        var updated = graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = now,
            Resources = [.. graph.Resources.Select(resource => IsChangedResource(resource.Metadata.Id, change)
                ? resource with
                {
                    Status = resource.Status with
                    {
                        Lifecycle = change.Lifecycle ?? resource.Status.Lifecycle,
                        State = change.State ?? resource.Status.State,
                        ObservedAt = now
                    }
                }
                : resource)]
        };
        return change.Lifecycle is { } lifecycle
            ? WithPublishedLifecycle(updated, change.ResourceId, WithLifecycle(lifecycle, now))
            : updated;
    }

    private static MetadataV2Graph WithPublishedLifecycle(
        MetadataV2Graph graph, string resourceId, MetadataV2Status requested)
    {
        var disabledInEveryService = graph.Publications
            .Where(publication => publication.ResourceId == resourceId)
            .All(publication => publication.Status.Lifecycle == MetadataV2LifecycleStatus.Retired);
        MetadataV2Layer[] publications =
        [
            .. graph.Publications.Select(publication => publication.ResourceId == resourceId
                && (disabledInEveryService || publication.Status.Lifecycle != MetadataV2LifecycleStatus.Retired)
                    ? publication with { Status = WithLifecycleOf(publication.Status, requested) }
                    : publication)
        ];
        var bindingLookup = PublicationBindingLookup.For(graph);
        return graph with
        {
            Publications = publications,
            StorageBindings =
            [
                .. graph.StorageBindings.Select(binding => binding.ResourceId == resourceId
                    ? binding with
                    {
                        Status = WithLifecycleOf(binding.Status, requested with
                        {
                            Lifecycle = DeriveBindingLifecycleFromPublications(
                                publications, binding.Metadata.Id, bindingLookup) ?? requested.Lifecycle
                        })
                    }
                    : binding)
            ]
        };
    }

    private static MetadataV2Status WithLifecycle(MetadataV2LifecycleStatus lifecycle, DateTimeOffset now)
        => new() { Lifecycle = lifecycle, ObservedAt = now };

    private static MetadataV2Status WithLifecycleOf(MetadataV2Status status, MetadataV2Status requested)
        => status with { Lifecycle = requested.Lifecycle, ObservedAt = requested.ObservedAt };

    private static bool IsChangedResource(string resourceId, LayerStatusChange change)
        => string.Equals(resourceId, change.ResourceId, StringComparison.Ordinal);

    // The catalog's enabled flags and service extents follow the saved graph in the same transaction.
    private async Task WriteLayerServingStateAsync(
        NpgsqlTransaction transaction, LayerServingState layers, CancellationToken cancellationToken)
    {
        await WriteLayersEnabledAsync(transaction, layers, cancellationToken).ConfigureAwait(false);
        foreach (var serviceName in await ListPublishingServicesAsync(transaction, layers, cancellationToken).ConfigureAwait(false))
        {
            await UpdateServiceExtentAsync(transaction.Connection!, transaction, serviceName, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<List<string>> ListPublishingServicesAsync(
        NpgsqlTransaction transaction, LayerServingState layers, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT DISTINCT service_name FROM {ServiceLayersTable} WHERE layer_id = ANY(@layerIds) ORDER BY service_name",
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("@layerIds", layers.Enabled.Concat(layers.Disabled).ToArray());
        var serviceNames = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            serviceNames.Add(reader.GetString(0));
        }

        return serviceNames;
    }

    internal sealed record LayerServingState(int[] Enabled, int[] Disabled)
    {
        public static LayerServingState Of(MetadataV2Graph graph, string resourceId)
        {
            var servedByLayerId = graph.StorageBindings
                .Where(binding => binding.ResourceId == resourceId && binding.StorageLayerId is not null)
                .ToLookup(binding => binding.StorageLayerId.GetValueOrDefault(), binding => binding.IsServed());
            return new LayerServingState(
                [.. servedByLayerId.Where(layer => layer.Contains(true)).Select(layer => layer.Key)],
                [.. servedByLayerId.Where(layer => !layer.Contains(true)).Select(layer => layer.Key)]);
        }
    }
}
