// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Tiles;
using Honua.Protocols.GeoServices.MapServer.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

using Honua.Protocols.GeoServices;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    private const string ExportTilesContentType = "application/zip";
    private const string ExportTilesStorageFormat = "zip";
    private const string ExportTilesTpkStorageFormat = "tpk";
    private const string ExportTilesTpkContentType = "application/octet-stream";
    private const int ExportTilesTileSizeBytesEstimate = 32 * 1024;

    private sealed record ExportTilesPlan
    {
        public required string ServiceId { get; init; }
        public required MetadataV2Service Service { get; init; }
        public required ExportRenderLayer[] Layers { get; init; }
        public required RenderLayerDescriptor[] RenderLayers { get; init; }
        public required ExportTileCoordinate[] Tiles { get; init; }
        public required long TotalTileCount { get; init; }
        public required double[] Bounds { get; init; }
        public required int MinZoom { get; init; }
        public required int MaxZoom { get; init; }
        public required bool ExceededTransferLimit { get; init; }
        public required bool TilePackage { get; init; }
        public required string StorageFormat { get; init; }
        public required string ContentType { get; init; }
    }

    private readonly record struct ExportTilesPlanRequest(
        (Dictionary<string, StringValues>? Values, string? Error)? PreReadValues,
        ExportTilesFormatMode FormatMode);

    private static async Task<IResult> HandleEstimateExportTilesSize(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var (plan, error) = await TryBuildExportTilesPlanAsync(
            context,
            new ExportTilesPlanRequest(null, ExportTilesFormatMode.Estimate),
            cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        // Report the TRUE tile count (not the maxTiles-bounded build size) so the estimate stays
        // meaningful even when the request exceeds the transfer limit; the bounded build only ever
        // exists to keep the allocation from OOM-ing the host.
        var estimatedSizeBytes = checked(plan!.TotalTileCount * ExportTilesTileSizeBytesEstimate);
        var response = new ExportTilesEstimateResponse
        {
            TileCount = plan.TotalTileCount,
            Size = estimatedSizeBytes,
            SizeUnit = "bytes",
            EstimatedSizeBytes = estimatedSizeBytes,
            MinZoom = plan.MinZoom,
            MaxZoom = plan.MaxZoom,
            TilePackage = plan.TilePackage,
            StorageFormat = plan.StorageFormat,
            ContentType = plan.ContentType,
            ExceededTransferLimit = plan.ExceededTransferLimit
        };

        return Results.Json(
            response,
            MapServerJsonContext.Default.ExportTilesEstimateResponse,
            contentType: "application/json");
    }

    private static async Task<IResult> HandleExportTiles(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);

        // Explicit Compact Cache V2 / TPKX negotiation submits a durable asynchronous job and
        // returns a GSR { jobId, jobStatus } envelope when the shared tile-export lifecycle
        // service is registered. The request values are read once here and threaded into the
        // synchronous plan builder so a JSON POST body is never read twice; every non-CompactV2
        // request keeps the existing flat-ZIP / exploded-TPK behavior byte-for-byte.
        var preRead = await TryReadMapServerRequestValuesAsync(context).ConfigureAwait(false);
        if (preRead.Values is not null
            && IsCompactV2Requested(preRead.Values)
            && context.RequestServices.GetService<ITileExportJobService>() is not null)
        {
            return await SubmitDurableExportAsync(context, preRead.Values, cancellationToken).ConfigureAwait(false);
        }

        var (plan, error) = await TryBuildExportTilesPlanAsync(
            context,
            new ExportTilesPlanRequest(preRead, ExportTilesFormatMode.Export),
            cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var storage = context.RequestServices.GetService<ICloudFileStorage>();
        if (storage is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(
                context,
                "Cloud file storage is not configured. exportTiles requires storage-backed artifacts.");
        }

        if (context.RequestServices.GetService<ExportTilesArtifactBudget>()?.TryTake(context.User) is { } retryAfter)
        {
            return StandardErrorHelpers.CreateTooManyRequests(context, ExportTilesArtifactBudget.RefusedMessage, retryAfter);
        }

        var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("Honua.Server.MapServerEndpoints");
        MapServerLog.ExportTilesRequested(logger, plan!.ServiceId, plan.Tiles.Length);

        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.MapServerExport,
            ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.MapServer);
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, plan.ServiceId);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "exportTiles");
        activity?.SetTag("honua.mapserver.tile_count", plan.Tiles.Length);

        var stopwatch = Stopwatch.StartNew();
        await using var archiveStream = new MemoryStream();
        var totalFeatureCount = 0;
        IResult? renderError = null;

        try
        {
            // Render each tile once; either flatten into a {z}/{x}/{y}.png ZIP or
            // package into the GSR exploded-cache TPK layout via the shared writer.
            async IAsyncEnumerable<TilePackageWriter.PackagedTile> RenderTilesAsync(
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
            {
                var serviceSrid = plan.Service.ResolveSrid(plan.Layers.Select(static layer => layer.Layer.Resource));
                var maxFeatures = plan.Service.Settings?.MaxFeaturesPerLayer ?? MaxFeaturesPerLayer;
                var visibleLayersByZoom = new Dictionary<int, RenderLayerDescriptor[]>();
                foreach (var tile in plan.Tiles)
                {
                    token.ThrowIfCancellationRequested();
                    if (!visibleLayersByZoom.TryGetValue(tile.Z, out var visibleLayers))
                    {
                        visibleLayers = FilterRenderLayersForTileZoom(plan.RenderLayers, tile.Z);
                        visibleLayersByZoom[tile.Z] = visibleLayers;
                    }

                    var renderResult = await RenderRasterTileV2Async(
                        context,
                        serviceSrid,
                        visibleLayers,
                        tile.Z,
                        tile.Y,
                        tile.X,
                        maxFeatures,
                        token).ConfigureAwait(false);

                    if (!renderResult.IsSuccess)
                    {
                        renderError = renderResult.Error!;
                        yield break;
                    }

                    totalFeatureCount += renderResult.FeatureCount;
                    yield return new TilePackageWriter.PackagedTile(tile.Z, tile.X, tile.Y, renderResult.ImageBytes);
                }
            }

            if (plan.TilePackage)
            {
                await TilePackageWriter.WriteAsync(
                    archiveStream,
                    SanitizeExportTilesKeySegment(plan.ServiceId),
                    "png",
                    "PNG",
                    plan.Bounds,
                    RenderTilesAsync(cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: true);
                await foreach (var tile in RenderTilesAsync(cancellationToken).ConfigureAwait(false))
                {
                    var entry = archive.CreateEntry(
                        $"{tile.Level}/{tile.Column}/{tile.Row}.png",
                        CompressionLevel.Fastest);
                    await using var entryStream = entry.Open();
                    await entryStream.WriteAsync(tile.Bytes, cancellationToken).ConfigureAwait(false);
                }
            }

            if (renderError is not null)
            {
                return renderError;
            }

            archiveStream.Position = 0;
            var storageOptions = context.RequestServices.GetService<IOptions<CloudStorageOptions>>()?.Value;
            var ttl = storageOptions?.DefaultTimeToLive;
            if (!ttl.HasValue || ttl.Value <= TimeSpan.Zero)
            {
                ttl = TimeSpan.FromHours(24);
            }

            var uploadedAt = DateTimeOffset.UtcNow;
            var archiveContentType = plan.TilePackage ? ExportTilesTpkContentType : ExportTilesContentType;
            var archiveExtension = plan.TilePackage ? ExportTilesTpkStorageFormat : "zip";
            var fileName = $"{SanitizeExportTilesKeySegment(plan.ServiceId)}-{uploadedAt:yyyyMMddHHmmss}-tiles.{archiveExtension}";
            var uploadResult = await storage.UploadAsync(new FileUploadRequest
            {
                Content = archiveStream,
                FileName = fileName,
                ContentType = archiveContentType,
                SizeBytes = archiveStream.Length,
                TimeToLive = ttl,
                Folder = "mapserver/export-tiles",
                Metadata = ImmutableDictionary<string, string>.Empty
                    .Add("operation", "exportTiles")
                    .Add("serviceId", plan.ServiceId)
                    .Add("tileMatrixSetId", "WebMercatorQuad")
                    .Add("storageFormat", plan.TilePackage ? ExportTilesTpkStorageFormat : ExportTilesStorageFormat)
                    .Add("minZoom", plan.MinZoom.ToString(CultureInfo.InvariantCulture))
                    .Add("maxZoom", plan.MaxZoom.ToString(CultureInfo.InvariantCulture))
            }, cancellationToken).ConfigureAwait(false);

            if (!uploadResult.Success || uploadResult.File is null)
            {
                return StandardErrorHelpers.CreateInternalServerError(
                    context,
                    "MapServer exportTiles storage upload failed.");
            }

            var signedUrlLifetime = storageOptions?.SignedUrlLifetime;
            if (!signedUrlLifetime.HasValue || signedUrlLifetime.Value <= TimeSpan.Zero)
            {
                signedUrlLifetime = TimeSpan.FromMinutes(15);
            }

            var downloadUrl = await storage.GetPresignedUrlAsync(
                uploadResult.File.FileId,
                signedUrlLifetime,
                cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();
            MapServerLog.ExportTilesCompleted(
                logger,
                plan.ServiceId,
                plan.Tiles.Length,
                uploadResult.File.SizeBytes,
                stopwatch.Elapsed.TotalMilliseconds);
            HonuaTelemetry.SetSuccess(activity, totalFeatureCount);
            HonuaTelemetry.CategorizeLatency(activity, stopwatch.Elapsed.TotalMilliseconds);

            var response = new ExportTilesResponse
            {
                JobStatus = "esriJobSucceeded",
                ServiceId = plan.ServiceId,
                TileCount = plan.Tiles.LongLength,
                MinZoom = plan.MinZoom,
                MaxZoom = plan.MaxZoom,
                TilePackage = plan.TilePackage,
                StorageFormat = plan.TilePackage ? ExportTilesTpkStorageFormat : ExportTilesStorageFormat,
                ContentType = uploadResult.File.ContentType,
                ArchiveFileId = uploadResult.File.FileId,
                FileId = uploadResult.File.FileId,
                Size = uploadResult.File.SizeBytes,
                SizeBytes = uploadResult.File.SizeBytes,
                DownloadUrl = downloadUrl,
                ExpiresAt = uploadResult.File.ExpiresAt,
                Bounds = plan.Bounds,
                Files =
                [
                    new ExportTilesFileInfo
                    {
                        Name = uploadResult.File.FileName,
                        FileId = uploadResult.File.FileId,
                        Url = downloadUrl,
                        ContentType = uploadResult.File.ContentType,
                        Size = uploadResult.File.SizeBytes
                    }
                ],
                Results = new ExportTilesResults
                {
                    OutServiceUrl = new ExportTilesResultValue
                    {
                        ParamUrl = downloadUrl,
                        Value = downloadUrl
                    }
                }
            };

            return Results.Json(response, MapServerJsonContext.Default.ExportTilesResponse, contentType: "application/json");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException && !ExceptionMapper.IsLayerSourceRefusal(ex))
        {
            MapServerLog.ExportTilesFailed(logger, plan.ServiceId, ex.Message, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "MapServer exportTiles failed.");
        }
    }

    private static async Task<(ExportTilesPlan? Plan, IResult? Error)> TryBuildExportTilesPlanAsync(
        HttpContext context,
        ExportTilesPlanRequest request,
        CancellationToken cancellationToken)
    {
        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return (null, serviceError);
        }

        var (values, readError) = request.PreReadValues ?? await TryReadMapServerRequestValuesAsync(context).ConfigureAwait(false);
        if (values == null)
        {
            if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return (null, GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType));
            }

            return (null, StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body."));
        }

        var outputFormat = GetValue(values, "f") ?? "json";
        if (!string.Equals(outputFormat, "json", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(outputFormat, "pjson", StringComparison.OrdinalIgnoreCase))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context,
                $"Output format '{outputFormat}' is not supported."));
        }

        // GSR exportTiles selects the package format via tilePackage=true (TPK)
        // or storageFormat=tpk/compact/tpkx/zip; exportBy selects tiling scheme mode (levelId).
        if (ExportTilesRequestParser.ValidateExportBy(GetValue(values, "exportBy")) is { } exportByError)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, exportByError));
        }

        var package = ExportTilesRequestParser.ResolveExportTilesPackage(
            GetValue(values, "tilePackage"),
            ResolveStorageFormat(context, values, request.FormatMode),
            request.FormatMode);
        if (package.Error is not null)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, package.Error));
        }

        var tilePackage = package.TilePackage;

        var limits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles;
        if (!ExportTilesRequestParser.TryParseExportTileLevels(
                GetValue(values, "levels"),
                GetValue(values, "minZoom"),
                GetValue(values, "maxZoom"),
                limits,
                out var requestedZooms,
                out var minZoom,
                out var maxZoom,
                out var levelsError))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, levelsError ?? "Invalid levels parameter."));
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

        var totalTileCount = ExportTileGrid.Count(bounds, requestedZooms);
        var exceededTransferLimit = totalTileCount > maxTiles;
        if (totalTileCount <= 0)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "exportTiles selected no tiles."));
        }

        // Synchronous export must not cut the package to maxTiles and report success.
        // estimateExportTilesSize keeps the bounded build so it can report the true count.
        if (request.FormatMode == ExportTilesFormatMode.Export && exceededTransferLimit)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context,
                TileExportGridPlanner.DescribeTransferLimit(totalTileCount, maxTiles)));
        }

        // Bound the build to maxTiles tiles so a whole-world estimate cannot allocate the
        // full grid. The estimate response still reports TotalTileCount and exceededTransferLimit.
        var buildLimit = (int)Math.Min(totalTileCount, maxTiles);
        var selectedTiles = ExportTileGrid.Build(bounds, requestedZooms, buildLimit);
        if (selectedTiles.Length == 0)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "exportTiles selected no tiles."));
        }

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

        var renderLayers = renderSelection.Layers
            .Where(static layer => HasMapServerGeometry(layer.Layer.Resource))
            .ToArray();
        var descriptors = MapServerPaintOrder.BottomFirst(renderLayers
            .Select(layer => CreateRenderLayerDescriptorFromV2(
                layer.Layer.StorageLayerId,
                HasMapServerGeometry(layer.Layer.Resource),
                layer.Layer.Resource.ReadGeometryType()) with
            { Resource = layer.Layer.Resource, Source = layer.Layer.ToServiceLayer(service, snapshot) })
            .ToArray());

        return (new ExportTilesPlan
        {
            ServiceId = serviceId,
            Service = service,
            Layers = renderLayers,
            RenderLayers = descriptors,
            Tiles = selectedTiles,
            TotalTileCount = totalTileCount,
            Bounds = bounds,
            MinZoom = minZoom,
            MaxZoom = maxZoom,
            ExceededTransferLimit = exceededTransferLimit,
            TilePackage = tilePackage,
            StorageFormat = package.StorageFormat,
            ContentType = package.ContentType
        }, null);
    }


    internal static bool TryParseExportTilesExtent(
        string? extentValue,
        string? fallbackSridValue,
        out SkiaMapRenderer.RenderExtent extent,
        out int srid,
        out string? error)
    {
        extent = new SkiaMapRenderer.RenderExtent(
            -180d,
            -SpatialConstants.WebMercatorMaxLatitude,
            180d,
            SpatialConstants.WebMercatorMaxLatitude);
        srid = SpatialReference.WGS84.Wkid;
        error = null;

        if (string.IsNullOrWhiteSpace(extentValue))
        {
            return true;
        }

        var trimmed = extentValue.Trim();
        if (trimmed.StartsWith('{'))
        {
            var parsedExtent = GeoServicesExportTilesExtentParser.ParseJsonExtent(trimmed, fallbackSridValue);
            extent = parsedExtent.Extent;
            srid = parsedExtent.Srid;
            error = parsedExtent.Error;
            return parsedExtent.IsValid;
        }

        var parsedSrid = SpatialReferenceHelpers.TryParseSrid(fallbackSridValue);
        if (!string.IsNullOrWhiteSpace(fallbackSridValue) && !parsedSrid.HasValue)
        {
            error = "Invalid exportExtentSR parameter.";
            return false;
        }

        srid = parsedSrid ?? SpatialReference.WGS84.Wkid;
        var isGeographic = SpatialReference.Create(srid).IsGeographic;
        if (!TryParseBbox(trimmed, isGeographic, out extent))
        {
            error = "Invalid exportExtent parameter. Expected xmin,ymin,xmax,ymax or an extent JSON object.";
            return false;
        }

        if (extent.MinX >= extent.MaxX)
        {
            error = "Antimeridian-crossing exportExtent (xmin > xmax) is not supported.";
            return false;
        }

        return true;
    }

    private static double[] NormalizeExportTilesBounds(SkiaMapRenderer.RenderExtent extent)
    {
        var minLon = Math.Clamp(Math.Min(extent.MinX, extent.MaxX), -180d, 180d);
        var maxLon = Math.Clamp(Math.Max(extent.MinX, extent.MaxX), -180d, 180d);
        var minLat = Math.Clamp(Math.Min(extent.MinY, extent.MaxY), -SpatialConstants.WebMercatorMaxLatitude, SpatialConstants.WebMercatorMaxLatitude);
        var maxLat = Math.Clamp(Math.Max(extent.MinY, extent.MaxY), -SpatialConstants.WebMercatorMaxLatitude, SpatialConstants.WebMercatorMaxLatitude);
        return [minLon, minLat, maxLon, maxLat];
    }

    private static string SanitizeExportTilesKeySegment(string value)
    {
        var trimmed = value.Trim().Trim('/');
        var builder = new System.Text.StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        }

        return builder.Length == 0 ? "mapserver" : builder.ToString();
    }
}
