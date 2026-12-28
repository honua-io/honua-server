// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Geometries;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Shared;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using Honua.Infrastructure.Rendering;

using Honua.Core.Features.Metadata.Services;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal sealed partial class Wcs20Handler
{
    private async Task<CoverageListResult> ResolveCoverageListAsync(
        HttpContext context,
        Wcs20RouteScope scope,
        CancellationToken cancellationToken)
    {
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        if (scope.IsLayerScoped)
        {
            var coverage = await ResolveLayerScopedCoverageAsync(
                    context,
                    snapshot,
                    scope,
                    failOnAccessDenied: true,
                    cancellationToken)
                .ConfigureAwait(false);
            if (coverage.Error is not null)
            {
                return new CoverageListResult([], coverage.Error);
            }

            return coverage.Coverage is null
                ? new CoverageListResult(
                    [],
                    Wcs20ErrorResults.CreateNotFound(
                        Wcs20Utilities.ExceptionCodes.NoSuchCoverage,
                        $"Coverage '{scope.LayerId!.Value.ToString(CultureInfo.InvariantCulture)}' was not found.",
                        Wcs20Utilities.Parameters.CoverageId))
                : new CoverageListResult([coverage.Coverage.Value], null,
                    PublishedMetadataProjection.ForCapabilities(snapshot.Graph, coverage.Coverage.Value.Service));
        }

        var service = await ResolveServiceAsync(context, new WcsServiceLookup(snapshot, scope), cancellationToken).ConfigureAwait(false);
        if (service.Error is not null)
        {
            return new CoverageListResult([], service.Error);
        }

        var coverages = new List<WcsCoverage>();
        // Walk publications on the WCS-enabled service, dedupe by resource (prefer
        // IsPrimary) so a resource exposed through multiple publications is listed once,
        // then keep only those backed by a raster the IRasterStore can serve.
        var byResource = new Dictionary<string, (MetadataV2Layer Publication, MetadataV2Object Resource, int StorageLayerId)>(StringComparer.Ordinal);
        foreach (var publication in snapshot.Index.PublicationsByService[service.Service!.Metadata.Id])
        {
            var resource = snapshot.ResolveResource(publication);
            if (!snapshot.IsAdvertisedAndRoutable(publication) ||
                !ServiceProtocols.IsProtocolEnabled(service.Service, publication, WcsProtocolName) ||
                !TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service.Service))
            {
                continue;
            }
            var routableResource = resource!;

            if (!await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context, routableResource, service.Service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var storageLayerId = snapshot.ResolveStorageLayerId(publication, routableResource);
            if (!storageLayerId.HasValue)
            {
                continue;
            }

            if (!byResource.TryGetValue(routableResource.Metadata.Id, out var existing) ||
                (publication.IsPrimary && !existing.Publication.IsPrimary))
            {
                byResource[routableResource.Metadata.Id] = (publication, routableResource, storageLayerId.Value);
            }
        }

        foreach (var entry in byResource.Values.OrderBy(t => t.StorageLayerId))
        {
            var raster = await GetPrimaryRasterWithExtentAsync(entry.StorageLayerId, scope.RasterMetadata, cancellationToken).ConfigureAwait(false);
            if (raster is null)
            {
                continue;
            }

            coverages.Add(new WcsCoverage(entry.Resource, entry.StorageLayerId, raster.Value, service.Service,
                entry.Publication.LayerIndex)
            {
                Descriptive = DescriptiveMetadataResolver.ForDataset(snapshot.Graph, new(entry.Resource, service.Service, entry.Publication)),
            });
        }

        return new CoverageListResult(coverages, null, PublishedMetadataProjection.ForCapabilities(snapshot.Graph, service.Service));
    }

    private async Task<CoverageResolutionResult> ResolveCoverageAsync(
        HttpContext context,
        Wcs20RouteScope scope,
        WcsCoverageIdentifier coverageId,
        CancellationToken cancellationToken)
    {
        if (!coverageId.LayerId.HasValue)
        {
            return new CoverageResolutionResult(null, null);
        }

        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var layerId = coverageId.LayerId.Value;
        if (scope.IsLayerScoped)
        {
            if (layerId != scope.LayerId!.Value)
            {
                return new CoverageResolutionResult(null, null);
            }

            var result = await ResolveLayerScopedCoverageAsync(
                    context,
                    snapshot,
                    scope,
                    failOnAccessDenied: false,
                    cancellationToken)
                .ConfigureAwait(false);
            return new CoverageResolutionResult(result.Coverage, result.Error);
        }

        var service = await ResolveServiceAsync(context, new WcsServiceLookup(snapshot, scope), cancellationToken).ConfigureAwait(false);
        if (service.Error is not null)
        {
            return new CoverageResolutionResult(null, service.Error);
        }

        if (service.Service is null)
        {
            return new CoverageResolutionResult(null, null);
        }

        var publication = snapshot.FindPublicationByLayerIndex(service.Service.Metadata.Id, layerId);
        if (publication is not null &&
            !ServiceProtocols.IsProtocolEnabled(service.Service, publication, WcsProtocolName))
        {
            return new CoverageResolutionResult(null, null);
        }
        if (publication is null)
        {
            foreach (var candidate in snapshot.Index.PublicationsByService[service.Service.Metadata.Id])
            {
                var candidateResource = snapshot.ResolveResource(candidate);
                if (candidateResource is null ||
                    !snapshot.IsRoutable(candidate) ||
                    !ServiceProtocols.IsProtocolEnabled(service.Service, candidate, WcsProtocolName) ||
                    !TenantScopeHelpers.IsPublicationVisible(context, candidate, candidateResource, service.Service) ||
                    !await AccessPolicyHelpers.IsResourceAccessibleAsync(
                        context, candidateResource, service.Service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                if (snapshot.ResolveStorageLayerId(candidate, candidateResource) == layerId)
                {
                    publication = candidate;
                    if (candidate.IsPrimary)
                    {
                        break;
                    }
                }
            }
        }

        if (publication is null)
        {
            return new CoverageResolutionResult(null, null);
        }

        var resource = snapshot.ResolveResource(publication);
        if (!snapshot.IsRoutable(publication) ||
            !TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service.Service) ||
            !await AccessPolicyHelpers.IsResourceAccessibleAsync(
                context, resource!, service.Service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false))
        {
            return new CoverageResolutionResult(null, null);
        }

        var storageLayerId = snapshot.ResolveStorageLayerId(publication, resource);
        if (!storageLayerId.HasValue)
        {
            return new CoverageResolutionResult(null, null);
        }

        var raster = await GetPrimaryRasterWithExtentAsync(storageLayerId.Value, scope.RasterMetadata, cancellationToken).ConfigureAwait(false);
        return raster is null
            ? new CoverageResolutionResult(null, null)
            : new CoverageResolutionResult(new WcsCoverage(resource!, storageLayerId.Value, raster.Value,
                service.Service, publication.LayerIndex)
            {
                Descriptive = DescriptiveMetadataResolver.ForDataset(snapshot.Graph, new(resource!, service.Service, publication)),
            }, null);
    }

    private async Task<LayerCoverageResult> ResolveLayerScopedCoverageAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        Wcs20RouteScope scope,
        bool failOnAccessDenied,
        CancellationToken cancellationToken)
    {
        // Layer-scoped /rest/services/{id:int}/ImageServer/WCS routes don't carry a
        // logical V2 service — they're keyed by the int storage layer handle. Resolve
        // the resource directly from the storage-layer index, with a fallback to
        // publication.LayerIndex for fixtures/graphs that haven't migrated their
        // storage bindings (matches the resolution order used elsewhere in the V2 ports).
        var layerId = scope.LayerId!.Value;
        var (resolved, resource, owningService) = await ResolveResourceForLayerAsync(
            context, snapshot, layerId, cancellationToken).ConfigureAwait(false);
        if (!resolved || resource is null)
        {
            return new LayerCoverageResult(null, null);
        }

        var accessDecision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
            context, resource, owningService, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false);
        if (!accessDecision.IsAllowed)
        {
            return failOnAccessDenied
                ? new LayerCoverageResult(null, CreateAccessDeniedResult(context, accessDecision))
                : new LayerCoverageResult(null, null);
        }

        var raster = await GetPrimaryRasterWithExtentAsync(layerId, scope.RasterMetadata, cancellationToken).ConfigureAwait(false);
        return raster is null
            ? new LayerCoverageResult(null, null)
            : new LayerCoverageResult(new WcsCoverage(resource, layerId, raster.Value, owningService)
            {
                Descriptive = DescriptiveMetadataResolver.ForDataset(snapshot.Graph, new(resource, owningService)),
            }, null);
    }
}
