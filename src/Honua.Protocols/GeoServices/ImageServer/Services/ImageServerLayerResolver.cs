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
using Honua.Infrastructure.SharedCaching;
using AccessDecision = Honua.Core.Features.Security.Domain.AccessDecision;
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
    private static readonly AuthorizationOperation[] ImageServerReadOperations =
    [
        AuthorizationOperation.Metadata,
        AuthorizationOperation.Query,
        AuthorizationOperation.Export,
    ];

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
        var candidates = OrderPublishedRasterLayers(snapshot, service, context);
        var selection = await SelectConsistentLayerAsync(
            new LayerSelectionRequest
            {
                Context = context,
                Service = service,
                Candidates = candidates,
                Operation = operation,
            },
            cancellationToken).ConfigureAwait(false);
        if (selection.ErrorResult is not null)
        {
            return new ImageServerLayerResolution(0, null, null, selection.ErrorResult);
        }

        var layer = selection.Layer;
        if (requirePrimaryRaster
            && !await HasPrimaryRasterOrScannedCogAsync(context, (snapshot, layer), cancellationToken).ConfigureAwait(false))
        {
            return CreateNoRasterLayersResolution(context);
        }

        return new ImageServerLayerResolution(
            layer.StorageLayerId!.Value,
            layer.Publication.Metadata.Id,
            layer.Publication.LayerIndex,
            null)
        {
            ServiceId = service.Metadata.Id,
            MergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(layer.Resource, mosaicRule: null)
        };
    }

    private static ImageServerPublicationLayer[] OrderPublishedRasterLayers(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        HttpContext context)
        => snapshot.PublicationsForService(service.Metadata.Id)
            .Where(publication => snapshot.IsRoutable(publication, MetadataV2ServiceProtocols.ImageServer))
            .Where(publication => TenantScopeHelpers.IsPublicationVisible(
                context, publication, snapshot.ResolveResource(publication), service))
            .Select(publication => new ImageServerPublicationLayer(
                publication,
                snapshot.ResolveStorageLayerId(publication),
                snapshot.ResolveResource(publication)))
            .Where(static candidate =>
                candidate.StorageLayerId.HasValue
                && candidate.Resource is { Type: MetadataV2ObjectType.RasterDataset })
            .OrderByDescending(static candidate => candidate.Publication.IsPrimary)
            .ThenBy(static candidate => candidate.Publication.LayerIndex ?? int.MaxValue)
            .ThenBy(static candidate => candidate.Publication.Metadata.Id, StringComparer.Ordinal)
            .ToArray();

    // Selects one consistent image layer per service and caller across all ImageServer operations.
    // A layer accessible for another ImageServer operation locks the service to that layer rather
    // than silently falling through to a secondary layer when the requested operation is denied.
    private static async Task<LayerSelectionOutcome> SelectConsistentLayerAsync(
        LayerSelectionRequest request,
        CancellationToken cancellationToken)
    {
        var tenantId = TenantScopeHelpers.ResolveRequestTenantId(request.Context);
        AccessDecision? firstDeniedDecision = null;
        foreach (var candidate in request.Candidates)
        {
            var decision = await EvaluateOperationDecisionAsync(
                request.Context, (tenantId, request.Service, candidate.Resource!, request.Operation), cancellationToken)
                .ConfigureAwait(false);
            if (decision.IsAllowed)
            {
                ResponseAccessVerdict.ObserveGrant(request.Context, decision);
                return new LayerSelectionOutcome(candidate, null);
            }

            if (await IsAccessibleForOtherImageOperationAsync(
                request.Context, (tenantId, request.Service, candidate.Resource!, request.Operation), cancellationToken)
                .ConfigureAwait(false))
            {
                return new LayerSelectionOutcome(default, AccessPolicyHelpers.CreateAccessDeniedResult(request.Context, decision));
            }

            firstDeniedDecision ??= decision;
        }

        return firstDeniedDecision is { } denied
            ? new LayerSelectionOutcome(default, AccessPolicyHelpers.CreateAccessDeniedResult(request.Context, denied))
            : new LayerSelectionOutcome(default, StandardErrorHelpers.CreateNotFound(request.Context, "Image service has no raster layers."));
    }

    private static async Task<bool> IsAccessibleForOtherImageOperationAsync(
        HttpContext context,
        (string? TenantId, MetadataV2Service Service, MetadataV2Object Dataset, AuthorizationOperation ExcludedOperation) check,
        CancellationToken cancellationToken)
    {
        foreach (var candidateOperation in ImageServerReadOperations)
        {
            if (candidateOperation == check.ExcludedOperation)
            {
                continue;
            }

            var otherDecision = await EvaluateOperationDecisionAsync(
                context, (check.TenantId, check.Service, check.Dataset, candidateOperation), cancellationToken)
                .ConfigureAwait(false);
            if (otherDecision.IsAllowed)
            {
                return true;
            }
        }

        return false;
    }

    private static Task<AccessDecision> EvaluateOperationDecisionAsync(
        HttpContext context,
        (string? TenantId, MetadataV2Service Service, MetadataV2Object Dataset, AuthorizationOperation Operation) check,
        CancellationToken cancellationToken)
        => AccessPolicyHelpers.EvaluateResourceAccessCoreAsync(
            context.RequestServices,
            context.User,
            check.TenantId,
            applyTenantScope: true,
            check.Dataset,
            check.Service,
            check.Operation,
            cancellationToken,
            requestCache: context.Items);

    private async Task<bool> HasPrimaryRasterOrScannedCogAsync(
        HttpContext context,
        (MetadataV2GraphSnapshot Snapshot, ImageServerPublicationLayer Layer) target,
        CancellationToken cancellationToken)
    {
        var raster = await rasterStore.GetPrimaryRasterInfoAsync(
            target.Layer.StorageLayerId!.Value,
            cancellationToken).ConfigureAwait(false);
        return raster is not null
            || await HasScannedCogsAsync(context, new(target.Snapshot, target.Layer.Publication, []), cancellationToken).ConfigureAwait(false);
    }

    private static ImageServerLayerResolution CreateNoRasterLayersResolution(HttpContext context)
        => new(0, null, null, StandardErrorHelpers.CreateNotFound(context, "Image service has no raster layers."));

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

    private sealed class LayerSelectionRequest
    {
        public required HttpContext Context { get; init; }
        public required MetadataV2Service Service { get; init; }
        public required ImageServerPublicationLayer[] Candidates { get; init; }
        public required AuthorizationOperation Operation { get; init; }
    }

    private readonly record struct LayerSelectionOutcome(
        ImageServerPublicationLayer Layer,
        IResult? ErrorResult);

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
