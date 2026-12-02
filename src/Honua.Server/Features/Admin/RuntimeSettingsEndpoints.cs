// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin;

internal static class RuntimeSettingsEndpoints
{
    private const int MaxOrigins = 256;
    private const int MinRecordCount = 1;
    private const int MaxRecordCountLimit = 100_000;
    private const int MaxUrlLength = 2048;
    private const int MaxTokenLength = 512;

    public static void MapRuntimeSettingsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var securityGroup = endpoints.MapGroup("/api/v{version:apiVersion}/admin/security")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Security", "CORS")
            .RequireAdminAuthorization();

        securityGroup.MapGet("/cors", HandleGetCorsSettings)
            .WithDisplayName("Get Runtime CORS Settings");

        securityGroup.MapPut("/cors", HandleUpdateCorsSettings)
            .WithDisplayName("Update Runtime CORS Settings")
            .RequirePlatformAdminAuthority();

        var settingsGroup = endpoints.MapGroup("/api/v{version:apiVersion}/admin/settings")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Settings")
            .RequireAdminAuthorization();

        settingsGroup.MapGet("/runtime", HandleGetRuntimeSettings)
            .WithDisplayName("Get Runtime Server Settings");

        settingsGroup.MapPut("/runtime", HandleUpdateRuntimeSettings)
            .WithDisplayName("Update Runtime Server Settings")
            .RequirePlatformAdminAuthority();
    }

    private static async Task<IResult> HandleGetCorsSettings(
        [FromServices] IRuntimeCorsSettingsStore store,
        [FromServices] IConfiguration configuration,
        HttpContext context)
    {
        var persisted = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        var response = persisted is not null
            ? new CorsSettingsResponse
            {
                AllowedOrigins = persisted.AllowedOrigins,
                AllowCredentials = persisted.AllowCredentials,
                PreflightMaxAgeMinutes = persisted.PreflightMaxAgeMinutes,
                Source = "database",
                UpdatedAt = persisted.UpdatedAt,
                UpdatedBy = persisted.UpdatedBy
            }
            : new CorsSettingsResponse
            {
                AllowedOrigins = CorsConfiguration.ResolveStartupAllowedOrigins(configuration),
                AllowCredentials = configuration.GetValue("Cors:AllowCredentials", false),
                PreflightMaxAgeMinutes = configuration.GetValue("Cors:PreflightMaxAgeMinutes", 10),
                Source = "configuration",
                UpdatedAt = null,
                UpdatedBy = null
            };

        return Results.Json(
            ApiResponse<CorsSettingsResponse>.CreateSuccess(response),
            RuntimeSettingsJsonContext.Default.ApiResponseCorsSettingsResponse);
    }

    private static async Task<IResult> HandleUpdateCorsSettings(
        UpdateCorsSettingsRequest request,
        [FromServices] IRuntimeCorsSettingsStore store,
        [FromServices] IConfiguration configuration,
        HttpContext context)
    {
        if (request.AllowedOrigins is null)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure("allowedOrigins is required."));
        }

        if (request.AllowedOrigins.Count > MaxOrigins)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure($"At most {MaxOrigins} allowed origins may be configured."));
        }

        var normalizedOrigins = new List<string>(request.AllowedOrigins.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in request.AllowedOrigins)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim().TrimEnd('/');
            if (!CorsConfiguration.IsValidOriginPattern(trimmed))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    $"Invalid CORS origin '{trimmed}'. Use an explicit origin (https://app.example.com), subdomain wildcard (*.example.com or https://*.example.com), or '*' when credentials are disabled."));
            }

            if (seen.Add(trimmed))
            {
                normalizedOrigins.Add(trimmed);
            }
        }

        var current = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        var allowCredentials = request.AllowCredentials
            ?? current?.AllowCredentials
            ?? configuration.GetValue("Cors:AllowCredentials", false);
        var preflightMaxAgeMinutes = request.PreflightMaxAgeMinutes
            ?? current?.PreflightMaxAgeMinutes
            ?? configuration.GetValue("Cors:PreflightMaxAgeMinutes", 10);

        if (preflightMaxAgeMinutes is < 0 or > 1440)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure("preflightMaxAgeMinutes must be between 0 and 1440."));
        }

        if (allowCredentials && normalizedOrigins.Any(static o => o == "*" || o.Contains('*')))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(
                "Wildcard CORS origins cannot be combined with allowCredentials=true."));
        }

        var updatedBy = context.GetUserIdentity();
        var saved = await store.SaveAsync(
            normalizedOrigins,
            allowCredentials,
            preflightMaxAgeMinutes,
            updatedBy,
            context.RequestAborted).ConfigureAwait(false);

        var response = new CorsSettingsResponse
        {
            AllowedOrigins = saved.AllowedOrigins,
            AllowCredentials = saved.AllowCredentials,
            PreflightMaxAgeMinutes = saved.PreflightMaxAgeMinutes,
            Source = "database",
            UpdatedAt = saved.UpdatedAt,
            UpdatedBy = saved.UpdatedBy
        };

        return Results.Json(
            ApiResponse<CorsSettingsResponse>.CreateSuccess(response),
            RuntimeSettingsJsonContext.Default.ApiResponseCorsSettingsResponse);
    }

    private static async Task<IResult> HandleGetRuntimeSettings(
        [FromServices] IRuntimeServerSettingsStore store,
        [FromServices] IConfiguration configuration,
        [FromServices] IOptions<LimitsOptions> limitsOptions,
        HttpContext context)
    {
        var persisted = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        var response = persisted is not null
            ? new RuntimeServerSettingsResponse
            {
                PublicCatalogEnabled = persisted.PublicCatalogEnabled,
                DefaultMaxRecordCount = persisted.DefaultMaxRecordCount,
                DefaultBasemapUrl = persisted.DefaultBasemapUrl,
                MapboxToken = persisted.MapboxToken,
                HasMapboxToken = !string.IsNullOrWhiteSpace(persisted.MapboxToken),
                Source = "database",
                UpdatedAt = persisted.UpdatedAt,
                UpdatedBy = persisted.UpdatedBy
            }
            : BuildConfigurationRuntimeSettings(configuration, limitsOptions.Value);

        return Results.Json(
            ApiResponse<RuntimeServerSettingsResponse>.CreateSuccess(response),
            RuntimeSettingsJsonContext.Default.ApiResponseRuntimeServerSettingsResponse);
    }

    private static async Task<IResult> HandleUpdateRuntimeSettings(
        UpdateRuntimeServerSettingsRequest request,
        [FromServices] IRuntimeServerSettingsStore store,
        [FromServices] IConfiguration configuration,
        [FromServices] IOptions<LimitsOptions> limitsOptions,
        HttpContext context)
    {
        var current = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        var defaults = BuildConfigurationRuntimeSettings(configuration, limitsOptions.Value);

        var publicCatalogEnabled = request.PublicCatalogEnabled
            ?? current?.PublicCatalogEnabled
            ?? defaults.PublicCatalogEnabled;

        var defaultMaxRecordCount = request.DefaultMaxRecordCount
            ?? current?.DefaultMaxRecordCount
            ?? defaults.DefaultMaxRecordCount;
        if (defaultMaxRecordCount is < MinRecordCount or > MaxRecordCountLimit)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(
                $"defaultMaxRecordCount must be between {MinRecordCount} and {MaxRecordCountLimit}."));
        }

        string? defaultBasemapUrl;
        if (request.DefaultBasemapUrl is null)
        {
            defaultBasemapUrl = current?.DefaultBasemapUrl ?? defaults.DefaultBasemapUrl;
        }
        else if (string.IsNullOrWhiteSpace(request.DefaultBasemapUrl))
        {
            defaultBasemapUrl = null;
        }
        else
        {
            var trimmedUrl = request.DefaultBasemapUrl.Trim();
            if (trimmedUrl.Length > MaxUrlLength
                || !Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var parsedUri)
                || (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    "defaultBasemapUrl must be an absolute http:// or https:// URL."));
            }

            defaultBasemapUrl = trimmedUrl;
        }

        string? mapboxToken;
        if (request.ClearMapboxToken)
        {
            mapboxToken = null;
        }
        else if (request.MapboxToken is null)
        {
            mapboxToken = current?.MapboxToken ?? defaults.MapboxToken;
        }
        else if (string.IsNullOrWhiteSpace(request.MapboxToken))
        {
            mapboxToken = null;
        }
        else
        {
            var trimmedToken = request.MapboxToken.Trim();
            if (trimmedToken.Length > MaxTokenLength)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    $"mapboxToken must be at most {MaxTokenLength} characters."));
            }

            mapboxToken = trimmedToken;
        }

        var updatedBy = context.GetUserIdentity();
        var saved = await store.SaveAsync(
            publicCatalogEnabled,
            defaultMaxRecordCount,
            defaultBasemapUrl,
            mapboxToken,
            updatedBy,
            context.RequestAborted).ConfigureAwait(false);

        var response = new RuntimeServerSettingsResponse
        {
            PublicCatalogEnabled = saved.PublicCatalogEnabled,
            DefaultMaxRecordCount = saved.DefaultMaxRecordCount,
            DefaultBasemapUrl = saved.DefaultBasemapUrl,
            MapboxToken = saved.MapboxToken,
            HasMapboxToken = !string.IsNullOrWhiteSpace(saved.MapboxToken),
            Source = "database",
            UpdatedAt = saved.UpdatedAt,
            UpdatedBy = saved.UpdatedBy
        };

        return Results.Json(
            ApiResponse<RuntimeServerSettingsResponse>.CreateSuccess(response),
            RuntimeSettingsJsonContext.Default.ApiResponseRuntimeServerSettingsResponse);
    }

    private static RuntimeServerSettingsResponse BuildConfigurationRuntimeSettings(
        IConfiguration configuration,
        LimitsOptions limits)
    {
        var publicCatalogEnabled = configuration.GetValue("Catalog:PublicEnabled", true);
        var defaultBasemapUrl = string.IsNullOrWhiteSpace(configuration["Map:DefaultBasemapUrl"])
            ? null
            : configuration["Map:DefaultBasemapUrl"]!.Trim();
        var mapboxToken = string.IsNullOrWhiteSpace(configuration["Map:MapboxToken"])
            ? null
            : configuration["Map:MapboxToken"]!.Trim();

        return new RuntimeServerSettingsResponse
        {
            PublicCatalogEnabled = publicCatalogEnabled,
            DefaultMaxRecordCount = Math.Clamp(limits.Query.MaxRecordCount, MinRecordCount, MaxRecordCountLimit),
            DefaultBasemapUrl = defaultBasemapUrl,
            MapboxToken = mapboxToken,
            HasMapboxToken = !string.IsNullOrWhiteSpace(mapboxToken),
            Source = "configuration",
            UpdatedAt = null,
            UpdatedBy = null
        };
    }
}
