// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Tiles;

internal sealed record TileExportJobServiceDependencies
{
    public required TimeProvider TimeProvider { get; init; }
    public required IOptions<CloudStorageOptions> StorageOptions { get; init; }
    public required ILogger<TileExportJobService> Logger { get; init; }
    public IExecutionJobStore? JobStore { get; init; }
    public IJobQueue? JobQueue { get; init; }
    public ICloudFileStorage? Storage { get; init; }
    public IExecutionAdmissionEvaluator? AdmissionEvaluator { get; init; }
    public ExecutionAdmissionCoordinator? AdmissionCoordinator { get; init; }
    public IOptions<RbacOptions>? RbacOptions { get; init; }
    public ITenantContext? TenantContext { get; init; }
    public IPrincipalMembershipSource? PrincipalMembershipSource { get; init; }
    public ISchemaContext? SchemaContext { get; init; }
    public ILayerAccessAuthorizer? LayerAccessAuthorizer { get; init; }
    public IMetadataV2GraphProvider? MetadataGraphProvider { get; init; }
}

internal sealed partial class TileExportJobService
{
    private async Task<JobSecurityContext> CaptureSubmitterContextAsync(
        ClaimsPrincipal principal,
        string principalId,
        CancellationToken cancellationToken)
    {
        var membershipManaged = await JobSecurityContextCapture
            .IsManagedMembershipAsync(principal, _principalMembershipSource, cancellationToken)
            .ConfigureAwait(false);
        var captured = JobSecurityContextCapture.Capture(
            principal, _rbacOptions, _tenantContext, membershipManaged);
        captured = captured with { PrincipalId = principalId };

        var activeSchema = (_schemaContext?.CurrentSchema ?? SchemaContext.AmbientCurrentSchema)?.Trim();
        if (string.IsNullOrWhiteSpace(activeSchema))
        {
            return captured;
        }

        var claims = captured.Claims
            .Where(static claim => !string.Equals(claim.Type, JobSecurityContextClaimTypes.ActiveSchema, StringComparison.OrdinalIgnoreCase))
            .Append(new JobSecurityClaim(JobSecurityContextClaimTypes.ActiveSchema, activeSchema))
            .ToArray();
        return captured with { Claims = claims };
    }

    private async Task EnsureCurrentSourceAccessAsync(
        TileExportJobPlan plan,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        if (_layerAccessAuthorizer is null)
        {
            return;
        }

        if (plan.SourceKind == TileExportSourceKind.Map && plan.Source is TileExportMapSourceDescriptor)
        {
            await EnsureCurrentMapAccessAsync(plan, principal, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (plan.SourceKind == TileExportSourceKind.Raster && plan.Source is TileExportRasterSourceDescriptor raster)
        {
            await EnsureCurrentRasterAccessAsync(raster, principal, cancellationToken).ConfigureAwait(false);
            return;
        }

        throw new TileExportForbiddenException("Access to the exported tile source could not be verified.");
    }

    private async Task EnsureCurrentMapAccessAsync(
        TileExportJobPlan plan,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        if (_metadataGraphProvider is null || plan.Source is not TileExportMapSourceDescriptor map)
        {
            throw new TileExportForbiddenException("Access to the exported map source could not be verified.");
        }

        var snapshot = await _metadataGraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var service = ResolveMapServerService(snapshot, TileExportSourceResourceId.Resolve(plan))
            ?? throw new TileExportForbiddenException("The exported map service is no longer available to this principal.");

        var tenantId = JobSecurityContextCapture.Capture(principal, _rbacOptions, _tenantContext).TenantId;
        var publicationsByLayerId = snapshot
            .LayersServedThrough(service, (ServiceProtocols.MapServer, tenantId))
            .ToDictionary(static publication => publication.LayerIndex!.Value);

        foreach (var layer in map.Layers)
        {
            if (!int.TryParse(layer.LayerId, NumberStyles.None, CultureInfo.InvariantCulture, out var layerIndex)
                || !publicationsByLayerId.TryGetValue(layerIndex, out var publication)
                || snapshot.ResolveResource(publication) is not { } resource)
            {
                throw new TileExportForbiddenException("An exported map layer is no longer accessible to this principal.");
            }

            var decision = await _layerAccessAuthorizer!
                .AuthorizePublicationAsync(principal, publication, resource, service, AuthorizationOperation.Export, cancellationToken)
                .ConfigureAwait(false);
            if (!decision.IsAllowed)
            {
                throw new TileExportForbiddenException("Access to the exported map layer is no longer permitted.");
            }
        }
    }

    private async Task EnsureCurrentRasterAccessAsync(
        TileExportRasterSourceDescriptor raster,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        if (!int.TryParse(raster.LayerId, NumberStyles.None, CultureInfo.InvariantCulture, out var layerId))
        {
            throw new TileExportForbiddenException("The exported raster layer could not be resolved.");
        }

        var decision = await _layerAccessAuthorizer!
            .AuthorizeRasterLayerAsync(principal, layerId, AuthorizationOperation.Export, cancellationToken)
            .ConfigureAwait(false);
        if (!decision.IsAllowed)
        {
            throw new TileExportForbiddenException("Access to the exported raster layer is no longer permitted.");
        }
    }

    private static MetadataV2Service? ResolveMapServerService(
        MetadataV2GraphSnapshot snapshot,
        string serviceId)
    {
        if (snapshot.Index.ServicesById.TryGetValue(serviceId, out var exactId))
        {
            return exactId.IsRoutable() && ServiceProtocols.IsProtocolEnabled(exactId, ServiceProtocols.MapServer)
                ? exactId
                : null;
        }

        var candidates = snapshot.Graph.Services
            .Where(service =>
                service.IsRoutable()
                && string.Equals(service.Metadata.Name, serviceId, StringComparison.OrdinalIgnoreCase)
                && ServiceProtocols.IsProtocolEnabled(service, ServiceProtocols.MapServer))
            .ToArray();
        if (candidates.Length <= 1)
        {
            return candidates.Length == 1 ? candidates[0] : null;
        }

        var preferred = candidates
            .Where(service => snapshot.PublicationsForService(service.Metadata.Id)
                .Any(publication =>
                    snapshot.IsRoutable(publication, ServiceProtocols.MapServer)
                    && ServiceProtocols.IsPreferredPublicationType(ServiceProtocols.MapServer, publication.PublicationType)))
            .ToArray();
        return preferred.Length == 1 ? preferred[0] : null;
    }
}
