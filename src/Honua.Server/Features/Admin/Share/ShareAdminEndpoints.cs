// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Share.Abstractions;
using Honua.Core.Features.Share.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin.Share;

internal static partial class ShareAdminEndpoints
{
    internal const int DefaultPageSize = 50;
    internal const int MaxPageSize = 200;

    private const int DefaultTrafficHours = 24;
    private const int DefaultBucketMinutes = 60;
    private const int MaxTrafficBuckets = 2_000;

    internal sealed class ShareAdminEndpointsLog;

    public static void MapShareAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/share")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Share")
            .WithDescription("Console Share export definitions, export run history, and Share traffic projections")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapGet("/exports", HandleListDefinitions)
            .WithName("ListShareExportDefinitions")
            .WithSummary("List scheduled Share export definitions")
            .Produces<ShareExportDefinitionPageResponse>();

        group.MapPost("/exports", HandleCreateDefinition)
            .WithName("CreateShareExportDefinition")
            .WithSummary("Create a scheduled Share export definition")
            .Produces<ShareExportDefinitionResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest);

        group.MapGet("/exports/{exportId}", HandleGetDefinition)
            .WithName("GetShareExportDefinition")
            .WithSummary("Get a scheduled Share export definition")
            .Produces<ShareExportDefinitionResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapPut("/exports/{exportId}", HandleUpdateDefinition)
            .WithName("UpdateShareExportDefinition")
            .WithSummary("Replace a scheduled Share export definition")
            .Produces<ShareExportDefinitionResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapDelete("/exports/{exportId}", HandleDeleteDefinition)
            .WithName("DeleteShareExportDefinition")
            .WithSummary("Delete a scheduled Share export definition and its run history")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/exports/{exportId}/trigger", HandleTrigger)
            .WithName("TriggerShareExport")
            .WithSummary("Manually trigger a Share export run")
            .Produces<ShareExportRunResponse>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status422UnprocessableEntity);

        group.MapPost("/exports/{exportId}/pause", HandlePause)
            .WithName("PauseShareExport")
            .WithSummary("Pause a scheduled Share export definition")
            .Produces<ShareExportDefinitionResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/exports/{exportId}/resume", HandleResume)
            .WithName("ResumeShareExport")
            .WithSummary("Resume a scheduled Share export definition")
            .Produces<ShareExportDefinitionResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/exports/{exportId}/runs", HandleListRuns)
            .WithName("ListShareExportRuns")
            .WithSummary("List Share export run history")
            .Produces<ShareExportRunPageResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/exports/{exportId}/runs/{runId}", HandleGetRun)
            .WithName("GetShareExportRun")
            .WithSummary("Get Share export run detail")
            .Produces<ShareExportRunResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/traffic", HandleAggregateTrafficSummary)
            .WithName("GetAggregateShareTraffic")
            .WithSummary("Get aggregate Share traffic summary")
            .Produces<ShareTrafficSummaryResponse>();

        group.MapGet("/traffic/series", HandleAggregateTrafficSeries)
            .WithName("GetAggregateShareTrafficSeries")
            .WithSummary("Get aggregate Share traffic time series")
            .Produces<ShareTrafficSeriesResponse>();

        var serviceShare = endpoints.MapGroup("/api/v{version:apiVersion}/admin/services/{serviceName}/layers/{serviceLayerIndex:int}/share")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Share")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        serviceShare.MapGet("/traffic", HandleItemTrafficSummary)
            .WithName("GetItemShareTraffic")
            .WithSummary("Get per-item Share traffic summary")
            .Produces<ShareTrafficSummaryResponse>();

        serviceShare.MapGet("/traffic/series", HandleItemTrafficSeries)
            .WithName("GetItemShareTrafficSeries")
            .WithSummary("Get per-item Share traffic time series")
            .Produces<ShareTrafficSeriesResponse>();
    }

    // layerId is the deprecated name of the serviceLayerIndex filter. Ignoring it would answer an
    // older client with the unfiltered list.
    private static (int? Index, string? Error) ResolveServiceLayerIndexFilter(HttpContext context, int? serviceLayerIndex)
    {
        var legacyValues = context.Request.Query["layerId"];
        if (legacyValues.Count == 0)
        {
            return (serviceLayerIndex, null);
        }

        if (legacyValues.Count > 1
            || !int.TryParse(legacyValues[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var legacyIndex))
        {
            return (null, "layerId must be a single integer; send serviceLayerIndex instead.");
        }

        if (serviceLayerIndex is { } index && index != legacyIndex)
        {
            return (null, LegacyIdAlias.ServiceLayerIndex.Error(index, legacyIndex));
        }

        return (legacyIndex, null);
    }

    private static Task<IResult> HandleAggregateTrafficSummary(
        HttpContext context,
        [FromServices] IShareTrafficStore store,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger,
        [FromQuery] string? periodStart = null,
        [FromQuery] string? periodEnd = null)
        => HandleTrafficSummaryAsync(context, store, timeProvider, logger, itemRef: null, periodStart, periodEnd);

    private static Task<IResult> HandleItemTrafficSummary(
        HttpContext context,
        string serviceName,
        int serviceLayerIndex,
        [FromServices] IShareTrafficStore store,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger,
        [FromQuery] string? resourceId = null,
        [FromQuery] string? periodStart = null,
        [FromQuery] string? periodEnd = null)
        => HandleTrafficSummaryAsync(
            context,
            store,
            timeProvider,
            logger,
            new ShareItemRef { ResourceId = NullIfWhiteSpace(resourceId), ServiceName = serviceName, LayerId = serviceLayerIndex },
            periodStart,
            periodEnd);

    private static Task<IResult> HandleAggregateTrafficSeries(
        HttpContext context,
        [FromServices] IShareTrafficStore store,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger,
        [FromQuery] string? periodStart = null,
        [FromQuery] string? periodEnd = null,
        [FromQuery] int? bucketMinutes = null)
        => HandleTrafficSeriesAsync(context, store, timeProvider, logger, itemRef: null, periodStart, periodEnd, bucketMinutes);

    private static Task<IResult> HandleItemTrafficSeries(
        HttpContext context,
        string serviceName,
        int serviceLayerIndex,
        [FromServices] IShareTrafficStore store,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<ShareAdminEndpointsLog> logger,
        [FromQuery] string? resourceId = null,
        [FromQuery] string? periodStart = null,
        [FromQuery] string? periodEnd = null,
        [FromQuery] int? bucketMinutes = null)
        => HandleTrafficSeriesAsync(
            context,
            store,
            timeProvider,
            logger,
            new ShareItemRef { ResourceId = NullIfWhiteSpace(resourceId), ServiceName = serviceName, LayerId = serviceLayerIndex },
            periodStart,
            periodEnd,
            bucketMinutes);

    private static async Task<IResult> HandleTrafficSummaryAsync(
        HttpContext context,
        IShareTrafficStore store,
        TimeProvider timeProvider,
        ILogger logger,
        ShareItemRef? itemRef,
        string? periodStart,
        string? periodEnd)
    {
        if (!TryBuildTrafficQuery(context, timeProvider, itemRef, periodStart, periodEnd, bucketMinutes: null, out var query, out var problem))
        {
            return problem;
        }

        try
        {
            var summary = await store.GetSummaryAsync(query, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(
                MapSummary(summary),
                ShareAdminJsonContext.Default.ShareTrafficSummaryResponse);
        }
        catch (ShareTrafficStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, "share.traffic.summary", ex);
            return ServerError(context, "Share traffic summary retrieval failed.");
        }
    }

    private static async Task<IResult> HandleTrafficSeriesAsync(
        HttpContext context,
        IShareTrafficStore store,
        TimeProvider timeProvider,
        ILogger logger,
        ShareItemRef? itemRef,
        string? periodStart,
        string? periodEnd,
        int? bucketMinutes)
    {
        if (!TryBuildTrafficQuery(context, timeProvider, itemRef, periodStart, periodEnd, bucketMinutes, out var query, out var problem))
        {
            return problem;
        }

        try
        {
            var series = await store.GetSeriesAsync(query, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(
                MapSeries(series),
                ShareAdminJsonContext.Default.ShareTrafficSeriesResponse);
        }
        catch (ShareTrafficStoreUnavailableException ex)
        {
            return Unavailable(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShareAdminLog.EndpointFailed(logger, "share.traffic.series", ex);
            return ServerError(context, "Share traffic series retrieval failed.");
        }
    }

    private static ShareExportDefinitionResponse MapDefinition(ShareExportDefinition definition)
        => new()
        {
            ExportId = definition.ExportId,
            ResourceId = definition.ResourceId,
            ServiceName = definition.ServiceName,
            ServiceLayerIndex = definition.LayerId,
            DisplayName = definition.DisplayName,
            DestinationType = definition.DestinationType.ToString(),
            DestinationStatus = definition.DestinationStatus.ToString(),
            DestinationConfig = SanitizeConfigForRead(definition.DestinationConfig),
            Format = definition.Format,
            Schedule = definition.Schedule,
            ScheduleState = definition.ScheduleState.ToString(),
            CreatedAt = definition.CreatedAt,
            UpdatedAt = definition.UpdatedAt,
            LastRunAt = definition.LastRunAt,
            NextRunAt = definition.NextRunAt
        };

    private static ShareExportRunResponse MapRun(ShareExportRun run)
        => new()
        {
            RunId = run.RunId,
            ExportId = run.ExportId,
            TriggerKind = run.TriggerKind.ToString(),
            Status = run.Status.ToString(),
            JobRunId = run.JobRunId,
            TriggeredAt = run.TriggeredAt,
            StartedAt = run.StartedAt,
            CompletedAt = run.CompletedAt,
            TargetSummary = run.TargetSummary,
            ResultArtifacts = run.ResultArtifacts.ToArray(),
            LastError = run.LastError,
            StatusUrl = $"/api/v1/admin/share/exports/{Uri.EscapeDataString(run.ExportId)}/runs/{Uri.EscapeDataString(run.RunId)}"
        };

    private static ShareTrafficSummaryResponse MapSummary(ShareTrafficSummary summary)
        => new()
        {
            ItemRef = MapItemRef(summary.ItemRef),
            PeriodStart = summary.PeriodStart,
            PeriodEnd = summary.PeriodEnd,
            ByInteractionType = MapCounts(summary.ByInteractionType),
            TotalRequests = summary.TotalRequests
        };

    private static ShareTrafficSeriesResponse MapSeries(ShareTrafficSeries series)
        => new()
        {
            ItemRef = MapItemRef(series.ItemRef),
            PeriodStart = series.PeriodStart,
            PeriodEnd = series.PeriodEnd,
            BucketDuration = series.BucketDuration,
            Buckets = series.Buckets.Select(bucket => new ShareTrafficBucketResponse
            {
                BucketStart = bucket.BucketStart,
                ByInteractionType = MapCounts(bucket.ByInteractionType),
                Total = bucket.Total
            }).ToArray()
        };

    private static ShareItemRefResponse? MapItemRef(ShareItemRef? itemRef)
        => itemRef is null
            ? null
            : new ShareItemRefResponse
            {
                ResourceId = itemRef.ResourceId,
                ServiceName = itemRef.ServiceName,
                ServiceLayerIndex = itemRef.LayerId
            };

    private static ShareTrafficCountsResponse MapCounts(ShareTrafficCounts counts)
        => new()
        {
            Public = counts.Public,
            PublicLink = counts.PublicLink,
            Embed = counts.Embed,
            OpenData = counts.OpenData,
            Dcat = counts.Dcat,
            Stac = counts.Stac,
            Export = counts.Export
        };
}
