// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Tiles;
using Honua.Protocols.GeoServices.GPServer;
using Honua.Protocols.GeoServices.MapServer.Models;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

using Honua.Protocols.GeoServices;

namespace Honua.Protocols.GeoServices.MapServer;

// Asynchronous durable exportTiles (Compact Cache V2 / TPKX) job lifecycle for MapServer.
// The durable path is selected only when the request explicitly negotiates Compact Cache V2 and
// the shared tile-export lifecycle service is registered; every other request keeps the existing
// synchronous flat-ZIP / exploded-TPK behavior byte-for-byte.
internal static partial class MapServerEndpoints
{
    private static bool IsCompactV2Requested(Dictionary<string, StringValues> values)
        => ExportTilesRequestParser.IsCompactV2Requested(
            GetValue(values, "storageFormatType"), GetValue(values, "storageFormat"));

    private static string? ResolveStorageFormat(
        HttpContext context, Dictionary<string, StringValues> values, ExportTilesFormatMode mode)
    {
        var storageFormat = GetValue(values, "storageFormat");
        return mode == ExportTilesFormatMode.Estimate
            && context.RequestServices.GetService<ITileExportJobService>() is not null
            ? ExportTilesRequestParser.ResolveDurableEstimateStorageFormat(
                GetValue(values, "storageFormatType"), storageFormat)
            : storageFormat;
    }

    private static async Task<IResult> SubmitDurableExportAsync(
        HttpContext context,
        Dictionary<string, StringValues> values,
        CancellationToken cancellationToken)
    {
        var (plan, error) = await TryBuildDurableMapExportPlanAsync(context, values, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var jobService = context.RequestServices.GetRequiredService<ITileExportJobService>();
        try
        {
            var job = await jobService.SubmitAsync(
                plan!,
                idempotencyKey: GetValue(values, "idempotencyKey"),
                correlationId: context.TraceIdentifier,
                context.User,
                cancellationToken).ConfigureAwait(false);
            return TypedResults.Json(
                new ExportTilesJobSubmitResponse { JobId = job.OperationId },
                MapServerJsonContext.Default.ExportTilesJobSubmitResponse);
        }
        catch (Exception exception) when (TileExportAdapterResults.TryMap(context, exception) is { } mapped)
        {
            return mapped;
        }
    }

    private static async Task<IResult> HandleExportTilesJobStatus(HttpContext context, string serviceId, string jobId)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var jobService = context.RequestServices.GetService<ITileExportJobService>();
        if (jobService is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(context, "Asynchronous tile-export jobs are not available.");
        }

        try
        {
            var job = await jobService
                .GetStatusAsync(jobId, ScopeFor(serviceId), context.User, cancellationToken).ConfigureAwait(false);
            return TypedResults.Json(
                new ExportTilesJobStatusResponse
                {
                    JobId = job.OperationId,
                    JobStatus = GPServerStatusMapping.ToEsriJobStatus(job.Status),
                    PercentComplete = job.PercentComplete,
                    Messages = BuildExportTilesJobMessages(job),
                },
                MapServerJsonContext.Default.ExportTilesJobStatusResponse);
        }
        catch (Exception exception) when (TileExportAdapterResults.TryMap(context, exception) is { } mapped)
        {
            return mapped;
        }
    }

    private static async Task<IResult> HandleExportTilesJobCancel(HttpContext context, string serviceId, string jobId)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var jobService = context.RequestServices.GetService<ITileExportJobService>();
        if (jobService is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(context, "Asynchronous tile-export jobs are not available.");
        }

