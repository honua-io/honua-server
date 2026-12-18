// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.SharedCaching;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class CacheOperationsEndpoints
{
    private const string CacheWarmingFailedMessage = "Cache warming failed.";
    private const int MaxExplicitWarmPaths = 100;

    private static IResult HandleGetCacheWarmingStatus(
        [FromServices] PostPurgeTileWarmingService warmingService)
    {
        var status = warmingService.GetStatus();
        var response = new CacheWarmingStatusResponse
        {
            Enabled = status.Enabled,
            BaseUrlConfigured = status.BaseUrlConfigured,
            IsRunning = status.IsRunning,
            MaxTilesPerWarm = status.MaxTilesPerWarm,
            MaxRequestsPerSecond = status.MaxRequestsPerSecond,
            MaxConcurrency = status.MaxConcurrency,
            CooldownSeconds = status.CooldownSeconds,
            TotalRuns = status.TotalRuns,
            TotalWarmed = status.TotalWarmed,
            TotalFailed = status.TotalFailed,
            TrackedTileCount = status.Tracker.TrackedCount,
            MaxTrackedTiles = status.Tracker.MaxTrackedTiles,
            TotalTrackedRequests = status.Tracker.TotalRecordedRequests,
            LastRun = status.LastRun is { } last ? ToWarmRunResponse(last) : null,
            TopHotTiles = status.Tracker.TopTiles
                .Select(static tile => new CacheWarmingHotTileResponse
                {
                    Path = tile.PathAndQuery,
                    ServiceId = tile.ServiceId,
                    LayerId = tile.LayerId,
                    HitCount = tile.HitCount,
                    LastRequestedAt = tile.LastRequestedAt,
                })
                .ToArray(),
        };

        return Results.Json(
            ApiResponse<CacheWarmingStatusResponse>.CreateSuccess(response),
            CacheOperationsJsonContext.Default.ApiResponseCacheWarmingStatusResponse);
    }

    private static async Task<IResult> HandleTriggerCacheWarming(
        [FromBody] CacheWarmingTriggerRequest? request,
        [FromServices] PostPurgeTileWarmingService warmingService,
        HttpContext context)
    {
        var body = request ?? new CacheWarmingTriggerRequest();
        if (ValidateWarmTriggerRequest(body) is { } validationError)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, validationError);
        }

        try
        {
            var result = await warmingService
                .WarmNowAsync(CreateWarmRequest(body), context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(
                ApiResponse<CacheWarmingRunResponse>.CreateSuccess(ToWarmRunResponse(result)),
                CacheOperationsJsonContext.Default.ApiResponseCacheWarmingRunResponse);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogWarmFailure(context, ex);
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status500InternalServerError,
                CacheWarmingFailedMessage);
        }
    }

    private static TileWarmRequest CreateWarmRequest(CacheWarmingTriggerRequest body)
        => new()
        {
            Trigger = TileWarmTriggerKind.Admin,
            ServiceId = body.ServiceId,
            LayerId = body.LayerId?.ToString(CultureInfo.InvariantCulture),
            ExplicitPaths = body.Paths,
            MaxTiles = body.MaxTiles,
        };

    private static void LogWarmFailure(HttpContext context, Exception ex)
    {
        var logger = context.RequestServices.GetService<ILogger<CacheOperationsEndpointsLog>>();
        if (logger is not null)
        {
            AdminLog.CacheOperationInvalidationFailed(logger, ex, "warm");
        }
    }

    private static string? ValidateWarmTriggerRequest(CacheWarmingTriggerRequest request)
    {
        if (CacheInvalidationValidation.ValidateOptionalField(request.ServiceId, "ServiceId") is { } serviceError)
        {
            return serviceError;
        }

        if (request.LayerId is < 0)
        {
            return "LayerId must be non-negative.";
        }

        if (request.MaxTiles is <= 0 or > 1_000)
        {
            return "MaxTiles must be between 1 and 1000.";
        }

        return ValidateWarmPaths(request.Paths);
    }

    private static string? ValidateWarmPaths(IReadOnlyList<string>? paths)
    {
        if (paths is null)
        {
            return null;
        }

        if (paths.Count > MaxExplicitWarmPaths)
        {
            return $"Paths may contain at most {MaxExplicitWarmPaths} entries.";
        }

        foreach (var path in paths)
        {
            if (!HotTileTracker.IsValidRelativeTilePath(path))
            {
                return "Each warm path must be a valid relative path starting with '/'.";
            }
        }

        return null;
    }

    private static CacheWarmingRunResponse ToWarmRunResponse(TileWarmRunResult result)
        => new()
        {
            Trigger = result.Trigger,
            Attempted = result.Attempted,
            Succeeded = result.Succeeded,
            Failed = result.Failed,
            Skipped = result.Skipped,
            SkippedReason = result.SkippedReason,
            StartedAt = result.StartedAt,
            CompletedAt = result.CompletedAt,
        };
}
