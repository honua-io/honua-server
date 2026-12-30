// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.ImageServer;

// The tile key includes every input that changes the rendered bytes, including tenant and auth identity, so two different renders cannot collide.
internal sealed record ImageServerTileCacheKeyRequest
{
    public CloudStorageOptions? StorageOptions { get; init; }
    public required string MetadataEtag { get; init; }
    public required string PublicationId { get; init; }
    public required int LayerId { get; init; }
    public required string TileMatrixSetId { get; init; }
    public required string StyleId { get; init; }
    public required string TenantAuthKey { get; init; }
    public required IReadOnlyList<RasterInfo> SelectedRasters { get; init; }
    public required RasterMergeStrategy MergeStrategy { get; init; }
    public DateTimeOffset? Timestamp { get; init; }
    public DateTimeOffset? TimeStart { get; init; }
    public required string MosaicRule { get; init; }
    public required RasterFormat RasterFormat { get; init; }
    public RasterMosaicOrdering MosaicOrdering { get; init; } = RasterMosaicOrdering.AcquisitionNewest;
    public required int Level { get; init; }
    public required int Row { get; init; }
    public required int Col { get; init; }
    public RasterTileWindow? Window { get; init; }
    public string? RenderSpecHash { get; init; }
}

internal static class ImageServerTileCacheKey
{
    internal static string Build(ImageServerTileCacheKeyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rasterKey = string.Join(
            ',',
            request.SelectedRasters.Select(static raster => raster.Id.ToString(CultureInfo.InvariantCulture)));
        var keyPayload = string.Join(
            '|',
            request.RasterFormat == RasterFormat.PNG ? "target-centers-nearest-png-opacity-v2" : "target-centers-nearest-v1",
            request.MetadataEtag,
            request.PublicationId,
            request.LayerId.ToString(CultureInfo.InvariantCulture),
            request.TileMatrixSetId,
            request.StyleId,
            request.TenantAuthKey,
            rasterKey,
            request.MergeStrategy.ToString(),
            BuildTimeKey(request.Timestamp, request.TimeStart),
            request.MosaicRule,
            request.RasterFormat.ToString(),
            BuildWindowKey(request.Window));
        if (!string.IsNullOrWhiteSpace(request.RenderSpecHash))
        {
            // Keep default-spec keys byte-identical so existing cached tiles remain valid.
            keyPayload = $"{keyPayload}|renderSpec={request.RenderSpecHash.Trim().ToLowerInvariant()}";
        }

        if (request.MosaicOrdering == RasterMosaicOrdering.AcquisitionOldest)
        {
            keyPayload = $"{keyPayload}|ordering=acquisition-oldest-v2";
        }

        return BuildObjectKeyForHash(request, GeoServicesCloudTileCache.Hash(keyPayload));
    }

    private static string BuildObjectKeyForHash(ImageServerTileCacheKeyRequest request, string behaviorHash)
        => GeoServicesCloudTileCache.BuildObjectKey(
            request.StorageOptions,
            "imageserver",
            "tiles",
            "v2",
            TileCachePublicationScope.Create(request.PublicationId),
            request.LayerId.ToString(CultureInfo.InvariantCulture),
            request.TileMatrixSetId,
            request.StyleId,
            behaviorHash,
            request.Level.ToString(CultureInfo.InvariantCulture),
            request.Col.ToString(CultureInfo.InvariantCulture),
            $"{request.Row.ToString(CultureInfo.InvariantCulture)}.{GetTileFileExtension(request.RasterFormat)}");

