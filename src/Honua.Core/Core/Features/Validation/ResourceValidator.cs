// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;

namespace Honua.Core.Features.Validation;

public sealed class ResourceValidator : IResourceValidator
{
    private readonly IMetadataV2GraphProvider _v2Provider;

    public ResourceValidator(IMetadataV2GraphProvider v2Provider)
    {
        _v2Provider = v2Provider ?? throw new ArgumentNullException(nameof(v2Provider));
    }

    public async Task<ResourceValidationResult<MetadataV2Object>> ValidateStorageLayerV2Async(
        int storageLayerId,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await RequireV2SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var target = snapshot.ResolveStorageResource(storageLayerId);
        if (target.IsAmbiguous)
        {
            return ResourceValidationResult.AmbiguousIdentifier<MetadataV2Object>(target.ConflictDetail!);
        }
        var resource = target.Resource;
        return resource is null
            ? ResourceValidationResult.NotFound<MetadataV2Object>(
                ErrorMessages.NotFound.FormatLayer(storageLayerId))
            : ResourceValidationResult.Success(resource);
    }

    public async Task<ResourceValidationResult<MetadataV2Object>> ValidateLayerV2Async(
        int layerId,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await RequireV2SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var byStorage = snapshot.ResolveStorageResource(layerId);
        if (byStorage.IsAmbiguous)
        {
            return ResourceValidationResult.AmbiguousIdentifier<MetadataV2Object>(byStorage.ConflictDetail!);
        }

        if (byStorage.Resource is not null)
        {
            return ResourceValidationResult.Success(byStorage.Resource);
        }

        return ResolveUniqueLayerIndex(snapshot, layerId);
    }

    private static ResourceValidationResult<MetadataV2Object> ResolveUniqueLayerIndex(
        MetadataV2GraphSnapshot snapshot,
        int layerId)
    {
        var matches = snapshot.Graph.Publications
            .Where(candidate => candidate.LayerIndex == layerId && snapshot.IsRoutable(candidate))
            .Select(candidate => (Publication: candidate, Resource: snapshot.ResolveResource(candidate)))
            .Where(entry => entry.Resource is not null)
            .ToArray();

        if (matches.Length == 0)
        {
            return ResourceValidationResult.NotFound<MetadataV2Object>(
                ErrorMessages.NotFound.FormatLayer(layerId));
        }

        var distinctResources = matches
            .Select(static entry => entry.Resource!)
            .DistinctBy(static resource => resource.Metadata.Id)
            .ToArray();

        if (distinctResources.Length == 1)
        {
            return ResourceValidationResult.Success(distinctResources[0]);
        }

        var serviceNames = matches
            .Select(entry => snapshot.Index.ServicesById.TryGetValue(entry.Publication.ServiceId, out var service)
                && !string.IsNullOrWhiteSpace(service.Metadata.Name)
                    ? service.Metadata.Name
                    : entry.Publication.ServiceId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .Select(static name => $"'{name}'");

        return ResourceValidationResult.AmbiguousIdentifier<MetadataV2Object>(
            $"Layer index {layerId} is ambiguous across multiple services ({string.Join(", ", serviceNames)}). Use the storage layer id or a service-scoped route.");
    }

    public async Task<ResourceValidationResult<MetadataV2Object>> ValidateCollectionV2Async(
        string collectionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collectionId))
        {
            return ResourceValidationResult.InvalidIdentifier<MetadataV2Object>(
                ErrorMessages.Validation.CollectionIdRequired);
        }

        var snapshot = await RequireV2SnapshotAsync(cancellationToken).ConfigureAwait(false);

