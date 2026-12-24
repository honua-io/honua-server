// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation.Abstractions;

namespace Honua.Core.Features.FeatureStore.Services;

public sealed partial class FeatureProviderQueryRouter
{
    private static readonly ActivitySource _activitySource = new("Honua.Core.FeatureStore");

    private readonly ISecureConnectionRegistry _connectionRegistry;
    private readonly IFeatureDataProviderRegistry _providerRegistry;
    private readonly string _defaultProviderName;

    public FeatureProviderQueryRouter(
        ISecureConnectionRegistry connectionRegistry,
        IFeatureDataProviderRegistry providerRegistry,
        string defaultProviderName = DataProviderNames.Postgis)
    {
        _connectionRegistry = connectionRegistry ?? throw new ArgumentNullException(nameof(connectionRegistry));
        _providerRegistry = providerRegistry ?? throw new ArgumentNullException(nameof(providerRegistry));
        _defaultProviderName = DataProviderNames.Normalize(defaultProviderName);
    }

    public async Task<IFeatureReader> ResolveReaderAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        MetadataV2Object resource,
        MetadataV2Layer publication,
        int storageLayerId,
        FeatureProviderReadOperation operation,
        CancellationToken cancellationToken = default)
    {
        var providerBinding = await ResolveBindingAsync(
            snapshot,
            service,
            resource,
            publication,
            storageLayerId,
            operation,
            cancellationToken).ConfigureAwait(false);

        return CreateReader(providerBinding);
    }

    public static IFeatureReader CreateReader(FeatureProviderBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return binding.Provider is IBindableFeatureDataProvider bindable
            ? bindable.CreateReaderForBinding(binding)
            : binding.Provider.Reader;
    }

    // Null when the layer lives in the server's own features table, which the default provider's store reads directly.
    public async Task<IFeatureReader?> ResolveSourceReaderAsync(
        MetadataV2ServiceLayerTriple layer,
        FeatureProviderReadOperation operation,
        CancellationToken cancellationToken = default)
        => await ResolveSourceBindingAsync(layer, operation, cancellationToken).ConfigureAwait(false) is { } binding
            ? CreateReader(binding)
            : null;

    private async Task<FeatureProviderBinding?> ResolveSourceBindingAsync(
        MetadataV2ServiceLayerTriple layer,
        FeatureProviderReadOperation operation,
        CancellationToken cancellationToken)
    {
        var snapshot = layer.Snapshot
            ?? throw new ArgumentException("The layer must carry the snapshot it was resolved from.", nameof(layer));
        if (snapshot.ResolveStorageBinding(layer.Publication) is not { } binding
            || FeatureStorageMapping.IsServerManagedTable(layer.Resource, binding))
        {
            return null;
        }

        var storageLayerId = layer.StorageLayerId
            ?? throw new ArgumentException("The layer has no storage layer id.", nameof(layer));
        return await ResolveBindingAsync(
            snapshot, layer.Service, layer.Resource, layer.Publication, storageLayerId, operation, cancellationToken).ConfigureAwait(false);
    }

    // For reads that carry only a storage layer id: a reader of its table that names no layer, or null when the
    // table is the server's own features table or is not published.
    public async Task<IFeatureReader?> ResolveSourceReaderAsync(
        MetadataV2GraphSnapshot snapshot,
        int storageLayerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return FindPublishedLayer(snapshot, storageLayerId) is { } layer
            && await ResolveSourceBindingAsync(layer, FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false) is { } binding
            ? CreateReader(binding with { NamedLayer = null })
            : null;
    }

    private static MetadataV2ServiceLayerTriple? FindPublishedLayer(MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        if (!snapshot.Index.StorageBindingsByStorageLayerId.TryGetValue(storageLayerId, out var binding)
            || !snapshot.Index.ResourcesById.TryGetValue(binding.ResourceId, out var resource))
        {
            return null;
        }

        foreach (var publication in snapshot.Index.PublicationsByResource[resource.Metadata.Id])
        {
            if (snapshot.ResolveStorageBinding(publication)?.Metadata.Id == binding.Metadata.Id
                && snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service))
            {
                return new MetadataV2ServiceLayerTriple(service, publication, resource)
                {
                    StorageLayerId = storageLayerId,
                    Snapshot = snapshot
                };
            }
        }

        return null;
    }

    public Task<FeatureProviderBinding> ResolveBindingAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        MetadataV2Object resource,
        MetadataV2Layer publication,
        int storageLayerId,
        FeatureProviderReadOperation operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(publication);

        var layer = new MetadataV2ServiceLayerTriple(service, publication, resource)
        {
            Snapshot = snapshot,
            StorageLayerId = storageLayerId
        };
        return ResolveBindingCoreAsync(layer, new BindingRequest(operation, null), cancellationToken);
    }

    internal async ValueTask<RegisteredQuery?> TryPrepareRegisteredQueryAsync(
        MetadataV2ServiceLayerTriple layer,
        IRegisteredLayerMaskSource masks,
        CancellationToken cancellationToken)
    {
        var resolved = await TryResolveRegisteredMasksAsync(layer, masks, cancellationToken).ConfigureAwait(false);
        return resolved is null ? null : new RegisteredQuery(this, layer, resolved);
    }

    // Keep the registration tied to its authorized publication. Validate against the caller's schema
    // before checking provider availability. WFS also binds storage to that restricted schema.
    internal sealed class RegisteredQuery(
        FeatureProviderQueryRouter router, MetadataV2ServiceLayerTriple layer, RegisteredLayerMasks masks)
    {
        internal MetadataV2Object Resource => layer.Resource;
        internal MetadataV2Object CallerResource { get; } = layer.Resource.WithSchemaFieldsHidden(masks.Fields);

        internal Task<FeatureProviderBinding> ResolveMaskedBindingAsync(CancellationToken cancellationToken)
            => router.ResolveRegisteredBindingAsync(layer with { Resource = CallerResource }, masks.Connection, cancellationToken);

        internal async Task<IFeatureReader> ResolveReaderAsync(CancellationToken cancellationToken)
        {
            var binding = await router.ResolveRegisteredBindingAsync(layer, masks.Connection, cancellationToken)
                .ConfigureAwait(false);
            return CreateReader(binding);
        }
    }

    private Task<FeatureProviderBinding> ResolveRegisteredBindingAsync(
        MetadataV2ServiceLayerTriple layer, DataConnection? connection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = new BindingRequest(FeatureProviderReadOperation.Query, new RegisteredConnection(connection));
        return ResolveBindingCoreAsync(layer, request, cancellationToken);
    }

    // Relationships need a separate visibility check for the related resource's keys.
    private Task<RegisteredLayerMasks?> TryResolveRegisteredMasksAsync(
        MetadataV2ServiceLayerTriple layer,
        IRegisteredLayerMaskSource masks,
        CancellationToken cancellationToken)
        => layer.Resource.Relationships.Count == 0 && ResolveLayerRegistration(layer) is { } target
            ? masks.TryResolveRegisteredMasksAsync(layer.Resource, target.Registration, cancellationToken)
            : Task.FromResult<RegisteredLayerMasks?>(null);

    private (LayerRegistration Registration, MetadataV2StorageBinding Binding)? ResolveLayerRegistration(
        MetadataV2ServiceLayerTriple layer)
    {
        if (layer.Snapshot is not { } snapshot ||
            layer.StorageLayerId is null || layer.Publication.ResourceId != layer.Resource.Metadata.Id ||
            string.IsNullOrWhiteSpace(layer.Publication.StorageBindingId) ||
            !snapshot.Index.StorageBindingsById.TryGetValue(layer.Publication.StorageBindingId, out var binding) ||
            binding.ResourceId != layer.Resource.Metadata.Id || snapshot.ResolveConnection(binding) is not { } metadata)
        {
            return null;
        }

        return (new LayerRegistration(_connectionRegistry, metadata.Metadata.Id), binding);
    }

    // A completed lookup with no matching row still uses the metadata provider fallback.
    private readonly record struct RegisteredConnection(DataConnection? Connection);
    private readonly record struct BindingRequest(FeatureProviderReadOperation Operation, RegisteredConnection? Registration);

    private async Task<FeatureProviderBinding> ResolveBindingCoreAsync(
        MetadataV2ServiceLayerTriple layer,
        BindingRequest request,
        CancellationToken cancellationToken)
    {
        var (service, publication, resource) = layer;
        var snapshot = layer.Snapshot!;
        var storageLayerId = layer.StorageLayerId!.Value;
        var operation = request.Operation;
        using var activity = _activitySource.StartActivity("featurestore.resolve_reader");
        activity?.SetTag("service.id", service.Metadata.Id);
        activity?.SetTag("resource.id", resource.Metadata.Id);
        activity?.SetTag("publication.id", publication.Metadata.Id);

        try
        {
            var storageBinding = ResolveAuthorizedStorageBinding(snapshot, resource, publication);
            var resolvedStorageLayerId = storageBinding.StorageLayerId ?? storageLayerId;
            var storageMapping = FeatureStorageMapping.FromMetadata(resource, storageBinding);

            var (connection, providerName, missingConnectionId) =
                request.Registration is { } registration && snapshot.ResolveConnection(storageBinding) is { } metadata
                    ? ResolveRegistration(metadata, registration.Connection)
                    : await ResolveProviderNameAsync(snapshot, storageBinding, cancellationToken).ConfigureAwait(false);
            if (providerName is null)
            {
                throw new InvalidOperationException(
                    $"Connection '{missingConnectionId}' for publication '{publication.Metadata.Id}' on service '{service.Metadata.Id}' was not found.");
            }

            if (connection is { IsActive: false })
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Data connection inactive");
                throw new DataConnectionInactiveException(
                    $"Connection '{connection.Name}' for publication '{publication.Metadata.Id}' is inactive.");
            }

            if (!_providerRegistry.TryGetProvider(providerName, out var provider))
            {
                throw new InvalidOperationException(
                    $"Feature provider '{providerName}' is not registered for publication '{publication.Metadata.Id}' on service '{service.Metadata.Id}'.");
            }

            activity?.SetTag("provider.name", providerName);
            EnsureOperationSupported(provider, operation);

            var providerBinding = new FeatureProviderBinding(
                service,
                resource,
                publication,
                storageBinding,
                storageMapping,
                resolvedStorageLayerId,
                provider,
                connection);

            return providerBinding;
        }
        catch (InvalidOperationException ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    public async Task<IFeatureDataProvider?> TryResolveProviderAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2StorageBinding? storageBinding,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var providerName = _defaultProviderName;
        if (storageBinding is not null)
        {
            var resolved = await ResolveProviderNameAsync(snapshot, storageBinding, cancellationToken).ConfigureAwait(false);
            if (resolved.ProviderName is null)
            {
                return null;
            }

            providerName = resolved.ProviderName;
        }

        return _providerRegistry.TryGetProvider(providerName, out var provider) ? provider : null;
    }

    private static MetadataV2StorageBinding ResolveAuthorizedStorageBinding(
        MetadataV2GraphSnapshot snapshot, MetadataV2Object resource, MetadataV2Layer publication)
    {
        if (publication.ResourceId != resource.Metadata.Id ||
            (!string.IsNullOrWhiteSpace(publication.StorageBindingId) &&
             !snapshot.Index.StorageBindingsById.ContainsKey(publication.StorageBindingId)))
        {
            throw new InvalidOperationException("The authorized publication references an invalid storage binding.");
        }
        var binding = snapshot.ResolveStorageBinding(publication)
            ?? throw new InvalidOperationException("The authorized publication does not resolve to a storage binding.");
        if (binding.ResourceId != resource.Metadata.Id)
        {
            throw new InvalidOperationException("The authorized publication references an invalid storage binding.");
        }
        return binding;
    }

    private async Task<(DataConnection? Connection, string? ProviderName, string? MissingConnectionId)> ResolveProviderNameAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2StorageBinding storageBinding,
        CancellationToken cancellationToken)
    {
        var v2Connection = snapshot.ResolveConnection(storageBinding);
        if (v2Connection == null)
        {
            return !string.IsNullOrWhiteSpace(storageBinding.ConnectionId)
                ? (null, null, storageBinding.ConnectionId)
                : (null, _defaultProviderName, null);
        }

        var connection = await _connectionRegistry
            .GetConnectionAsync(v2Connection.Metadata.Id, cancellationToken)
            .ConfigureAwait(false);
        return ResolveRegistration(v2Connection, connection);
    }

    private static (DataConnection? Connection, string? ProviderName, string? MissingConnectionId) ResolveRegistration(
        MetadataV2Connection v2Connection, DataConnection? connection)
    {
        if (connection != null)
        {
            return (connection, connection.NormalizedProvider, null);
        }

        return string.IsNullOrWhiteSpace(v2Connection.Provider)
            ? (null, null, v2Connection.Metadata.Id)
            : (null, DataProviderNames.Normalize(v2Connection.Provider!), null);
    }

    private static void EnsureOperationSupported(
        IFeatureDataProvider provider,
        FeatureProviderReadOperation operation)
    {
        if (operation == FeatureProviderReadOperation.ExtentAndCount)
        {
            EnsureOperationSupported(provider, FeatureProviderReadOperation.Extent);
            EnsureOperationSupported(provider, FeatureProviderReadOperation.Count);
            return;
        }

        var capabilities = provider.Capabilities;
        var supported = operation switch
        {
            FeatureProviderReadOperation.Query => capabilities.SupportsQuery,
            FeatureProviderReadOperation.Count => capabilities.SupportsCount,
            FeatureProviderReadOperation.Extent => capabilities.SupportsExtent,
            FeatureProviderReadOperation.Statistics => capabilities.SupportsStatistics,
            _ => false
        };

        if (!supported)
        {
            throw new InvalidOperationException(
                $"Feature provider '{provider.ProviderName}' does not support {operation.ToString().ToLowerInvariant()} operations.");
        }
    }
}
