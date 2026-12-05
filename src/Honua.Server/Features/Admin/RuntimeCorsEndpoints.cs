// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

// Cross-origin access decides which sites may call the server with a user's credentials, so only a platform
// administrator reads or changes it; the audit middleware records every change with its actor.
internal static class RuntimeCorsEndpoints
{
    private const int MaxOrigins = 256;
    private const int MaxPreflightMaxAgeMinutes = 1440;

    public static void MapRuntimeCorsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/security/cors")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Security", "CORS")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapGet(string.Empty, HandleGetCorsSettings)
            .WithName("GetRuntimeCorsSettings")
            .WithDisplayName("Get Cross-Origin Settings");

        group.MapPut(string.Empty, HandleUpdateCorsSettings)
            .WithName("UpdateRuntimeCorsSettings")
            .WithDisplayName("Update Cross-Origin Settings");
    }

    private static async Task<IResult> HandleGetCorsSettings(
        HttpContext context,
        [FromServices] IRuntimeCorsSettingsStore store,
        [FromServices] IConfiguration configuration)
    {
        var saved = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        return CorsSettingsResult(saved is null
            ? ToResponse(CorsConfiguration.ConfiguredProductionSettings(configuration), "configuration")
            : ToResponse(saved, "runtime"));
    }

    private static async Task<IResult> HandleUpdateCorsSettings(
        UpdateCorsSettingsRequest request,
        HttpContext context,
        [FromServices] IRuntimeCorsSettingsStore store)
    {
        if (ValidateRequest(request) is { } error)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(error));
        }

        var settings = new RuntimeCorsSettings
        {
            AllowedOrigins = [.. request.AllowedOrigins!.Select(origin => origin.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)],
            AllowCredentials = request.AllowCredentials,
            PreflightMaxAgeMinutes = request.PreflightMaxAgeMinutes,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = context.GetUserIdentity(),
        };
        context.Items[HttpAuditEventFactory.ExtraDetailsItemKey] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["allowedOrigins"] = settings.AllowedOrigins.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["allowCredentials"] = settings.AllowCredentials ? "true" : "false",
        };
        await store.SaveAsync(settings, context.RequestAborted).ConfigureAwait(false);
        return CorsSettingsResult(ToResponse(settings, "runtime"));
    }

    internal static string? ValidateRequest(UpdateCorsSettingsRequest request)
    {
        if (request.AllowedOrigins is null)
        {
            return "allowedOrigins is required; send an empty list to refuse every cross-origin request.";
        }

        if (request.AllowedOrigins.Count > MaxOrigins)
        {
            return $"At most {MaxOrigins} allowed origins may be configured.";
        }

        if (request.PreflightMaxAgeMinutes is < 0 or > MaxPreflightMaxAgeMinutes)
        {
            return $"preflightMaxAgeMinutes must be between 0 and {MaxPreflightMaxAgeMinutes}.";
        }

        Func<string, string?> describeUnsupported = request.AllowCredentials
            ? CorsConfiguration.DescribeUnsupportedCredentialedOrigin
            : CorsConfiguration.DescribeUnsupportedOrigin;
        return request.AllowedOrigins
            .Select(origin => string.IsNullOrWhiteSpace(origin) ? "Allowed origins cannot be blank." : describeUnsupported(origin.Trim()))
            .FirstOrDefault(error => error is not null);
    }

    private static IResult CorsSettingsResult(CorsSettingsResponse response)
        => Results.Json(ApiResponse<CorsSettingsResponse>.CreateSuccess(response), RuntimeCorsJsonContext.Default.ApiResponseCorsSettingsResponse);

    private static CorsSettingsResponse ToResponse(RuntimeCorsSettings settings, string source) => new()
    {
        AllowedOrigins = settings.AllowedOrigins,
        AllowCredentials = settings.AllowCredentials,
        PreflightMaxAgeMinutes = settings.PreflightMaxAgeMinutes,
        Source = source,
        UpdatedAt = settings.UpdatedAt,
        UpdatedBy = settings.UpdatedBy,
    };
}
