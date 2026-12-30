// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin;

// The settings change what anonymous visitors can read and how much a query returns, so only a platform
// administrator reads or changes them; the audit middleware records every change with its actor.
internal static class RuntimeServerSettingsEndpoints
{
    private const int MinRecordCount = 1;
    private const int MaxBasemapUrlLength = 2048;
    private const int MaxBasemapTokenLength = 4096;

    public static void MapRuntimeServerSettingsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/server")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Configuration")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapGet("/settings", HandleGetServerSettings)
            .WithName("GetRuntimeServerSettings")
            .WithDisplayName("Get Server Settings");

        group.MapPut("/settings", HandleUpdateServerSettings)
            .WithName("UpdateRuntimeServerSettings")
            .WithDisplayName("Update Server Settings");
    }

    private static async Task<IResult> HandleGetServerSettings(
        HttpContext context, [AsParameters] RuntimeServerSettingsSources sources)
    {
        var saved = await sources.Store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        return SettingsResult(ToResponse(saved, sources.Limits.Value.Query.MaxRecordCount));
    }

    private static async Task<IResult> HandleUpdateServerSettings(
        UpdateServerSettingsRequest request,
        HttpContext context,
        [AsParameters] RuntimeServerSettingsSources sources)
    {
        var store = sources.Store;
        var ceiling = sources.Limits.Value.Query.MaxRecordCount;
        if (ValidateRequest(request, ceiling) is { } error)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(error));
        }

        var stored = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        if (ValidateMerged(Merge(request, stored)) is { } mergedError)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(mergedError));
        }

        var actor = context.GetUserIdentity();
        var settings = await store.UpdateAsync(
            saved => Merge(request, saved) with { UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = actor },
            context.RequestAborted).ConfigureAwait(false);
        context.Items[HttpAuditEventFactory.ExtraDetailsItemKey] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["publicCatalogEnabled"] = settings.PublicCatalogEnabled ? "true" : "false",
            ["defaultMaxRecordCount"] = settings.DefaultMaxRecordCount?.ToString(CultureInfo.InvariantCulture) ?? "configured",
            ["defaultBasemapUrlSet"] = settings.DefaultBasemapUrl is null ? "false" : "true",
            ["basemapTokenChanged"] = !string.Equals(stored?.BasemapToken, settings.BasemapToken, StringComparison.Ordinal) ? "true" : "false",
        };
        return SettingsResult(ToResponse(settings, ceiling));
    }

    // A field left out keeps its stored value, so the catalog stays closed after an unreadable document; an empty basemap URL or token removes it.
    // Changing the basemap URL origin without supplying a new token clears the stored write-only
    // token so an admin cannot redirect it to a different host.
    internal static RuntimeServerSettings Merge(UpdateServerSettingsRequest request, RuntimeServerSettings? saved)
    {
        var defaultBasemapUrl = request.DefaultBasemapUrl switch
        {
            null => saved?.DefaultBasemapUrl,
            var url when string.IsNullOrWhiteSpace(url) => null,
            var url => url.Trim(),
        };

        var basemapOriginChanged = request.DefaultBasemapUrl is not null
            && !HaveSameOrigin(saved?.DefaultBasemapUrl, defaultBasemapUrl);

        var basemapToken = request.BasemapToken switch
        {
            null when basemapOriginChanged => null,
            null => saved?.BasemapToken,
            "" => null,
            var token => token.Trim(),
        };

        return new()
        {
            PublicCatalogEnabled = request.PublicCatalogEnabled ?? saved?.PublicCatalogEnabled ?? true,
            DefaultMaxRecordCount = request.ResetDefaultMaxRecordCount is true
                ? null
                : request.DefaultMaxRecordCount ?? saved?.DefaultMaxRecordCount,
            DefaultBasemapUrl = defaultBasemapUrl,
            BasemapToken = basemapToken,
            UpdatedAt = saved?.UpdatedAt,
            UpdatedBy = saved?.UpdatedBy,
        };
    }

    private static bool HaveSameOrigin(string? left, string? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (!Uri.TryCreate(left, UriKind.Absolute, out var leftUri)
            || !Uri.TryCreate(right, UriKind.Absolute, out var rightUri))
        {
            return false;
        }

        return string.Equals(leftUri.Scheme, rightUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(leftUri.IdnHost, rightUri.IdnHost, StringComparison.OrdinalIgnoreCase)
            && leftUri.Port == rightUri.Port;
    }

    private static string? ValidateMerged(RuntimeServerSettings merged)
        => merged.DefaultBasemapUrl?.Contains("{token}", StringComparison.Ordinal) == true && string.IsNullOrEmpty(merged.BasemapToken)
            ? "defaultBasemapUrl uses {token}, but no basemapToken is stored or provided."
            : null;

    internal static string? ValidateRequest(UpdateServerSettingsRequest request, int maxRecordCountLimit)
    {
        if (request.ResetDefaultMaxRecordCount is true && request.DefaultMaxRecordCount is not null)
        {
            return "Send either defaultMaxRecordCount or resetDefaultMaxRecordCount, not both.";
        }

        if (request.DefaultMaxRecordCount is { } count && (count < MinRecordCount || count > maxRecordCountLimit))
        {
            return $"defaultMaxRecordCount must be between {MinRecordCount} and {maxRecordCountLimit}.";
        }

        if (!string.IsNullOrWhiteSpace(request.DefaultBasemapUrl)
            && (request.DefaultBasemapUrl.Length > MaxBasemapUrlLength
                || !Uri.TryCreate(request.DefaultBasemapUrl.Trim(), UriKind.Absolute, out var url)
                || url.Scheme != Uri.UriSchemeHttps
                || string.IsNullOrEmpty(url.Host)
                || !string.IsNullOrEmpty(url.UserInfo)))
        {
            return $"defaultBasemapUrl must be an absolute HTTPS URL of at most {MaxBasemapUrlLength} characters without credentials.";
        }

        if (request.BasemapToken is { Length: > 0 } token
            && (token.Length > MaxBasemapTokenLength || string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl)))
        {
            return $"basemapToken must be at most {MaxBasemapTokenLength} printable characters; send an empty string to remove it.";
        }

        return null;
    }

    private static IResult SettingsResult(ServerSettingsResponse response)
        => Results.Json(
            ApiResponse<ServerSettingsResponse>.CreateSuccess(response),
            RuntimeServerSettingsJsonContext.Default.ApiResponseServerSettingsResponse);

    private static ServerSettingsResponse ToResponse(RuntimeServerSettings? settings, int maxRecordCountLimit) => new()
    {
        PublicCatalogEnabled = settings?.PublicCatalogEnabled ?? true,
        DefaultMaxRecordCount = Math.Min(settings?.DefaultMaxRecordCount ?? maxRecordCountLimit, maxRecordCountLimit),
        MaxRecordCountLimit = maxRecordCountLimit,
        DefaultBasemapUrl = settings?.DefaultBasemapUrl,
        BasemapTokenConfigured = !string.IsNullOrEmpty(settings?.BasemapToken),
        Source = settings switch
        {
            null => "configuration",
            { IsUnreadable: true } => "unreadable",
            _ => "runtime",
        },
        UpdatedAt = settings?.UpdatedAt,
        UpdatedBy = settings?.UpdatedBy,
    };
}

internal sealed class RuntimeServerSettingsSources
{
    [FromServices]
    public IRuntimeServerSettingsStore Store { get; init; } = null!;

    [FromServices]
    public IOptions<LimitsOptions> Limits { get; init; } = null!;
}
