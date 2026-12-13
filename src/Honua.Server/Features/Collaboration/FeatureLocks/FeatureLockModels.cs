// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Collaboration.FeatureLocks;

namespace Honua.Server.Features.Collaboration.FeatureLocks;

internal sealed record FeatureLockMutationRequest
{
    public required string ServiceName { get; init; }

    public required int LayerId { get; init; }

    public required string FeatureId { get; init; }

    public required string HolderId { get; init; }

    public string? DisplayName { get; init; }

    public string? SessionId { get; init; }

    public string? TenantId { get; init; }

    public int LeaseSeconds { get; init; } = 120;

    // Canonical form on the way in, so a lease claimed with the URL casing the caller
    // happened to use still matches the key every write path evaluates.
    public FeatureRef ToFeatureRef() => FeatureRef.Canonical(ServiceName, LayerId, FeatureId);

    public LockHolder ToHolder(ClaimsPrincipal? principal) =>
        new(HolderId, DisplayName, SessionId, TenantId, ResolvePrincipalName(principal));

    internal static string? ResolvePrincipalName(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(principal.Identity.Name))
        {
            return principal.Identity.Name;
        }

        var fallback = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst("sub")?.Value
            ?? principal.FindFirst("api_key_id")?.Value;
        return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
    }

    public TimeSpan ToLeaseDuration() => TimeSpan.FromSeconds(LeaseSeconds);
}
