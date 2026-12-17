// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Infrastructure.Authentication;

internal static partial class AccessPolicyHelpers
{
    internal sealed class ResourceAccessRefreshContext
    {
        internal required ClaimsPrincipal Principal { get; init; }

        internal required IServiceProvider Services { get; init; }

        internal string? TenantId { get; init; }

        internal required IDictionary<object, object?> Cache { get; init; }
    }

    // Live-stream security refreshes keep the admitted HttpContext alive for the whole stream.
    // Evaluate against a fresh DI scope and per-refresh cache so revoked RBAC role grants are
    // never served from HttpContext.Items cached at admission.
    internal static ResourceAccessRefreshContext CreateRefreshContext(
        HttpContext context, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(services);
        return new ResourceAccessRefreshContext
        {
            Principal = context.User,
            Services = services,
            TenantId = TenantScopeHelpers.ResolveRequestTenantId(context),
            Cache = new Dictionary<object, object?>()
        };
    }

    internal static async Task<bool> IsResourceAccessibleWithScopeAsync(
        ResourceAccessRefreshContext refresh,
        (MetadataV2Object Resource, MetadataV2Service? Service) target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(refresh);
        ArgumentNullException.ThrowIfNull(target.Resource);
        var decision = await EvaluateResourceAccessCoreAsync(
            refresh.Services,
            refresh.Principal,
            refresh.TenantId,
            applyTenantScope: true,
            target.Resource,
            target.Service,
            AuthorizationOperation.Query,
            cancellationToken,
            requestCache: refresh.Cache).ConfigureAwait(false);
        return decision.IsAllowed;
    }
}
