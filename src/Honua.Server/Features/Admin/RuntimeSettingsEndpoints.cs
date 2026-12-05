// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Models;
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

    internal static void ApplyRuntimeQueryLimits(
        IOptions<LimitsOptions> limitsOptions,
        MetadataDocumentByteCache? metadataCache,
        RuntimeServerSettingsRecord settings)
    {
        var clamped = Math.Clamp(settings.DefaultMaxRecordCount, MinRecordCount, MaxRecordCountLimit);
        limitsOptions.Value.Query.MaxRecordCount = clamped;
        if (limitsOptions.Value.Query.DefaultRecordCount > clamped)
        {
            limitsOptions.Value.Query.DefaultRecordCount = clamped;
        }

        metadataCache?.Invalidate();
    }

    private static async Task<IResult> HandleGetCorsSettings(HttpContext context)
    {
        var store = context.RequestServices.GetRequiredService<IRuntimeCorsSettingsStore>();
        var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
        var persisted = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        var response = persisted is not null
            ? ToCorsResponse(persisted, "database")
            : new CorsSettingsResponse
            {
                AllowedOrigins = CorsConfiguration.ResolveStartupAllowedOrigins(configuration),
                AllowCredentials = configuration.GetValue("Cors:AllowCredentials", false),
                PreflightMaxAgeMinutes = configuration.GetValue("Cors:PreflightMaxAgeMinutes", 10),
                Source = "configuration",
            };

        return Results.Json(
            ApiResponse<CorsSettingsResponse>.CreateSuccess(response),
            RuntimeSettingsJsonContext.Default.ApiResponseCorsSettingsResponse);
    }

    private static async Task<IResult> HandleUpdateCorsSettings(
        UpdateCorsSettingsRequest request,
        HttpContext context)
    {
        var originsResult = NormalizeOrigins(request.AllowedOrigins);
        if (originsResult.Error is not null)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(originsResult.Error));
        }

        var store = context.RequestServices.GetRequiredService<IRuntimeCorsSettingsStore>();
        var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
        var current = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        var updateResult = BuildCorsUpdate(request, new CorsUpdateContext
        {
            NormalizedOrigins = originsResult.Origins!,
            Current = current,
            Configuration = configuration,
            UpdatedBy = context.GetUserIdentity(),
        });
        if (updateResult.Error is not null)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(updateResult.Error));
        }

        var saved = await store.SaveAsync(updateResult.Update!, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(
            ApiResponse<CorsSettingsResponse>.CreateSuccess(ToCorsResponse(saved, "database")),
            RuntimeSettingsJsonContext.Default.ApiResponseCorsSettingsResponse);
    }

    private static async Task<IResult> HandleGetRuntimeSettings(HttpContext context)
    {
        var store = context.RequestServices.GetRequiredService<IRuntimeServerSettingsStore>();
        var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
        var limitsOptions = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>();
        var persisted = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        var response = persisted is not null
            ? ToRuntimeResponse(persisted, "database")
            : BuildConfigurationRuntimeSettings(configuration, limitsOptions.Value);

        return Results.Json(
            ApiResponse<RuntimeServerSettingsResponse>.CreateSuccess(response),
            RuntimeSettingsJsonContext.Default.ApiResponseRuntimeServerSettingsResponse);
    }

    private static async Task<IResult> HandleUpdateRuntimeSettings(
        UpdateRuntimeServerSettingsRequest request,
        HttpContext context)
    {
        var store = context.RequestServices.GetRequiredService<IRuntimeServerSettingsStore>();
        var configuration = context.RequestServices.GetRequiredService<IConfiguration>();
        var limitsOptions = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>();
        var current = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        var defaults = BuildConfigurationRuntimeSettings(configuration, limitsOptions.Value);

        var updateResult = BuildRuntimeSettingsUpdate(request, new RuntimeUpdateContext
        {
            Current = current,
            Defaults = defaults,
            UpdatedBy = context.GetUserIdentity(),
        });
        if (updateResult.Error is not null)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(updateResult.Error));
        }

        var saved = await store.SaveAsync(updateResult.Update!, context.RequestAborted).ConfigureAwait(false);
        ApplyRuntimeQueryLimits(
            limitsOptions,
            context.RequestServices.GetService<MetadataDocumentByteCache>(),
            saved);

        return Results.Json(
            ApiResponse<RuntimeServerSettingsResponse>.CreateSuccess(ToRuntimeResponse(saved, "database")),
            RuntimeSettingsJsonContext.Default.ApiResponseRuntimeServerSettingsResponse);
    }

    private sealed record NormalizedOriginsResult(IReadOnlyList<string>? Origins = null, string? Error = null);

    private sealed record CorsUpdateResult(RuntimeCorsSettingsUpdate? Update = null, string? Error = null);

    private sealed record RuntimeUpdateResult(RuntimeServerSettingsUpdate? Update = null, string? Error = null);

    private sealed record OptionalStringResult(string? Value = null, string? Error = null);

    private static NormalizedOriginsResult NormalizeOrigins(IReadOnlyList<string>? rawOrigins)
    {
        if (rawOrigins is null)
        {
            return new NormalizedOriginsResult(Error: "allowedOrigins is required.");
        }

        if (rawOrigins.Count > MaxOrigins)
        {
            return new NormalizedOriginsResult(Error: $"At most {MaxOrigins} allowed origins may be configured.");
        }

        var normalized = new List<string>(rawOrigins.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawOrigins.Where(static o => !string.IsNullOrWhiteSpace(o)))
        {
            var trimmed = raw.Trim().TrimEnd('/');
            if (!CorsConfiguration.IsValidOriginPattern(trimmed))
            {
                return new NormalizedOriginsResult(Error:
                    $"Invalid CORS origin '{trimmed}'. Use an explicit origin (https://app.example.com), subdomain wildcard (*.example.com or https://*.example.com), or '*' when credentials are disabled.");
            }

            if (seen.Add(trimmed))
            {
                normalized.Add(trimmed);
            }
        }

        return new NormalizedOriginsResult(Origins: normalized);
    }

    private sealed record CorsUpdateContext
    {
        public required IReadOnlyList<string> NormalizedOrigins { get; init; }

        public RuntimeCorsSettingsRecord? Current { get; init; }

        public required IConfiguration Configuration { get; init; }

        public string? UpdatedBy { get; init; }
    }

    private sealed record RuntimeUpdateContext
    {
        public RuntimeServerSettingsRecord? Current { get; init; }

        public required RuntimeServerSettingsResponse Defaults { get; init; }

        public string? UpdatedBy { get; init; }
    }

    private static CorsUpdateResult BuildCorsUpdate(
        UpdateCorsSettingsRequest request,
        CorsUpdateContext updateContext)
    {
        var allowCredentials = request.AllowCredentials
            ?? updateContext.Current?.AllowCredentials
            ?? updateContext.Configuration.GetValue("Cors:AllowCredentials", false);
        var preflightMaxAgeMinutes = request.PreflightMaxAgeMinutes
            ?? updateContext.Current?.PreflightMaxAgeMinutes
            ?? updateContext.Configuration.GetValue("Cors:PreflightMaxAgeMinutes", 10);

        if (preflightMaxAgeMinutes is < 0 or > 1440)
        {
            return new CorsUpdateResult(Error: "preflightMaxAgeMinutes must be between 0 and 1440.");
        }

        if (allowCredentials && updateContext.NormalizedOrigins.Any(static o => o == "*" || o.Contains('*')))
        {
            return new CorsUpdateResult(Error: "Wildcard CORS origins cannot be combined with allowCredentials=true.");
        }

        return new CorsUpdateResult(Update: new RuntimeCorsSettingsUpdate
        {
            AllowedOrigins = updateContext.NormalizedOrigins,
            AllowCredentials = allowCredentials,
            PreflightMaxAgeMinutes = preflightMaxAgeMinutes,
            UpdatedBy = updateContext.UpdatedBy,
        });
    }

    private static RuntimeUpdateResult BuildRuntimeSettingsUpdate(
        UpdateRuntimeServerSettingsRequest request,
        RuntimeUpdateContext updateContext)
    {
        var defaultMaxRecordCount = request.DefaultMaxRecordCount
            ?? updateContext.Current?.DefaultMaxRecordCount
            ?? updateContext.Defaults.DefaultMaxRecordCount;
        if (defaultMaxRecordCount is < MinRecordCount or > MaxRecordCountLimit)
        {
            return new RuntimeUpdateResult(Error:
                $"defaultMaxRecordCount must be between {MinRecordCount} and {MaxRecordCountLimit}.");
        }

        var basemap = ResolveBasemapUrl(
            request.DefaultBasemapUrl,
            updateContext.Current?.DefaultBasemapUrl ?? updateContext.Defaults.DefaultBasemapUrl);
        if (basemap.Error is not null)
        {
            return new RuntimeUpdateResult(Error: basemap.Error);
        }

        var token = ResolveMapboxToken(
            request,
            updateContext.Current?.MapboxToken ?? updateContext.Defaults.MapboxToken);
        if (token.Error is not null)
        {
            return new RuntimeUpdateResult(Error: token.Error);
        }

        return new RuntimeUpdateResult(Update: new RuntimeServerSettingsUpdate
        {
            PublicCatalogEnabled = request.PublicCatalogEnabled
                ?? updateContext.Current?.PublicCatalogEnabled
                ?? updateContext.Defaults.PublicCatalogEnabled,
            DefaultMaxRecordCount = defaultMaxRecordCount,
            DefaultBasemapUrl = basemap.Value,
            MapboxToken = token.Value,
            UpdatedBy = updateContext.UpdatedBy,
        });
    }

    private static OptionalStringResult ResolveBasemapUrl(string? requested, string? fallback)
    {
        if (requested is null)
        {
            return new OptionalStringResult(Value: fallback);
        }

        if (string.IsNullOrWhiteSpace(requested))
        {
            return new OptionalStringResult();
        }

        var trimmed = requested.Trim();
        if (trimmed.Length > MaxUrlLength
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var parsedUri)
            || (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
        {
            return new OptionalStringResult(Error: "defaultBasemapUrl must be an absolute http:// or https:// URL.");
        }

        return new OptionalStringResult(Value: trimmed);
    }

    private static OptionalStringResult ResolveMapboxToken(
        UpdateRuntimeServerSettingsRequest request,
        string? fallback)
    {
        if (request.ClearMapboxToken)
        {
            return new OptionalStringResult();
        }

        if (request.MapboxToken is null)
        {
            return new OptionalStringResult(Value: fallback);
        }

        if (string.IsNullOrWhiteSpace(request.MapboxToken))
        {
            return new OptionalStringResult();
        }

        var trimmed = request.MapboxToken.Trim();
        return trimmed.Length > MaxTokenLength
            ? new OptionalStringResult(Error: $"mapboxToken must be at most {MaxTokenLength} characters.")
            : new OptionalStringResult(Value: trimmed);
    }

    private static CorsSettingsResponse ToCorsResponse(RuntimeCorsSettingsRecord record, string source) => new()
    {
        AllowedOrigins = record.AllowedOrigins,
        AllowCredentials = record.AllowCredentials,
        PreflightMaxAgeMinutes = record.PreflightMaxAgeMinutes,
        Source = source,
        UpdatedAt = record.UpdatedAt,
        UpdatedBy = record.UpdatedBy,
    };

    private static RuntimeServerSettingsResponse ToRuntimeResponse(RuntimeServerSettingsRecord record, string source) => new()
    {
        PublicCatalogEnabled = record.PublicCatalogEnabled,
        DefaultMaxRecordCount = record.DefaultMaxRecordCount,
        DefaultBasemapUrl = record.DefaultBasemapUrl,
        MapboxToken = record.MapboxToken,
        HasMapboxToken = !string.IsNullOrWhiteSpace(record.MapboxToken),
        Source = source,
        UpdatedAt = record.UpdatedAt,
        UpdatedBy = record.UpdatedBy,
    };

    private static RuntimeServerSettingsResponse BuildConfigurationRuntimeSettings(
        IConfiguration configuration,
        LimitsOptions limits)
    {
        var defaultBasemapUrl = string.IsNullOrWhiteSpace(configuration["Map:DefaultBasemapUrl"])
            ? null
            : configuration["Map:DefaultBasemapUrl"]!.Trim();
        var mapboxToken = string.IsNullOrWhiteSpace(configuration["Map:MapboxToken"])
            ? null
            : configuration["Map:MapboxToken"]!.Trim();

        return new RuntimeServerSettingsResponse
        {
            PublicCatalogEnabled = configuration.GetValue("Catalog:PublicEnabled", true),
            DefaultMaxRecordCount = Math.Clamp(limits.Query.MaxRecordCount, MinRecordCount, MaxRecordCountLimit),
            DefaultBasemapUrl = defaultBasemapUrl,
            MapboxToken = mapboxToken,
            HasMapboxToken = !string.IsNullOrWhiteSpace(mapboxToken),
            Source = "configuration",
        };
    }
}

internal sealed class RuntimeServerSettingsStartupHydrator(
    IRuntimeServerSettingsStore store,
    IOptions<LimitsOptions> limitsOptions,
    MetadataDocumentByteCache? metadataCache = null) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var persisted = await store.GetAsync(cancellationToken).ConfigureAwait(false);
            if (persisted is not null)
            {
                RuntimeSettingsEndpoints.ApplyRuntimeQueryLimits(limitsOptions, metadataCache, persisted);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            // Startup defaults remain active when the database is not yet initialized.
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