        try
        {
            await jobService.CancelAsync(jobId, ScopeFor(serviceId), context.User, cancellationToken).ConfigureAwait(false);
            var job = await jobService.GetStatusAsync(jobId, ScopeFor(serviceId), context.User, cancellationToken).ConfigureAwait(false);
            return TypedResults.Json(
                new ExportTilesJobStatusResponse
                {
                    JobId = job.OperationId,
                    JobStatus = GPServerStatusMapping.ToEsriJobStatus(job.Status),
                    PercentComplete = job.PercentComplete,
                    Messages = BuildExportTilesJobMessages(job),
                },
                MapServerJsonContext.Default.ExportTilesJobStatusResponse);
        }
        catch (Exception exception) when (TileExportAdapterResults.TryMap(context, exception) is { } mapped)
        {
            return mapped;
        }
    }

    private static async Task<IResult> HandleExportTilesJobResult(HttpContext context, string serviceId, string jobId)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var jobService = context.RequestServices.GetService<ITileExportJobService>();
        if (jobService is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(context, "Asynchronous tile-export jobs are not available.");
        }

        try
        {
            var result = await jobService
                .GetResultAsync(jobId, ScopeFor(serviceId), context.User, cancellationToken).ConfigureAwait(false);
            return TypedResults.Json(
                new ExportTilesJobResultResponse
                {
                    JobId = jobId,
                    Results = new ExportTilesJobResults
                    {
                        OutServiceUrl = new ExportTilesJobResultValue
                        {
                            Value = result.DownloadUrl,
                            ExpiresAt = result.ExpiresAt,
                        },
                    },
                },
                MapServerJsonContext.Default.ExportTilesJobResultResponse);
        }
        catch (Exception exception) when (TileExportAdapterResults.TryMap(context, exception) is { } mapped)
        {
            return mapped;
        }
    }

    private static TileExportJobScope ScopeFor(string serviceId)
        => new(TileExportSourceKind.Map, serviceId);

    private static IReadOnlyList<ExportTilesJobMessage> BuildExportTilesJobMessages(
        Honua.Core.Features.ControlPlane.Domain.ExecutionJobRecord job)
        => job.Status == Honua.Core.Features.ControlPlane.Domain.ExecutionJobStatus.Failed
            && !string.IsNullOrWhiteSpace(job.ErrorMessage)
                ? [new ExportTilesJobMessage { Type = "esriJobMessageTypeError", Description = job.ErrorMessage }]
                : [];

    private static async Task<(TileExportJobPlan? Plan, IResult? Error)> TryBuildDurableMapExportPlanAsync(
        HttpContext context,
        Dictionary<string, StringValues> values,
        CancellationToken cancellationToken)
    {
        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return (null, serviceError);
        }

        var outputFormat = GetValue(values, "f") ?? "json";
        if (!string.Equals(outputFormat, "json", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(outputFormat, "pjson", StringComparison.OrdinalIgnoreCase))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context,
                $"Output format '{outputFormat}' is not supported."));
        }

        var limits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles;
        if (!ExportTilesRequestParser.TryParseExportTileLevels(
                GetValue(values, "levels"),
                GetValue(values, "minZoom"),
                GetValue(values, "maxZoom"),
                limits,
                out var requestedZooms,
                out _,
                out _,
                out var levelsError))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, levelsError ?? "Invalid levels parameter."));
        }

        if (requestedZooms.Length < 2)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context, "Compact Cache V2 tile export requires at least two zoom levels."));
        }

        var maxTilesResult = GeoServicesExportTilesExtentParser.ParseMaxTiles(GetValue(values, "maxTiles"), limits);
        if (!maxTilesResult.IsValid)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, maxTilesResult.Error ?? "Invalid maxTiles parameter."));
        }
        var maxTiles = maxTilesResult.MaxTiles;

        var (mapExport, exportError) = await ResolveAuthorizedMapServerExportAsync(
            context, new(serviceId, values), cancellationToken).ConfigureAwait(false);
        if (exportError is not null)
        {
            return (null, exportError);
        }
        var (selection, access, bounds) = mapExport!;
        var (service, snapshot, publishedLayers) = selection;

        var renderSelection = ResolveRenderLayers(
            publishedLayers,
            access,
            GetValue(values, "layers"),
            Array.Empty<DynamicLayerDefinition>(),
            context);
        if (renderSelection.Error is not null)
        {
            return (null, renderSelection.Error);
        }

        // The producer resolves LayerId as the PUBLIC layer index, so the descriptor must carry
        // PublicLayerId (not StorageLayerId). Only geometry-bearing layers render, matching the
        // synchronous exportTiles render selection.
        var layers = renderSelection.Layers
            .Where(static layer => HasMapServerGeometry(layer.Layer.Resource))
            .Select(static layer => new TileExportMapLayerSelection(
                layer.Layer.PublicLayerId.ToString(CultureInfo.InvariantCulture),
                "default",
                0))
            .ToImmutableArray();
        if (layers.Length == 0)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context, "exportTiles requires at least one accessible geometry layer."));
        }

        var descriptor = new TileExportMapSourceDescriptor(
            snapshot.Revision,
            layers,
            DataWatermark: TileExportMapPublicationPolicy.Watermark(snapshot.Revision),
            SubmissionReuseScope: null)
        {
            ServiceId = service.Metadata.Id,
        };

        var plan = new TileExportJobPlan
        {
            SourceKind = TileExportSourceKind.Map,
            ResourceId = serviceId,
            Source = descriptor,
            ZoomLevels = [.. requestedZooms],
            West = bounds[0],
            South = bounds[1],
            East = bounds[2],
            North = bounds[3],
            TileImageFormat = "PNG",
            PackageFormat = TileExportPackageFormat.Tpkx,
            MaxTiles = maxTiles,
            MaxArtifactBytes = 1024L * 1024 * 1024,
            RetentionSeconds = ResolveRetentionSeconds(context),
        };

        return (plan, null);
    }

    private static int ResolveRetentionSeconds(HttpContext context)
    {
        var ttl = context.RequestServices.GetService<IOptions<CloudStorageOptions>>()?.Value.DefaultTimeToLive;
        var seconds = ttl is { } value && value > TimeSpan.Zero ? (long)value.TotalSeconds : 86_400L;
        return (int)Math.Clamp(seconds, 60L, 7L * 24 * 60 * 60);
    }
}
