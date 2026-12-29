// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Server.Features.Admin;

namespace Honua.Server.Features.Temporal;

// Enforces tenant isolation and per-layer access policies across all temporal history endpoints
// before delegating to ITemporalHistoryService.
internal static class TemporalHistoryAuthorization
{
    internal static async Task<IResult?> AuthorizeAsync(
        HttpContext context,
        string serviceId,
        int layerId,
        bool requireWrite,
        CancellationToken cancellationToken)
    {
        var graphProvider = context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return PlatformDeployAuthority.Deny(context);
        }

        if (string.IsNullOrWhiteSpace(serviceId))
        {
            return NotFound(context, "Service was not found.");
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var service = snapshot.Index.ServicesById.TryGetValue(serviceId, out var byId)
            ? byId
            : snapshot.FindService(serviceId);
        if (service is null || !TenantScopeHelpers.IsTenantVisible(context, resource: null, service))
        {
            return NotFound(context, $"Service '{serviceId}' was not found.");
        }

        var publication = snapshot.FindPublicationByLayerIndex(service.Metadata.Id, layerId);
        if (publication is null)
        {
            return NotFound(context, $"Layer '{layerId}' was not found on service '{serviceId}'.");
        }

        var resource = snapshot.ResolveResource(publication);
        if (resource is null || !TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service))
        {
            return NotFound(context, $"Layer '{layerId}' was not found on service '{serviceId}'.");
        }

        return await AccessPolicyHelpers.RequireResourceAccessAsync(
            context,
            resource,
            service,
            requireWrite ? AccessScope.Write : AccessScope.Read,
            cancellationToken).ConfigureAwait(false);
    }

    private static IResult NotFound(HttpContext context, string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            context,
            StatusCodes.Status404NotFound,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
            detail);
}
