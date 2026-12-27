// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

internal interface IImageServerLayerResolver
{
    Task<ImageServerLayerResolution> ResolveFirstAccessibleLayerAsync(
        string serviceId,
        HttpContext context,
        AuthorizationOperation operation,
        CancellationToken cancellationToken,
        bool requirePrimaryRaster = false);

    Task<ImageServerLayerResolution> ValidateLayerAsync(
        int layerId,
        HttpContext context,
        AuthorizationOperation operation,
        CancellationToken cancellationToken);

    Task<ImageServerLayerResolution> ValidatePublicationAsync(
        string serviceId,
        string publicationId,
        int expectedStorageLayerId,
        int? expectedPublicationLayerIndex,
        HttpContext context,
        AuthorizationOperation operation,
        CancellationToken cancellationToken);
}

internal readonly record struct ImageServerLayerResolution(
    int LayerId,
    string? PublicationId,
    int? PublicationLayerIndex,
    IResult? ErrorResult)
{
    public string? ServiceId { get; init; }

    public RasterMergeStrategy MergeStrategy { get; init; }
}

internal sealed class MetadataV2ImageServerLayerResolver(
    IResourceValidator resourceValidator,
    IMetadataV2GraphProvider metadataGraphProvider,
    IRasterStore rasterStore) : IImageServerLayerResolver
{
    public async Task<ImageServerLayerResolution> ResolveFirstAccessibleLayerAsync(
        string serviceId,
        HttpContext context,
        AuthorizationOperation operation,
        CancellationToken cancellationToken,
        bool requirePrimaryRaster = false)
    {
        var serviceResult = await ServiceResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            MetadataV2ServiceProtocols.ImageServer,
            context,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!serviceResult.IsValid)
        {
            return new ImageServerLayerResolution(0, null, null, serviceResult.ErrorResult);
        }

        var service = serviceResult.Service!;
        var snapshot = await metadataGraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var publishedResources = snapshot.PublicationsForService(service.Metadata.Id)
            .Where(publication => snapshot.IsRoutable(publication, MetadataV2ServiceProtocols.ImageServer))
            .Where(publication => TenantScopeHelpers.IsPublicationVisible(
                context, publication, snapshot.ResolveResource(publication), service))
            .Select(publication => new ImageServerPublicationLayer(
                publication,
                snapshot.ResolveStorageLayerId(publication),
                snapshot.ResolveResource(publication)))
            .Where(static publication =>
                publication.StorageLayerId.HasValue
                && publication.Resource is not null)
            .ToArray();

        var layer = default(ImageServerPublicationLayer);
        IResult? firstAccessError = null;
        var hasAuthorizedResource = false;
        foreach (var publication in publishedResources)
        {
            var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
                context,
                publication.Resource!,
                operation,
                service,
                cancellationToken).ConfigureAwait(false);
            if (accessError is not null)
            {
                firstAccessError ??= accessError;
                continue;
            }

            hasAuthorizedResource = true;
            if (!requirePrimaryRaster)
            {
                layer = publication;
                break;
            }

            var raster = await rasterStore.GetPrimaryRasterInfoAsync(
                publication.StorageLayerId!.Value,
                cancellationToken).ConfigureAwait(false);
            if (raster is not null || await HasScannedCogsAsync(context, new(snapshot, publication.Publication, []), cancellationToken).ConfigureAwait(false))
            {
                layer = publication;
                break;
            }
        }

        if (layer.Resource is null || !layer.StorageLayerId.HasValue)
        {
            if (!hasAuthorizedResource && firstAccessError is not null)
            {
                return new ImageServerLayerResolution(0, null, null, firstAccessError);
            }

            return new ImageServerLayerResolution(
                0,
                null,
                null,
                StandardErrorHelpers.CreateNotFound(context, "Image service has no raster layers."));
        }

        return new ImageServerLayerResolution(
            layer.StorageLayerId.Value,
            layer.Publication.Metadata.Id,
            layer.Publication.LayerIndex,
            null)
        {
            ServiceId = service.Metadata.Id,
            MergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(layer.Resource, mosaicRule: null)
        };
    }

    public async Task<ImageServerLayerResolution> ValidateLayerAsync(
        int layerId,
        HttpContext context,
        AuthorizationOperation operation,
        CancellationToken cancellationToken)
    {
        var snapshot = await metadataGraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var candidates = snapshot.Graph.Publications
            .Where(publication => snapshot.IsRoutable(publication, MetadataV2ServiceProtocols.ImageServer))
            .Select(publication => new ImageServerPublishedLayer(
                publication,
                snapshot.ResolveStorageLayerId(publication),
                snapshot.ResolveResource(publication),
                snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) ? service : null))
            // Storage-layer ids collide across stores. The pixels for this route always come
            // from raster storage, so a feature publication on the same id must not supply
            // the access policy.
            .Where(candidate =>
                candidate.StorageLayerId == layerId
                && candidate.Resource is { Type: MetadataV2ObjectType.RasterDataset }
                && TenantScopeHelpers.IsPublicationVisible(context, candidate.Publication, candidate.Resource, candidate.Service))
            .ToArray();

        if (candidates.Length == 0)
        {
            return new ImageServerLayerResolution(
                0,
                null,
                null,
                StandardErrorHelpers.CreateNotFound(context, $"Layer {layerId} not found"));
        }

        var candidate = candidates
            .Where(static candidate =>
                candidate.Service is not null &&
                MetadataV2ServiceProtocols.IsProtocolEnabled(
                    candidate.Service, candidate.Publication, MetadataV2ServiceProtocols.ImageServer))
            .OrderByDescending(static candidate => candidate.Publication.IsPrimary)
            .ThenBy(static candidate => candidate.Service!.Metadata.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (candidate.Resource is null)
        {
            return new ImageServerLayerResolution(
                0,
                null,
                null,
                StandardErrorHelpers.CreateNotFound(context, $"{MetadataV2ServiceProtocols.ImageServer} is not enabled for this service."));
        }

        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context,
            candidate.Resource,
            operation,
            candidate.Service,
            cancellationToken).ConfigureAwait(false);
        if (accessError is not null)
        {
            return new ImageServerLayerResolution(0, null, null, accessError);
        }

        return new ImageServerLayerResolution(
            snapshot.ResolveStorageLayerId(candidate.Publication) ?? layerId,
            candidate.Publication.Metadata.Id,
            candidate.Publication.LayerIndex,
            null)
        {
            ServiceId = candidate.Service!.Metadata.Id,
            MergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(candidate.Resource, mosaicRule: null)
        };
    }

    public async Task<ImageServerLayerResolution> ValidatePublicationAsync(
        string serviceId,
        string publicationId,
        int expectedStorageLayerId,
        int? expectedPublicationLayerIndex,
        HttpContext context,
        AuthorizationOperation operation,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationId);
        ArgumentNullException.ThrowIfNull(context);

        var snapshot = await metadataGraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Index.ServicesById.TryGetValue(serviceId, out var service)
            || !service.IsRoutable()
            || !snapshot.Index.PublicationsById.TryGetValue(publicationId, out var publication)
            || !MetadataV2ServiceProtocols.IsProtocolEnabled(service, publication, MetadataV2ServiceProtocols.ImageServer)
            || !snapshot.IsRoutable(publication, MetadataV2ServiceProtocols.ImageServer)
            || !string.Equals(publication.ServiceId, service.Metadata.Id, StringComparison.Ordinal)
            || publication.LayerIndex != expectedPublicationLayerIndex
            || snapshot.ResolveStorageLayerId(publication) != expectedStorageLayerId
            || snapshot.ResolveResource(publication) is not { } resource
            || !TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service))
        {
            return new ImageServerLayerResolution(
                0,
                null,
                null,
                StandardErrorHelpers.CreateNotFound(context, "Image service publication was not found."));
        }

        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context,
            resource,
            operation,
            service,
            cancellationToken).ConfigureAwait(false);
        if (accessError is not null)
        {
            return new ImageServerLayerResolution(0, null, null, accessError);
        }

        return new ImageServerLayerResolution(
            expectedStorageLayerId,
            publication.Metadata.Id,
            publication.LayerIndex,
            null)
        {
            ServiceId = service.Metadata.Id,
            MergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(resource, mosaicRule: null)
        };
    }

    // A layer whose imagery is only registered cloud COGs serves its raster operations from the COGs.
    private static async Task<bool> HasScannedCogsAsync(HttpContext context, ImageServerCogLayer layer, CancellationToken cancellationToken)
        => (await ImageServerCogRasters.ListScannedAsync(context, layer, cancellationToken).ConfigureAwait(false)).Length > 0;

    private readonly record struct ImageServerPublicationLayer(
        MetadataV2Layer Publication,
        int? StorageLayerId,
        MetadataV2Object? Resource);

    private readonly record struct ImageServerPublishedLayer(
        MetadataV2Layer Publication,
        int? StorageLayerId,
        MetadataV2Object? Resource,
        MetadataV2Service? Service);
}