        // Match by resource name (case-insensitive) or resource id. Resources retired by
        // admin-disable are treated as missing so disabled layers 404 on the collection
        // routes too (the integer fallback below applies the same lifecycle filtering).
        foreach (var resource in snapshot.Graph.Resources)
        {
            if (resource.Status.Lifecycle == MetadataV2LifecycleStatus.Retired)
            {
                continue;
            }

            if (string.Equals(resource.Metadata.Name, collectionId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(resource.Metadata.Id, collectionId, StringComparison.Ordinal))
            {
                return ResourceValidationResult.Success(resource);
            }
        }

        // A numeric collection id resolves strictly as the storage layer id published in the
        // collections list; falling back to per-service layer indexes across services would
        // silently serve a different layer after a delete or disable.
        if (int.TryParse(collectionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var storageLayerId))
        {
            var byStorage = await ValidateStorageLayerV2Async(storageLayerId, cancellationToken).ConfigureAwait(false);
            if (byStorage.IsValid || byStorage.ErrorCode == ResourceValidationError.AmbiguousIdentifier)
            {
                return byStorage;
            }
        }

        return ResourceValidationResult.NotFound<MetadataV2Object>(
            ErrorMessages.NotFound.FormatCollection(collectionId));
    }

    public Task<ResourceValidationResult<MetadataV2Service>> ValidateServiceV2Async(
        string serviceId,
        CancellationToken cancellationToken = default)
        => ValidateServiceCoreAsync(serviceId, requiredProtocol: null, cancellationToken);

