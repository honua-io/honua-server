// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Raster.Admission;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Middleware;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static class AdminRasterLimitsEndpoints
{
    public static void MapAdminRasterLimitsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/limits")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Limits")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        group.MapGet("/raster", HandleGetRasterLimits)
            .WithName("GetAdminRasterLimits")
            .WithDisplayName("Get Raster Admission Limits")
            .WithSummary("Get effective synchronous raster admission budgets and concurrency limits")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .Produces<AdminRasterLimitsResponse>();
    }

    private static IResult HandleGetRasterLimits(
        [FromServices] IRasterAdmissionPolicy admissionPolicy)
    {
        var options = admissionPolicy.CurrentOptions;
        var response = new AdminRasterLimitsResponse
        {
            MaxOutputCells = options.MaxOutputCells,
            MaxSources = options.MaxSources,
            MaxBands = options.MaxBands,
            MaxDecodedBytes = options.MaxDecodedBytes,
            MaxDbReadBytes = options.MaxDbReadBytes,
            MaxObjectRangeBytes = options.MaxObjectRangeBytes,
            MaxRanges = options.MaxRanges,
            MaxDurationMs = options.MaxDurationMs,
            MaxConcurrentGlobal = options.MaxConcurrentGlobal,
            MaxConcurrentPerTenant = options.MaxConcurrentPerTenant,
            ConcurrencyRetryAfterSeconds = options.ConcurrencyRetryAfterSeconds,
            PromotionEnabled = options.PromotionEnabled
        };

        return Results.Json(response, AdminRasterLimitsJsonContext.Default.AdminRasterLimitsResponse);
    }
}

internal sealed class AdminRasterLimitsResponse
{
    public long MaxOutputCells { get; init; }

    public int MaxSources { get; init; }

    public int MaxBands { get; init; }

    public long MaxDecodedBytes { get; init; }

    public long MaxDbReadBytes { get; init; }

    public long MaxObjectRangeBytes { get; init; }

    public int MaxRanges { get; init; }

    public int MaxDurationMs { get; init; }

    public int MaxConcurrentGlobal { get; init; }

    public int MaxConcurrentPerTenant { get; init; }

    public int ConcurrencyRetryAfterSeconds { get; init; }

    public bool PromotionEnabled { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AdminRasterLimitsResponse))]
internal sealed partial class AdminRasterLimitsJsonContext : JsonSerializerContext
{
}
