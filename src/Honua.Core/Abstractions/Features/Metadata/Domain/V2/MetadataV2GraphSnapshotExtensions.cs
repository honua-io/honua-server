// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.Metadata.Domain.V2;

public static class MetadataV2GraphSnapshotExtensions
{
    private static readonly IReadOnlyList<MetadataV2Layer> EmptyPublications = ImmutableArray<MetadataV2Layer>.Empty;

    public static bool IsRoutable(
        this MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(publication);

        if (!string.IsNullOrEmpty(publication.Metadata.Id) &&
            snapshot.Index.PublicationsById.TryGetValue(publication.Metadata.Id, out var indexed) &&
            ReferenceEquals(indexed, publication))
        {
            return snapshot.Index.RoutablePublicationIds.Contains(publication.Metadata.Id);
        }

        if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) ||
            !service.IsRoutable())
        {
            return false;
        }

        var resource = snapshot.ResolveResource(publication);
        if (!publication.IsRoutable(resource))
        {
            return false;
        }

        var binding = snapshot.ResolveStorageBinding(publication);
        return binding is null || snapshot.IsRoutable(binding, resource);
    }

    // A layer can be withdrawn from one protocol of its service, so a protocol lists and resolves layers through this.
    public static bool IsRoutable(
        this MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        string protocol)
        => snapshot.IsRoutable(publication) && !ServiceProtocols.IsDisabledOnLayer(publication, protocol);

    public static bool IsRoutable(
        this MetadataV2GraphSnapshot snapshot,
        MetadataV2StorageBinding binding,
        MetadataV2Object? resource)
        => IsRoutableBinding(binding, resource, snapshot.ResolveConnection(binding));

    internal static bool IsRoutableBinding(
        MetadataV2StorageBinding binding,
        MetadataV2Object? resource,
        MetadataV2Connection? connection)
        => binding.IsRoutable(resource) && IsUnderstoodConnection(connection);

    public static bool IsRoutable(this MetadataV2Service service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return IsKnownEnumValue(service.ServiceType, MetadataV2ServiceType.Unknown) &&
            IsServingStatus(service.Status);
    }

    public static bool IsServed(this MetadataV2StorageBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return IsServingStatus(binding.Status);
    }

    public static bool IsServed(this MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return IsServingStatus(resource.Status);
    }

    // Retired entries stay addressable for administration and must not be served.
    public static bool IsRoutable(
        this MetadataV2Layer publication,
        MetadataV2Object? resource)
    {
        ArgumentNullException.ThrowIfNull(publication);
        return IsKnownEnumValue(publication.PublicationType, MetadataV2LayerType.Unknown) &&
               IsServingStatus(publication.Status) && IsServingResource(resource);
    }

    private static bool IsRoutable(
        this MetadataV2StorageBinding binding,
        MetadataV2Object? resource)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return IsKnownEnumValue(binding.StorageType, MetadataV2StorageType.Unknown) &&
               IsServingStatus(binding.Status) && IsServingResource(resource);
    }

    private static bool IsServingResource(MetadataV2Object? resource)
        => resource is not null &&
           IsKnownEnumValue(resource.Type, MetadataV2ObjectType.Unknown) && IsServingStatus(resource.Status) &&
           MetadataV2FieldSemantics.HasSupportedReferences(resource);

    private static bool IsUnderstoodConnection(MetadataV2Connection? connection)
        => connection is null ||
           IsKnownEnumValue(connection.Type, MetadataV2ConnectionType.Unknown) &&
           (connection.Status is null ||
            IsKnownEnumValue(connection.Status.Lifecycle, MetadataV2LifecycleStatus.Unknown));

    private static bool IsKnownEnumValue<TEnum>(TEnum value, TEnum unknownValue)
        where TEnum : struct, Enum
        => Enum.IsDefined(value) && !EqualityComparer<TEnum>.Default.Equals(value, unknownValue);

    // A missing status object is an omitted caller value, not an explicit draft.
    // An absent member and an explicit "status": null both deserialize to the default
    // (Active) status; a status built in code may still be null, and that entity stays
    // routable too. Explicit draft does not.
    private static bool IsServingStatus(MetadataV2Status? status)
        => status is null || status.Lifecycle is MetadataV2LifecycleStatus.Active or MetadataV2LifecycleStatus.Deprecated;

    public static MetadataV2Service? FindService(this MetadataV2GraphSnapshot snapshot, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrEmpty(serviceName))
        {
            return null;
        }
        return snapshot.Index.ServicesByName.TryGetValue(serviceName, out var service) ? service : null;
    }

    // Callers may address a service by its ID or by its (case-insensitive) name; an exact ID wins.
    public static MetadataV2Service? FindServiceByNameOrId(this MetadataV2GraphSnapshot snapshot, string serviceNameOrId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrEmpty(serviceNameOrId))
        {
            return null;
        }

        return snapshot.Index.ServicesById.TryGetValue(serviceNameOrId, out var byId) ? byId
            : snapshot.Index.ServicesByName.TryGetValue(serviceNameOrId, out var byName) ? byName
            : null;
    }

    public static IReadOnlyList<MetadataV2Layer> PublicationsForService(
        this MetadataV2GraphSnapshot snapshot, string serviceId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrEmpty(serviceId))
        {
            return EmptyPublications;
        }

        return snapshot.Index.PublicationsByServiceMap.TryGetValue(serviceId, out var publications)
            ? publications
            : EmptyPublications;
    }

    // Publishing a layer writes one publication per publication type under the same layer index; this picks one of
    // them for each layer, so a caller that lists or draws the layers of a service handles each once. Hidden and withdrawn publications are dropped first,
    // so they cannot stand in for a visible one; a layer published only as another type is still served.
    public static IEnumerable<MetadataV2Layer> LayersServedThrough(
        this MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        (string Protocol, string? TenantId) request)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(service);
        return snapshot.PublicationsForService(service.Metadata.Id)
            .Where(publication => publication.LayerIndex.HasValue
                && snapshot.IsRoutable(publication, request.Protocol)
                && MetadataV2TenantVisibility.IsVisibleToTenant(
                    publication, snapshot.ResolveResource(publication), service, request.TenantId))
            .GroupBy(static publication => publication.LayerIndex)
            .Select(sameLayer => PrimaryWhenAnyIs(sameLayer, sameLayer
                .OrderByDescending(publication => ServiceProtocols.IsPreferredPublicationType(request.Protocol, publication.PublicationType))
                .ThenByDescending(static publication => ServiceProtocols.IsPreferredPublicationType(ServiceProtocols.FeatureServer, publication.PublicationType))
                .ThenBy(static publication => publication.Metadata.Id, StringComparer.Ordinal)
                .First()));
    }

    // The primary flag belongs to the layer, whichever of its publications carries it.
    private static MetadataV2Layer PrimaryWhenAnyIs(IEnumerable<MetadataV2Layer> sameLayer, MetadataV2Layer served)
        => !served.IsPrimary && sameLayer.Any(publication => publication.IsPrimary && publication.ResourceId == served.ResourceId)
            ? served with { IsPrimary = true }
            : served;

    public static MetadataV2Object? ResolveResource(
        this MetadataV2GraphSnapshot snapshot, MetadataV2Layer publication)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(publication);
        return snapshot.Index.ResourcesById.TryGetValue(publication.ResourceId, out var r) ? r : null;
    }

    public static MetadataV2StorageBinding? ResolveStorageBinding(
        this MetadataV2GraphSnapshot snapshot, MetadataV2Layer publication)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(publication);

        if (!string.IsNullOrEmpty(publication.StorageBindingId)
            && snapshot.Index.StorageBindingsById.TryGetValue(publication.StorageBindingId, out var explicitBinding))
        {
            return explicitBinding;
        }

        if (!snapshot.Index.ResourcesById.TryGetValue(publication.ResourceId, out var resource))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(resource.PrimaryStorageBindingId)
            && snapshot.Index.StorageBindingsById.TryGetValue(resource.PrimaryStorageBindingId, out var primary))
        {
            return primary;
        }

        return snapshot.Index.StorageBindingsByResourceMap.TryGetValue(resource.Metadata.Id, out var bindings) && !bindings.IsEmpty
            ? bindings[0]
            : null;
    }

    public static int? ResolveStorageLayerId(
        this MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication)
    {
        var binding = snapshot.ResolveStorageBinding(publication);
        return binding?.StorageLayerId;
    }

    // The storage handle is resolved from the binding before the service-local index, because those numbers name different resources when they diverge.
    public static int? ResolveStorageLayerId(
        this MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object? resource)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(publication);

        var fromBinding = snapshot.ResolveStorageLayerId(publication);
        if (fromBinding.HasValue)
        {
            return fromBinding;
        }

        var canonical = resource ?? snapshot.ResolveResource(publication);
        var fromResource = canonical is null ? null : snapshot.ResolveStorageLayerId(canonical);
        if (fromResource.HasValue)
        {
            return fromResource;
        }

        // Last resort for graphs that carry no binding handle. The service-local index is
        // only usable as a storage handle when no other resource's binding claims that
        // number; otherwise it names a different resource's storage and the publication
        // resolves to no handle.
        var layerIndex = publication.LayerIndex;
        if (layerIndex is int index
            && snapshot.Index.StorageBindingsByStorageLayerId.TryGetValue(index, out var claimant)
            && !string.Equals(claimant.ResourceId, canonical?.Metadata.Id, StringComparison.Ordinal))
        {
            return null;
        }

        return layerIndex;
    }

    // For a reader that takes only the number. Datasets can have the same number, and such a reader leads to the indexed one,
    // so a layer of another dataset has no number to read by.
    public static int? ResolveIndexedStorageLayerId(
        this MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object? resource)
        => snapshot.ResolveStorageLayerId(publication, resource) is { } storageLayerId
            && (!snapshot.Index.ResourcesByStorageLayerId.TryGetValue(storageLayerId, out var indexed)
                || string.Equals(indexed.Metadata.Id, publication.ResourceId, StringComparison.Ordinal))
                ? storageLayerId
                : null;

    public static int? ResolveStorageLayerId(
        this MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource)
        => snapshot.ResolveStorageBinding(resource)?.StorageLayerId;

    public static MetadataV2StorageBinding? ResolveStorageBinding(
        this MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(resource);
        if (!string.IsNullOrEmpty(resource.PrimaryStorageBindingId)
            && snapshot.Index.StorageBindingsById.TryGetValue(resource.PrimaryStorageBindingId, out var primary))
        {
            return primary;
        }

        return snapshot.Index.StorageBindingsByResourceMap.TryGetValue(resource.Metadata.Id, out var bindings) && !bindings.IsEmpty
            ? bindings[0]
            : null;
    }

    public static IEnumerable<MetadataV2Layer> PublicationsForStorageLayer(
        this MetadataV2GraphSnapshot snapshot,
        int storageLayerId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Index.RoutablePublicationsByStorageLayerId.TryGetValue(storageLayerId, out var publications)
            ? publications
            : EmptyPublications;
    }

    // Storage layer ids are not unique to a dataset: a feature table and a raster, or two datasets, can carry the same one.
    public static IEnumerable<MetadataV2Object> ResourcesForStorageLayer(
        this MetadataV2GraphSnapshot snapshot,
        int storageLayerId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Graph.StorageBindings
            .Where(binding => binding.StorageLayerId == storageLayerId)
            .Select(binding => snapshot.Index.ResourcesById.GetValueOrDefault(binding.ResourceId))
            .OfType<MetadataV2Object>()
            .DistinctBy(static resource => resource.Metadata.Id);
    }

    // A raster can also be registered on a dataset of another type, so the number falls back to that dataset.
    public static MetadataV2Object? ResolveRasterDataset(this MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Index.RastersByStorageLayerId.GetValueOrDefault(storageLayerId)
            ?? snapshot.Index.ResourcesByStorageLayerId.GetValueOrDefault(storageLayerId);
    }

    public static MetadataV2StorageResourceResolution ResolveStorageResource(
        this MetadataV2GraphSnapshot snapshot,
        int storageLayerId,
        Func<MetadataV2Layer, bool>? includePublication = null)
    {
        var publications = snapshot.PublicationsForStorageLayer(storageLayerId)
            .Where(publication => includePublication?.Invoke(publication) ?? true).ToArray();
        var resources = publications.Select(publication => snapshot.ResolveResource(publication)!)
            .DistinctBy(static resource => resource.Metadata.Id).ToArray();
        var featureResources = resources.Where(static resource =>
            resource.Type is MetadataV2ObjectType.FeatureDataset or MetadataV2ObjectType.Table).ToArray();
        var candidates = featureResources.Length > 0 ? featureResources : resources;
        if (candidates.Length < 2)
        {
            return new(candidates.FirstOrDefault(), null);
        }
        var resourceIds = candidates.Select(static resource => resource.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        var serviceNames = publications.Where(publication => resourceIds.Contains(publication.ResourceId))
            .Select(publication => snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service)
                && !string.IsNullOrWhiteSpace(service.Metadata.Name) ? service.Metadata.Name : publication.ServiceId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(static name => $"'{name}'");
        return new(null,
            $"Storage layer {storageLayerId} is published by more than one resource ({string.Join(", ", serviceNames)}). Correct its storage bindings before updating the configuration.");
    }

    public static MetadataV2Connection? ResolveConnection(
        this MetadataV2GraphSnapshot snapshot, MetadataV2StorageBinding binding)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(binding);
        if (string.IsNullOrEmpty(binding.ConnectionId))
        {
            return null;
        }
        return snapshot.Index.ConnectionsById.TryGetValue(binding.ConnectionId, out var c) ? c : null;
    }

    public static MetadataV2Layer? FindPublicationOnService(
        this MetadataV2GraphSnapshot snapshot,
        string serviceId,
        string serviceLocalIdOrPath)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrEmpty(serviceId) || string.IsNullOrEmpty(serviceLocalIdOrPath))
        {
            return null;
        }

        return snapshot.Index.RoutablePublicationsByServiceAndIdentifier.TryGetValue(serviceId, out var byIdentifier) &&
            byIdentifier.TryGetValue(serviceLocalIdOrPath, out var publication)
            ? publication
            : null;
    }

    public static MetadataV2Layer? FindPublicationByLayerIndex(
        this MetadataV2GraphSnapshot snapshot,
        string serviceId,
        int layerIndex)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrEmpty(serviceId))
        {
            return null;
        }

        return snapshot.Index.RoutablePublicationsByServiceAndLayerIndex.TryGetValue((serviceId, layerIndex), out var publication)
            ? publication
            : null;
    }

    public static int? ResolveStorageSrid(this MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Index.StorageSridByStorageLayerId.TryGetValue(storageLayerId, out var srid))
        {
            return srid;
        }

        if (!snapshot.Index.InvalidOrAmbiguousStorageSridLayerIds.Contains(storageLayerId))
        {
            return null;
        }

        if (!snapshot.Index.ResourcesByStorageLayerId.TryGetValue(storageLayerId, out var resource))
        {
            return null;
        }

        var binding = snapshot.Graph.StorageBindings.SingleOrDefault(b =>
            b.StorageLayerId == storageLayerId && b.ResourceId == resource.Metadata.Id);
        if (binding is null || binding.StorageType is not (MetadataV2StorageType.RelationalTable or MetadataV2StorageType.SqlView))
        {
            return null;
        }

        return FeatureStorageMapping.FromMetadata(resource, binding).StorageSrid;
    }

    public static IEnumerable<MetadataV2Field> FieldsWithSemanticRole(
        this MetadataV2Object resource, string semanticRole)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (string.IsNullOrEmpty(semanticRole))
        {
            yield break;
        }
        foreach (var field in resource.SchemaFields)
        {
            for (int i = 0; i < field.SemanticRoles.Count; i++)
            {
                if (string.Equals(field.SemanticRoles[i], semanticRole, StringComparison.OrdinalIgnoreCase))
                {
                    yield return field;
                    break;
                }
            }
        }
    }
}

public readonly record struct MetadataV2StorageResourceResolution(
    MetadataV2Object? Resource,
    string? ConflictDetail)
{
    public bool IsAmbiguous => ConflictDetail is not null;
}