    public Task<ResourceValidationResult<MetadataV2Service>> ValidateServiceV2Async(
        string serviceId,
        string requiredProtocol,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requiredProtocol);
        return ValidateServiceCoreAsync(serviceId, requiredProtocol, cancellationToken);
    }

    private async Task<ResourceValidationResult<MetadataV2Service>> ValidateServiceCoreAsync(
        string serviceId,
        string? requiredProtocol,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(serviceId))
        {
            return ResourceValidationResult.InvalidIdentifier<MetadataV2Service>(
                ErrorMessages.Validation.ServiceIdRequired);
        }

        var snapshot = await RequireV2SnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (requiredProtocol is not null)
        {
            var protocolService = ResolveServiceForProtocol(snapshot, serviceId, requiredProtocol);
            return protocolService is not null
                ? ResourceValidationResult.Success(protocolService, snapshot)
                : ResourceValidationResult.NotFound<MetadataV2Service>(
                    ErrorMessages.NotFound.FormatService(serviceId));
        }

        if (snapshot.Index.ServicesById.TryGetValue(serviceId, out var byId))
        {
            return byId.IsRoutable()
                ? ResourceValidationResult.Success(byId, snapshot)
                : ResourceValidationResult.NotFound<MetadataV2Service>(
                    ErrorMessages.NotFound.FormatService(serviceId));
        }
        if (snapshot.Index.ServicesByName.TryGetValue(serviceId, out var byName) && byName.IsRoutable())
        {
            return ResourceValidationResult.Success(byName, snapshot);
        }
        return ResourceValidationResult.NotFound<MetadataV2Service>(
            ErrorMessages.NotFound.FormatService(serviceId));
    }

    private static MetadataV2Service? ResolveServiceForProtocol(
        MetadataV2GraphSnapshot snapshot,
        string serviceId,
        string requiredProtocol)
    {
        if (snapshot.Index.ServicesById.TryGetValue(serviceId, out var exactId))
        {
            return exactId.IsRoutable() && ServiceProtocols.IsProtocolEnabled(exactId, requiredProtocol)
                ? exactId
                : null;
        }

        var matchingServices = snapshot.Graph.Services
            .Where(service =>
                service.IsRoutable() &&
                string.Equals(service.Metadata.Name, serviceId, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var candidates = matchingServices
            .Where(service => ServiceProtocols.IsProtocolEnabled(service, requiredProtocol))
            .ToArray();

        if (string.Equals(requiredProtocol, ServiceProtocols.GPServer, StringComparison.OrdinalIgnoreCase))
        {
            var geoprocessingServices = candidates
                .Where(IsDedicatedGpService)
                .ToArray();
            if (geoprocessingServices.Length == 1)
            {
                return geoprocessingServices[0];
            }

            if (geoprocessingServices.Length > 1)
            {
                candidates = geoprocessingServices;
            }
        }

        var preferred = candidates
            .Where(service => snapshot.Index.PublicationsByService[service.Metadata.Id]
                .Any(publication =>
                    snapshot.IsRoutable(publication) &&
                    ServiceProtocols.IsPreferredPublicationType(requiredProtocol, publication.PublicationType)))
            .ToArray();
        if (preferred.Length == 1)
        {
            return preferred[0];
        }

        var compatible = candidates
            .Where(service => snapshot.Index.PublicationsByService[service.Metadata.Id]
                .Any(publication =>
                    snapshot.IsRoutable(publication) &&
                    IsPublicationTypeCompatible(requiredProtocol, publication.PublicationType)))
            .ToArray();
        if (compatible.Length == 1)
        {
            return compatible[0];
        }

        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static bool IsDedicatedGpService(MetadataV2Service service)
        => service.Route?.TrimEnd('/').EndsWith("/GPServer", StringComparison.OrdinalIgnoreCase) == true;

    public Task<ResourceValidationResult<MetadataV2ServiceLayerTriple>> ValidateServiceLayerV2Async(
        string serviceId,
        int layerId,
        CancellationToken cancellationToken = default)
        => ValidateServiceLayerCoreAsync(serviceId, layerId, requiredProtocol: null, cancellationToken);

    public Task<ResourceValidationResult<MetadataV2ServiceLayerTriple>> ValidateServiceLayerV2Async(
        string serviceId,
        int layerId,
        string requiredProtocol,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requiredProtocol);
        return ValidateServiceLayerCoreAsync(serviceId, layerId, requiredProtocol, cancellationToken);
    }

    private async Task<ResourceValidationResult<MetadataV2ServiceLayerTriple>> ValidateServiceLayerCoreAsync(
        string serviceId,
        int layerId,
        string? requiredProtocol,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(serviceId))
        {
            return ResourceValidationResult.InvalidIdentifier<MetadataV2ServiceLayerTriple>(
                ErrorMessages.Validation.ServiceIdRequired);
        }

        var snapshot = await RequireV2SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var serviceExists = snapshot.Index.ServicesById.TryGetValue(serviceId, out var exactService)
            ? exactService.IsRoutable() &&
              (requiredProtocol is null || ServiceProtocols.IsProtocolEnabled(exactService, requiredProtocol))
            : snapshot.Graph.Services.Any(service =>
                service.IsRoutable() &&
                (requiredProtocol is null || ServiceProtocols.IsProtocolEnabled(service, requiredProtocol)) &&
                string.Equals(service.Metadata.Name, serviceId, StringComparison.OrdinalIgnoreCase));
        if (!serviceExists)
        {
            return ResourceValidationResult.NotFound<MetadataV2ServiceLayerTriple>(
                ErrorMessages.NotFound.FormatService(serviceId));
        }

        var service = ResolveServiceForLayer(snapshot, serviceId, layerId, requiredProtocol);
        if (service is null)
        {
            return ResourceValidationResult.NotFound<MetadataV2ServiceLayerTriple>(
                ErrorMessages.NotFound.FormatLayerInService(layerId, serviceId));
        }

        foreach (var candidate in snapshot.Index.PublicationsByService[service.Metadata.Id]
                     .Where(pub => pub.LayerIndex == layerId &&
                                   (requiredProtocol is null ||
                                    IsServedThrough(requiredProtocol, pub)))
                     .OrderByDescending(pub => requiredProtocol is not null &&
                         ServiceProtocols.IsPreferredPublicationType(requiredProtocol, pub.PublicationType))
                     .Select(pub => (Publication: pub, Resource: snapshot.ResolveResource(pub)))
                     .Where(candidate => snapshot.IsRoutable(candidate.Publication)))
        {
            // Disabled (admin-disabled) publications/resources are flipped to
            // MetadataV2LifecycleStatus.Retired — skip them so the protocol routes
            // 404 the layer instead of serving stale metadata for a disabled layer.
            return ResourceValidationResult.Success(
                new MetadataV2ServiceLayerTriple(service, candidate.Publication, candidate.Resource!)
                {
                    StorageLayerId = snapshot.ResolveStorageLayerId(candidate.Publication, candidate.Resource),
                    Snapshot = snapshot
                });
        }
        return ResourceValidationResult.NotFound<MetadataV2ServiceLayerTriple>(
            ErrorMessages.NotFound.FormatLayerInService(layerId, serviceId));
    }

    private static MetadataV2Service? ResolveServiceForLayer(
        MetadataV2GraphSnapshot snapshot,
        string serviceId,
        int layerId,
        string? requiredProtocol)
    {
        if (requiredProtocol is null)
        {
            if (snapshot.Index.ServicesById.TryGetValue(serviceId, out var byId))
            {
                return byId.IsRoutable() ? byId : null;
            }

            return snapshot.Index.ServicesByName.TryGetValue(serviceId, out var byName) && byName.IsRoutable()
                ? byName
                : null;
        }

        // Several protocol-specific services may intentionally share one public route name.
        // Resolve against the publication surface requested by the route instead of the
        // first-wins ServicesByName index, otherwise a preceding aggregate/OGC service can
        // make a FeatureServer request serve the wrong resource.
        var matchingServices = snapshot.Graph.Services
            .Where(service =>
                string.Equals(service.Metadata.Name, serviceId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(service.Metadata.Id, serviceId, StringComparison.Ordinal))
            .ToArray();

        // An exact graph identity has the same precedence as the service-root route. Select it
        // before protocol and layer filtering so a disabled protocol or absent layer remains a 404
        // on that service instead of falling through to a different service whose display name
        // collides with the id.
        var exactId = matchingServices.FirstOrDefault(service =>
            string.Equals(service.Metadata.Id, serviceId, StringComparison.Ordinal));
        if (exactId is not null)
        {
            return ServiceProtocols.IsProtocolEnabled(exactId, requiredProtocol) ? exactId : null;
        }

        var protocolServices = matchingServices
            .Where(service => ServiceProtocols.IsProtocolEnabled(service, requiredProtocol))
            .ToArray();

        var candidates = protocolServices
            .Where(service => snapshot.Index.PublicationsByService[service.Metadata.Id]
                .Any(publication =>
                    publication.LayerIndex == layerId &&
                    snapshot.IsRoutable(publication) &&
                    IsServedThrough(requiredProtocol, publication)))
            .ToArray();

        // Prefer a service with the protocol's canonical publication type when one exists.
        // MapServer also serves feature publications created by the standard admin publish path,
        // but that compatibility fallback must not eclipse a dedicated map publication sharing the
        // same public service name.
        var preferred = candidates
            .Where(service => snapshot.Index.PublicationsByService[service.Metadata.Id]
                .Any(publication =>
                    publication.LayerIndex == layerId &&
                    snapshot.IsRoutable(publication, requiredProtocol) &&
                    ServiceProtocols.IsPreferredPublicationType(requiredProtocol, publication.PublicationType)))
            .ToArray();
        var scopedCandidates = preferred.Length > 0 ? preferred : candidates;
        return scopedCandidates.Length == 1 ? scopedCandidates[0] : null;
    }

    private static bool IsServedThrough(string protocol, MetadataV2Layer publication)
        => !ServiceProtocols.IsDisabledOnLayer(publication, protocol) &&
           IsPublicationTypeCompatible(protocol, publication.PublicationType);

    private static bool IsPublicationTypeCompatible(
        string protocol,
        MetadataV2LayerType publicationType)
        => ServiceProtocols.IsPreferredPublicationType(protocol, publicationType) ||
           // MapServer draws and VectorTileServer tiles feature layers, so a split
           // service's feature publication can answer either protocol.
           ((string.Equals(protocol, ServiceProtocols.MapServer, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(protocol, ServiceProtocols.VectorTileServer, StringComparison.OrdinalIgnoreCase)) &&
            publicationType == MetadataV2LayerType.EsriFeatureLayer);

    private async Task<MetadataV2GraphSnapshot> RequireV2SnapshotAsync(CancellationToken cancellationToken)
    {
        return await _v2Provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
    }
}
