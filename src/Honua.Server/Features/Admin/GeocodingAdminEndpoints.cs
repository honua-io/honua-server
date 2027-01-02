// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin;

internal static class GeocodingAdminEndpoints
{
    internal sealed class GeocodingAdminEndpointsLog;

    public static void MapGeocodingAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/geocoding")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Geocoding")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapGet("/providers", HandleGetProviders)
            .WithDisplayName("Get Geocoding Providers")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<ApiResponse<GeocodingProvidersResponse>>();
    }

    private static async Task<IResult> HandleGetProviders(
        HttpContext context,
        [FromServices] IGeocodeProviderCoordinator coordinator,
        [FromServices] ILogger<GeocodingAdminEndpointsLog> logger)
    {
        AdminLog.GeocodingProviderHealthQueried(logger);

        var geocodingConfig = context.RequestServices.GetRequiredService<IOptions<GeocodingConfiguration>>();
        var providers = coordinator.GetAllProviders();
        var healthResults = await coordinator.CheckAllProvidersHealthAsync(context.RequestAborted).ConfigureAwait(false);
        var healthLookup = healthResults.ToDictionary(h => h.ProviderName, StringComparer.OrdinalIgnoreCase);

        var (defaultProviderName, failoverEnabled) = GeocodingOperationsEndpoints.ResolveProviderSummary(
            coordinator, geocodingConfig.Value);

        var details = providers.Select(p =>
        {
            healthLookup.TryGetValue(p.Name, out var health);
            var caps = p.Capabilities;

            return new GeocodingProviderDetail
            {
                Name = p.Name,
                IsHealthy = health?.IsHealthy ?? false,
                ErrorMessage = health?.ErrorMessage,
                LastChecked = health?.LastChecked,
                ResponseTimeMs = health?.ResponseTimeMs,
                Capabilities = new GeocodingProviderCapabilitiesDto
                {
                    SupportsForwardGeocode = caps.SupportsForwardGeocode,
                    SupportsReverseGeocode = caps.SupportsReverseGeocode,
                    SupportsSuggest = caps.SupportsSuggest,
                    SupportsBatch = caps.SupportsBatch,
                    MaxResultsPerRequest = caps.MaxResultsPerRequest,
                    RateLimitPerMinute = caps.RateLimitPerMinute,
                    RequiresAuthentication = caps.RequiresAuthentication
                }
            };
        }).ToArray();

        var response = new GeocodingProvidersResponse
        {
            DefaultProvider = defaultProviderName,
            FailoverEnabled = failoverEnabled,
            Providers = details
        };

        return Results.Json(
            ApiResponse<GeocodingProvidersResponse>.CreateSuccess(response),
            GeocodingAdminJsonContext.Default.ApiResponseGeocodingProvidersResponse);
    }
}
