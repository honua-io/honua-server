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
            return null;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var service = snapshot.Index.ServicesById.TryGetValue(serviceId, out var byId)
            ? byId
            : snapshot.FindService(serviceId);
        if (service is null)
        {
            return null;
        }

        if (!TenantScopeHelpers.IsTenantVisible(context, resource: null, service))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                $"Service '{serviceId}' was not found.");
        }

        var publication = snapshot.FindPublicationByLayerIndex(service.Metadata.Id, layerId);
        if (publication is null)
        {
            return null;
        }

        var resource = snapshot.ResolveResource(publication);
        if (!TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                $"Layer '{layerId}' was not found on service '{serviceId}'.");
        }

        if (resource is not null)
        {
            var accessDenied = await AccessPolicyHelpers.RequireResourceAccessAsync(
                context,
                resource,
                service,
                requireWrite ? AccessScope.Write : AccessScope.Read,
                cancellationToken).ConfigureAwait(false);
            if (accessDenied is not null)
            {
                return accessDenied;
            }
        }

        return null;
    }
}
