// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Protocols.Zarr;

internal sealed record ZarrTileCacheKeyRequest
{
    public required string TenantAuthKey { get; init; }
    public required long StoreId { get; init; }
    public string? RootVersion { get; init; }
    public required int LayerId { get; init; }
    public required string TileMatrixSetId { get; init; }
    public required int Z { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required string Variable { get; init; }
    public string? Datetime { get; init; }
    public int? VerticalIndex { get; init; }
    public string? RenderSpecHash { get; init; }
}

// Builds a deterministic, tenant-and-auth-partitioned cache identity for Zarr datacube tiles.
// Default-spec requests omit the renderSpec segment so pre-change keys remain byte-identical.
internal static class ZarrTileCacheKey
{
    private static readonly string[] RoleClaimTypes = [ClaimTypes.Role, "role", "roles"];
    private static readonly string[] PermissionClaimTypes = ["permission", "scope", "scp"];
    private static readonly string[] GroupClaimTypes = ["group", "groups"];

    internal static string BuildPayload(ZarrTileCacheKeyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var payload = string.Join(
            '|',
            "zarr-tile-v1",
            request.TenantAuthKey,
            request.StoreId.ToString(CultureInfo.InvariantCulture),
            request.RootVersion ?? string.Empty,
            request.LayerId.ToString(CultureInfo.InvariantCulture),
            request.TileMatrixSetId,
            request.Z.ToString(CultureInfo.InvariantCulture),
            request.X.ToString(CultureInfo.InvariantCulture),
            request.Y.ToString(CultureInfo.InvariantCulture),
            request.Variable,
            request.Datetime ?? string.Empty,
            request.VerticalIndex?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

        return string.IsNullOrWhiteSpace(request.RenderSpecHash)
            ? payload
            : $"{payload}|renderSpec={request.RenderSpecHash.Trim().ToLowerInvariant()}";
    }

    internal static string BuildDigest(ZarrTileCacheKeyRequest request)
    {
        var bytes = Encoding.UTF8.GetBytes(BuildPayload(request));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    internal static string BuildETag(ZarrTileCacheKeyRequest request)
    {
        var digest = BuildDigest(request);
        return string.Create(CultureInfo.InvariantCulture, $"W/\"{digest[..32]}\"");
    }

    internal static string ResolveTenantAuthKey(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var tenantId = context.RequestServices?.GetService<ITenantContext>()?.TenantId ?? string.Empty;
        var activeSchema = SchemaContext.AmbientCurrentSchema
            ?? context.RequestServices?.GetService<ISchemaContext>()?.CurrentSchema
            ?? string.Empty;
        var identitySegment = FormatCallerIdentitySegment(context.User);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"tenant:{tenantId.Length}:{tenantId}|schema:{activeSchema.Length}:{activeSchema}|{identitySegment}");
    }

    private static string FormatCallerIdentitySegment(ClaimsPrincipal? principal)
    {
        var identity = principal?.Identity;
        if (principal is null || identity?.IsAuthenticated != true)
        {
            return "auth:0:|iss:0:|principal:0:|apikey:0:|roles:0|perms:0|groups:0";
        }

        var authType = identity.AuthenticationType ?? string.Empty;
        var issuer = CanonicalSecurityActor.FindStampedValue(principal, OwnerIdentityScope.SubjectIssuerClaim)
            ?? principal.FindFirstValue("iss")
            ?? string.Empty;
        var principalId = principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue("sub")
            ?? identity.Name
            ?? string.Empty;
        var apiKeyId = principal.FindFirstValue("api_key_id") ?? string.Empty;
        var roles = FormatClaimSet(principal, RoleClaimTypes, StringComparer.OrdinalIgnoreCase);
        var perms = FormatClaimSet(principal, PermissionClaimTypes, StringComparer.Ordinal);
        var groups = FormatClaimSet(principal, GroupClaimTypes, StringComparer.OrdinalIgnoreCase);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"auth:{authType.Length}:{authType}|iss:{issuer.Length}:{issuer}|principal:{principalId.Length}:{principalId}|apikey:{apiKeyId.Length}:{apiKeyId}|roles:{roles}|perms:{perms}|groups:{groups}");
    }

    private static string FormatClaimSet(ClaimsPrincipal principal, string[] claimTypes, StringComparer comparer)
    {
        var values = principal.Claims
            .Where(claim => MatchesClaimType(claim.Type, claimTypes) && !string.IsNullOrWhiteSpace(claim.Value))
            .Select(static claim => claim.Value.Trim())
            .Distinct(comparer)
            .OrderBy(static value => value, comparer)
            .ThenBy(static value => value, StringComparer.Ordinal)
            .ToArray();

        if (values.Length == 0)
        {
            return "0";
        }

        var parts = values.Select(static value =>
            string.Create(CultureInfo.InvariantCulture, $"{value.Length}:{value}"));
        return string.Create(CultureInfo.InvariantCulture, $"{values.Length}:{string.Join(',', parts)}");
    }

    private static bool MatchesClaimType(string actualType, string[] claimTypes)
    {
        for (var i = 0; i < claimTypes.Length; i++)
        {
            if (string.Equals(actualType, claimTypes[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
