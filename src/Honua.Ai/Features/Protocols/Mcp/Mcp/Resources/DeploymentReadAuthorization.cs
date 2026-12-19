// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp.Resources;

internal static class DeploymentReadAuthorization
{
    public static async Task EnsureAuthorizedAsync(
        HttpContext httpContext,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var adminAuthorized = await OperationAdminAuthorization
            .IsAuthorizedAsync(httpContext, principal, OperationSideEffectClass.ReadOnly, cancellationToken)
            .ConfigureAwait(false);
        var tenantOptions = httpContext.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value;
        if (!adminAuthorized || !PlatformAdminAuthorization.IsAuthorized(principal, tenantOptions))
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Caller is not authorized to read deployment records.",
                resourceType: OperatorResourceType.Deployment,
                operation: OperatorOperation.Read);
        }
    }
}