    internal static string Build(
        CloudStorageOptions? storageOptions,
        string metadataEtag,
        string publicationId,
        int layerId,
        string tileMatrixSetId,
        string styleId,
        string tenantAuthKey,
        IReadOnlyList<RasterInfo> selectedRasters,
        RasterMergeStrategy mergeStrategy,
        DateTimeOffset? timestamp,
        DateTimeOffset? timeStart,
        string mosaicRule,
        RasterFormat rasterFormat,
        int level,
        int row,
        int col,
        RasterTileWindow? window = null)
        => Build(new ImageServerTileCacheKeyRequest
        {
            StorageOptions = storageOptions,
            MetadataEtag = metadataEtag,
            PublicationId = publicationId,
            LayerId = layerId,
            TileMatrixSetId = tileMatrixSetId,
            StyleId = styleId,
            TenantAuthKey = tenantAuthKey,
            SelectedRasters = selectedRasters,
            MergeStrategy = mergeStrategy,
            Timestamp = timestamp,
            TimeStart = timeStart,
            MosaicRule = mosaicRule,
            RasterFormat = rasterFormat,
            Level = level,
            Row = row,
            Col = col,
            Window = window,
        });

    internal static string GetTileFileExtension(RasterFormat rasterFormat)
        => rasterFormat switch
        {
            RasterFormat.JPEG => "jpg",
            RasterFormat.TIFF or RasterFormat.COG => "tif",
            _ => "png"
        };

    // An instant keeps its pre-extent key (epoch ms) so existing cached tiles stay addressable; a
    // start,end extent adds its start bound so two windows sharing an end never collide.
    private static string BuildTimeKey(DateTimeOffset? timestamp, DateTimeOffset? timeStart)
    {
        var end = timestamp?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        return timeStart is { } start
            ? $"{start.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}~{end}"
            : end;
    }

    private static readonly string[] RoleClaimTypes = [ClaimTypes.Role, "role", "roles"];
    private static readonly string[] PermissionClaimTypes = ["permission", "scope", "scp"];
    private static readonly string[] GroupClaimTypes = ["group", "groups"];

    // Derives the tenant, active-schema, and caller-identity discriminator folded into the tile
    // cache key. Tenant and schema must vary the key even for anonymous requests because default
    // tenant/schema isolation scopes catalog and raster access. All segments are length-prefixed
    // so delimiters inside claim values cannot collide.
    internal static string ResolveTenantAuthKey(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.RequestServices;
        var tenantId = services?.GetService<ITenantContext>()?.TenantId ?? string.Empty;
        var activeSchema = SchemaContext.AmbientCurrentSchema
            ?? services?.GetService<ISchemaContext>()?.CurrentSchema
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
            return "auth:0:|issuer:0:|principal:0:|apikey:0:|roles:0:|perms:0:|groups:0:";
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
            $"auth:{authType.Length}:{authType}|issuer:{issuer.Length}:{issuer}|principal:{principalId.Length}:{principalId}|apikey:{apiKeyId.Length}:{apiKeyId}|roles:{roles}|perms:{perms}|groups:{groups}");
    }

    private static string FormatClaimSet(ClaimsPrincipal principal, string[] claimTypes, StringComparer comparer)
    {
        var values = principal.Claims
            .Where(claim => MatchesClaimType(claim.Type, claimTypes) && !string.IsNullOrWhiteSpace(claim.Value))
            .Select(static claim => claim.Value)
            .Distinct(comparer)
            .OrderBy(static value => value, comparer)
            .ToArray();

        if (values.Length == 0)
        {
            return "0:";
        }

        var encoded = string.Join(',', values.Select(static value =>
            string.Create(CultureInfo.InvariantCulture, $"{value.Length}:{value}")));
        return string.Create(CultureInfo.InvariantCulture, $"{values.Length}:{encoded}");
    }

    private static bool MatchesClaimType(string claimType, string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.Equals(claimType, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildWindowKey(RasterTileWindow? window)
    {
        if (window is not { } value)
        {
            return string.Empty;
        }

        return string.Join(
            ',',
            value.MinX.ToString("R", CultureInfo.InvariantCulture),
            value.MinY.ToString("R", CultureInfo.InvariantCulture),
            value.MaxX.ToString("R", CultureInfo.InvariantCulture),
            value.MaxY.ToString("R", CultureInfo.InvariantCulture),
            value.Srid.ToString(CultureInfo.InvariantCulture),
            value.TileWidth.ToString(CultureInfo.InvariantCulture),
            value.TileHeight.ToString(CultureInfo.InvariantCulture));
    }
}
