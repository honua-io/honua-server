// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization;

namespace Honua.Core.Features.MultiTenancy;

// The tenant whose work this call chain runs outside a request. Every service scope opened while it is set acts for that
// tenant, so a job that opens its own scopes still reaches the layers its submitter's tenant owns.
public static class BackgroundJobTenant
{
    private static readonly AsyncLocal<string?> Ambient = new();

    // A job run under its submitter's security scope already names the tenant.
    public static string? Current => Ambient.Value ?? JobSecurityScope.Current?.Submitter?.TenantId;

    // For a job that carries its tenant but no submitter.
    public static IDisposable Begin(string? tenantId)
    {
        var previous = Ambient.Value;
        Ambient.Value = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId;
        return new Restorer(previous);
    }

    private sealed class Restorer(string? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
