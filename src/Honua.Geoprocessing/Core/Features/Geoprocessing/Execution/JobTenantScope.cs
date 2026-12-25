// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing.Execution;

internal static class JobTenantScope
{
    // A scope opened outside a request has no tenant, and the services in it then refuse the layers a tenant owns.
    // The tenant is not marked as a claim, which would tie a multi-tenant administrator's job to that tenant's connections.
    public static IServiceScope CreateScopeForTenant(this IServiceScopeFactory scopeFactory, string? tenantId)
    {
        var scope = scopeFactory.CreateScope();
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            scope.ServiceProvider.GetService<RequestTenantContext>()?.Set(tenantId, TenantContextSource.Header);
        }

        return scope;
    }
}
