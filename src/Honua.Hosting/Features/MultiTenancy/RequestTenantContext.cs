// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.MultiTenancy.Abstractions;

namespace Honua.Infrastructure.MultiTenancy;

internal sealed class RequestTenantContext : ITenantContext
{
    public string? TenantId { get; private set; }

    public TenantContextSource Source { get; private set; } = TenantContextSource.Anonymous;

    // A background job's scope starts with the job's tenant. It is not marked as a claim, which would tie a multi-tenant
    // administrator's job to that tenant's connections.
    public RequestTenantContext()
    {
        if (BackgroundJobTenant.Current is { } jobTenant && !string.IsNullOrWhiteSpace(jobTenant))
        {
            Set(jobTenant, TenantContextSource.Header);
        }
    }

    internal bool IncludesLegacyUnassigned { get; private set; }

    internal void SetSingleTenantDefault(string? tenantId)
    {
        Set(tenantId, tenantId is null ? TenantContextSource.Anonymous : TenantContextSource.Default);
        IncludesLegacyUnassigned = true;
    }

    public void Set(string? tenantId, TenantContextSource source)
    {
        TenantId = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId;
        Source = source;
        IncludesLegacyUnassigned = false;
    }

    public bool RequireTenantId(out string tenantId, out string? reason)
    {
        if (!string.IsNullOrWhiteSpace(TenantId))
        {
            tenantId = TenantId!;
            reason = null;
            return true;
        }

        tenantId = string.Empty;
        reason = Source switch
        {
            TenantContextSource.Anonymous => "anonymous request and no default tenant configured",
            TenantContextSource.Claim => "tenant claim missing from principal",
            TenantContextSource.Header => "tenant header missing or rejected",
            TenantContextSource.Default => "default tenant not configured",
            _ => "no tenant context resolved",
        };
        return false;
    }
}
