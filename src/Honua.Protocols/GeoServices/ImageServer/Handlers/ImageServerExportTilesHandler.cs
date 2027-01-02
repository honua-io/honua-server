// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Tiles;
using Honua.Protocols.GeoServices.GPServer;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Microsoft.AspNetCore.Http;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using CoreSpatialReference = Honua.Core.Features.Shared.Models.SpatialReference;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

using Honua.Protocols.GeoServices;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerExportTilesHandler
{
    private const string ExportTilesContentType = "application/zip";
    private const string ExportTilesStorageFormat = "zip";
    private const string ExportTilesTpkStorageFormat = "tpk";
    private const string ExportTilesTpkContentType = "application/octet-stream";
    private const int ExportTilesTileSizeBytesEstimate = 32 * 1024;

    private sealed record ExportTilesPlan
    {
        public required int LayerId { get; init; }
        public required RasterMergeStrategy MergeStrategy { get; init; }
        public required ImageServerMosaicRule MosaicRule { get; init; }
        public required ExportTileCoordinate[] Tiles { get; init; }
        public required long TotalTileCount { get; init; }
        public required double[] Bounds { get; init; }
        public required int MinZoom { get; init; }
        public required int MaxZoom { get; init; }
        public required bool ExceededTransferLimit { get; init; }
        public required RasterFormat RasterFormat { get; init; }
        public required string TileExtension { get; init; }
        public required DateTimeOffset? Timestamp { get; init; }
        public required DateTimeOffset? TimeStart { get; init; }
        public required bool TilePackage { get; init; }
        public required string StorageFormat { get; init; }
        public required string ContentType { get; init; }
    }

    private readonly record struct ExportTemporalMosaicSelection
    {
        public DateTimeOffset? Timestamp { get; init; }
        public DateTimeOffset? TimeStart { get; init; }
        public ImageServerMosaicRule MosaicRule { get; init; }
    }

    private readonly record struct ExportTilesPlanRequest
    {
        public required int LayerId { get; init; }
        public required IReadOnlyDictionary<string, StringValues> Values { get; init; }
        public string? PublicationId { get; init; }
        public required ExportTilesFormatMode FormatMode { get; init; }
    }

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterStore _rasterStore;
    private readonly ILogger<ImageServerExportTilesHandler> _logger;
    private readonly ICloudFileStorage? _storage;
    private readonly ITileExportJobService? _tileExportJobService;

    public ImageServerExportTilesHandler(
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        ILogger<ImageServerExportTilesHandler> logger,
        ICloudFileStorage? storage = null,
        ITileExportJobService? tileExportJobService = null)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _storage = storage;
        _tileExportJobService = tileExportJobService;
    }

    public async Task<IResult> EstimateAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        CancellationToken cancellationToken)
    {
        var (plan, error) = await TryBuildExportTilesPlanAsync(
                context,
                new ExportTilesPlanRequest { LayerId = layerId, Values = values, FormatMode = ExportTilesFormatMode.Estimate },
                cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var tileCount = plan!.TotalTileCount;
        var estimatedSizeBytes = tileCount > long.MaxValue / ExportTilesTileSizeBytesEstimate
            ? long.MaxValue
            : tileCount * ExportTilesTileSizeBytesEstimate;
        var response = new ImageServerExportTilesEstimateResponse
        {
            TileCount = tileCount,
            Size = estimatedSizeBytes,
            SizeUnit = "bytes",
            EstimatedSizeBytes = estimatedSizeBytes,
            MinZoom = plan.MinZoom,
            MaxZoom = plan.MaxZoom,
            TilePackage = plan.TilePackage,
            StorageFormat = plan.StorageFormat,
            ContentType = plan.ContentType,
            ExceededTransferLimit = plan.ExceededTransferLimit,
        };

        return Results.Json(response, ImageServerJsonContext.Default.ImageServerExportTilesEstimateResponse);
    }

    public async Task<IResult> ExportTilesAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        CancellationToken cancellationToken)
        => await ExportTilesCoreAsync(
            context,
            layerId,
            values,
            publicationId: null,
            cancellationToken).ConfigureAwait(false);

    public async Task<IResult> ExportTilesAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        string publicationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationId);
        return await ExportTilesCoreAsync(
            context,
            layerId,
            values,
            publicationId,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<IResult> ExportTilesCoreAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        string? publicationId,
        CancellationToken cancellationToken)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "export-tiles",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "exportTiles");

        // Explicit Compact Cache V2 / TPKX negotiation submits a durable asynchronous job and
        // returns a GSR { jobId, jobStatus } envelope. All other requests keep the existing
        // synchronous flat-ZIP / exploded-TPK behavior byte-for-byte.
        if (IsCompactV2Requested(values) && _tileExportJobService is not null)
        {
            return await SubmitDurableExportAsync(
                context,
                layerId,
                values,
                publicationId,
                cancellationToken).ConfigureAwait(false);
        }

        var (plan, error) = await TryBuildExportTilesPlanAsync(
                context,
                new ExportTilesPlanRequest { LayerId = layerId, Values = values, PublicationId = publicationId, FormatMode = ExportTilesFormatMode.Export },
                cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        if (plan!.ExceededTransferLimit)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                TileExportGridPlanner.DescribeTransferLimit(plan.TotalTileCount, plan.Tiles.Length));
        }

        layerId = plan.LayerId;
        if (_storage is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(
                context,
                "Cloud file storage is not configured. exportTiles requires storage-backed artifacts.");
        }

        if (context.RequestServices.GetService<ExportTilesArtifactBudget>()?.TryTake(context.User) is { } retryAfter)
        {
            return StandardErrorHelpers.CreateTooManyRequests(context, ExportTilesArtifactBudget.RefusedMessage, retryAfter);
        }

        ImageServerLog.ExportTilesRequested(_logger, layerId, plan.Tiles.Length);
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            "ImageServer exportTiles",
            ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.ImageServer);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "exportTiles");
        activity?.SetTag("honua.imageserver.tile_count", plan.Tiles.Length);

        var stopwatch = Stopwatch.StartNew();
        await using var archiveStream = new MemoryStream();
        var exportedTileCount = 0;

        var cogStream = await ImageServerExportTilesCogSupport.ResolveStreamAsync(
            context, new CogExportTilesLookup { GraphProvider = _graphProvider, LayerId = layerId, PublicationId = publicationId, Format = plan.RasterFormat, Tiles = plan.Tiles }, cancellationToken).ConfigureAwait(false);
        try
        {
            // Render each populated tile once; flatten into a {z}/{x}/{y}.ext ZIP
            // or package into the GSR exploded-cache TPK layout via the shared writer.
            async IAsyncEnumerable<TilePackageWriter.PackagedTile> ReadTilesAsync(
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
            {
                var isLockRaster = plan.MosaicRule.Method == MosaicMethod.LockRaster;
                var ordering = plan.MosaicRule.ToOrdering();
                var attributeSort = plan.MosaicRule.ToAttributeSort();
                foreach (var tile in plan.Tiles)
                {
                    token.ThrowIfCancellationRequested();
                    var tileGeometry = ImageServerMosaicHelpers.CreateTileEnvelope(tile.Z, tile.Y, tile.X);
                    var selectedRasters = await _rasterStore.QueryRastersAsync(
                        layerId,
                        new RasterSelectionQuery
                        {
                            Geometry = tileGeometry,
                            GeometrySrid = 3857,
                            Timestamp = isLockRaster ? null : plan.Timestamp,
                            TimeStart = isLockRaster ? null : plan.TimeStart,
                        },
                        token).ConfigureAwait(false);
                    selectedRasters = plan.MosaicRule.RestrictToLockedRasters(selectedRasters);

                    if (selectedRasters.Length == 0)
                    {
                        continue;
                    }

                    var tileResult = selectedRasters.Length == 1
                        ? await _rasterStore.GetImageTileAsync(
                            layerId,
                            selectedRasters[0].Id,
                            tile.Z,
                            tile.Y,
                            tile.X,
                            plan.RasterFormat,
                            token).ConfigureAwait(false)
                        : await _rasterStore.GetMosaicImageTileAsync(
                            new RasterMosaicTileRequest
                            {
                                LayerId = layerId,
                                RasterIds = Array.ConvertAll(selectedRasters, static raster => raster.Id),
                                MergeStrategy = plan.MergeStrategy,
                                Ordering = ordering,
                                AttributeSort = attributeSort,
                                Format = plan.RasterFormat,
                                Level = tile.Z,
                                Row = tile.Y,
                                Col = tile.X,
                            },
                            token).ConfigureAwait(false);

                    if (tileResult is null)
                    {
                        continue;
                    }

                    yield return new TilePackageWriter.PackagedTile(tile.Z, tile.X, tile.Y, tileResult.Value.Data);
                }
            }

            var tileStream = cogStream ?? ReadTilesAsync(cancellationToken);
            if (plan.TilePackage)
            {
                exportedTileCount = await TilePackageWriter.WriteAsync(
                    archiveStream,
                    $"imageserver-{layerId.ToString(CultureInfo.InvariantCulture)}",
                    plan.TileExtension,
                    ResolveEsriCacheFormat(plan.RasterFormat),
                    plan.Bounds,
                    tileStream,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: true);
                await foreach (var tile in tileStream.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    var entry = archive.CreateEntry(
                        $"{tile.Level}/{tile.Column}/{tile.Row}.{plan.TileExtension}",
                        CompressionLevel.Fastest);
                    await using var entryStream = entry.Open();
                    await entryStream.WriteAsync(tile.Bytes, cancellationToken).ConfigureAwait(false);
                    exportedTileCount++;
                }
            }

            if (exportedTileCount == 0)
            {
                return StandardErrorHelpers.CreateNotFound(context, "No exportable image tiles found for the request.");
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
            var fileName = $"imageserver-{layerId.ToString(CultureInfo.InvariantCulture)}-{uploadedAt:yyyyMMddHHmmss}-tiles.{archiveExtension}";
            var uploadResult = await _storage.UploadAsync(new FileUploadRequest
            {
                Content = archiveStream,
                FileName = fileName,
                ContentType = archiveContentType,
                SizeBytes = archiveStream.Length,
                TimeToLive = ttl,
                Folder = "imageserver/export-tiles",
                Metadata = ImmutableDictionary<string, string>.Empty
                    .Add("operation", "exportTiles")
                    .Add("layerId", layerId.ToString(CultureInfo.InvariantCulture))
                    .Add("tileMatrixSetId", "WebMercatorQuad")
                    .Add("storageFormat", plan.TilePackage ? ExportTilesTpkStorageFormat : ExportTilesStorageFormat)
                    .Add("minZoom", plan.MinZoom.ToString(CultureInfo.InvariantCulture))
                    .Add("maxZoom", plan.MaxZoom.ToString(CultureInfo.InvariantCulture))
            }, cancellationToken).ConfigureAwait(false);

            if (!uploadResult.Success || uploadResult.File is null)
            {
                return StandardErrorHelpers.CreateInternalServerError(
                    context,
                    "ImageServer exportTiles storage upload failed.");
            }

            var signedUrlLifetime = storageOptions?.SignedUrlLifetime;
            if (!signedUrlLifetime.HasValue || signedUrlLifetime.Value <= TimeSpan.Zero)
            {
                signedUrlLifetime = TimeSpan.FromMinutes(15);
            }

            var downloadUrl = await _storage.GetPresignedUrlAsync(
                uploadResult.File.FileId,
                signedUrlLifetime,
                cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();
            ImageServerLog.ExportTilesCompleted(
                _logger,
                layerId,
                exportedTileCount,
                uploadResult.File.SizeBytes,
                stopwatch.Elapsed.TotalMilliseconds);
            HonuaTelemetry.SetSuccess(activity, exportedTileCount);
            HonuaTelemetry.CategorizeLatency(activity, stopwatch.Elapsed.TotalMilliseconds);
            scope.SetSuccess(exportedTileCount);

            var response = new ImageServerExportTilesResponse
            {
                JobStatus = "esriJobSucceeded",
                LayerId = layerId,
                TileCount = exportedTileCount,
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
                    new ImageServerExportTilesFileInfo
                    {
                        Name = uploadResult.File.FileName,
                        FileId = uploadResult.File.FileId,
                        Url = downloadUrl,
                        ContentType = uploadResult.File.ContentType,
                        Size = uploadResult.File.SizeBytes,
                    },
                ],
                Results = new ImageServerExportTilesResults
                {
                    OutServiceUrl = new ImageServerExportTilesResultValue
                    {
                        ParamUrl = downloadUrl,
                        Value = downloadUrl,
                    },
                },
            };

            return Results.Json(response, ImageServerJsonContext.Default.ImageServerExportTilesResponse);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (CogTileRefusedException refused)
        {
            return CogTileRefusalHttpResults.TryCreate(context, refused.Lookup)
                ?? StandardErrorHelpers.CreateServiceUnavailable(context, refused.Message);
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.ExportTilesFailed(_logger, ex, layerId, ex.Message);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "ImageServer exportTiles failed.");
        }
    }

    private async Task<(ExportTilesPlan? Plan, IResult? Error)> TryBuildExportTilesPlanAsync(
        HttpContext context,
        ExportTilesPlanRequest request,
        CancellationToken cancellationToken)
    {
        var (layerId, values, publicationId) = (request.LayerId, request.Values, request.PublicationId);
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resolved = publicationId is null
            ? ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context)
            : ImageServerV2Lookups.FindByPublicationId(snapshot, publicationId, context);
        if (resolved is not { } resolvedLayer || !snapshot.IsRoutable(resolvedLayer.Publication))
        {
            ImageServerLog.LayerNotFound(_logger, layerId);
            return (null, StandardErrorHelpers.CreateNotFound(context, "Layer not found."));
        }

        if (resolvedLayer.Resource is not { } currentResource
            || !snapshot.Index.ServicesById.TryGetValue(resolvedLayer.Publication.ServiceId, out var currentService)
            || !ServiceProtocols.IsProtocolEnabled(currentService, ServiceProtocols.ImageServer))
        {
            ImageServerLog.LayerNotFound(_logger, layerId);
            return (null, StandardErrorHelpers.CreateNotFound(context, "Layer not found."));
        }

        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context,
            currentResource,
            AuthorizationOperation.Export,
            currentService,
            cancellationToken).ConfigureAwait(false);
        if (accessError is not null)
        {
            return (null, accessError);
        }

        var storageLayerId = snapshot.ResolveStorageLayerId(resolvedLayer.Publication) ?? layerId;
        if (publicationId is not null && storageLayerId != layerId)
        {
            ImageServerLog.LayerNotFound(_logger, layerId);
            return (null, StandardErrorHelpers.CreateNotFound(context, "Layer not found."));
        }

        if (!RasterParsingHelpers.TryParseRasterFormat(ImageServerRequestValues.GetString(values, "format"), out var rasterFormat) ||
            rasterFormat is RasterFormat.COG or RasterFormat.Raw)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context,
                "format must be one of the supported tile formats: png, jpg, jpeg, tiff, tif."));
        }

        if (!TryResolveTileExtension(rasterFormat, out var tileExtension))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "Unsupported tile format."));
        }

        var (temporalMosaic, temporalMosaicError) = await ResolveMosaicAndTimeAsync(
            context,
            (currentResource, values),
            cancellationToken).ConfigureAwait(false);
        if (temporalMosaicError is not null)
        {
            return (null, temporalMosaicError);
        }

        var timestamp = temporalMosaic.Timestamp;
        var timeStart = temporalMosaic.TimeStart;
        var parsedMosaicRule = temporalMosaic.MosaicRule;

        var limits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles;
        if (!ExportTilesRequestParser.TryParseExportTileLevels(
                ImageServerRequestValues.GetString(values, "levels"),
                ImageServerRequestValues.GetString(values, "minZoom"),
                ImageServerRequestValues.GetString(values, "maxZoom"),
                limits,
                out var requestedZooms,
                out var minZoom,
                out var maxZoom,
                out var levelsError))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, levelsError ?? "Invalid levels parameter."));
        }

        var maxTilesResult = GeoServicesExportTilesExtentParser.ParseMaxTiles(ImageServerRequestValues.GetString(values, "maxTiles"), limits);
        if (!maxTilesResult.IsValid)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, maxTilesResult.Error ?? "Invalid maxTiles parameter."));
        }
        var maxTiles = maxTilesResult.MaxTiles;

        if (!TryParseExportTilesExtent(
                ImageServerRequestValues.GetString(values, "exportExtent") ?? ImageServerRequestValues.GetString(values, "bbox"),
                ImageServerRequestValues.GetString(values, "exportExtentSR") ?? ImageServerRequestValues.GetString(values, "bboxSR"),
                out var sourceExtent,
                out var sourceSrid,
                out var extentError))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, extentError ?? "Invalid exportExtent parameter."));
        }

        var extentTransform = await TryTransformExtentAsync(
            context,
            sourceExtent,
            sourceSrid,
            CoreSpatialReference.WGS84.Wkid,
            cancellationToken).ConfigureAwait(false);
        if (!extentTransform.IsSuccess)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context,
                extentTransform.Error ?? "Invalid exportExtent spatial reference."));
        }

        var mosaicRuleRaw = ImageServerRequestValues.GetString(values, "mosaicRule");
        var mergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(resolvedLayer.Resource, parsedMosaicRule);
        if (await ImageServerExportTilesCogSupport.ValidateAsync(
                new CogExportValidationContext { HttpContext = context, Snapshot = snapshot, Publication = resolvedLayer.Publication, MergeStrategy = mergeStrategy, MosaicRule = mosaicRuleRaw },
                cancellationToken).ConfigureAwait(false) is { } cogError)
        {
            return (null, cogError);
        }

        var bounds = NormalizeExportTilesBounds(extentTransform.Extent);
        var totalTileCount = ExportTileGrid.Count(bounds, requestedZooms);
        var exceededTransferLimit = totalTileCount > maxTiles;
        var selectedTiles = ExportTileGrid.Build(bounds, requestedZooms, maxTiles);
        if (selectedTiles.Length == 0)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "exportTiles selected no tiles."));
        }

        if (ExportTilesRequestParser.ValidateExportBy(ImageServerRequestValues.GetString(values, "exportBy")) is { } exportByError)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, exportByError));
        }

        var package = ExportTilesRequestParser.ResolveExportTilesPackage(
            ImageServerRequestValues.GetString(values, "tilePackage"),
            ResolveStorageFormat(values, request.FormatMode),
            request.FormatMode);
        if (package.Error is not null)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, package.Error));
        }

        return (new ExportTilesPlan
        {
            LayerId = storageLayerId,
            MergeStrategy = mergeStrategy,
            MosaicRule = parsedMosaicRule,
            Tiles = selectedTiles,
            TotalTileCount = totalTileCount,
            Bounds = bounds,
            MinZoom = minZoom,
            MaxZoom = maxZoom,
            ExceededTransferLimit = exceededTransferLimit,
            RasterFormat = rasterFormat,
            TileExtension = tileExtension,
            Timestamp = timestamp,
            TimeStart = timeStart,
            TilePackage = package.TilePackage,
            StorageFormat = package.StorageFormat,
            ContentType = package.ContentType
        }, null);
    }


    private static async Task<(ExportTemporalMosaicSelection Selection, IResult? Error)> ResolveMosaicAndTimeAsync(
        HttpContext context,
        (MetadataV2Object Resource, IReadOnlyDictionary<string, StringValues> Values) input,
        CancellationToken cancellationToken)
    {
        var rawTime = ImageServerRequestValues.GetString(input.Values, "time");
        if (!ImageServerMosaicHelpers.TryParseTime(rawTime, out var timestamp, out var timeStart, out var timeError))
        {
            return (default, StandardErrorHelpers.CreateBadRequest(context, timeError ?? "Invalid time parameter."));
        }

        if (ImageServerMosaicHelpers.RequireTemporalMosaicAccess(context, timestamp, timeStart) is { } editionError)
        {
            return (default, editionError);
        }

        var rawMosaicRule = ImageServerRequestValues.GetString(input.Values, "mosaicRule");
        var (parsedMosaicRule, mosaicRuleError) = ParseExportMosaicRule(context, rawMosaicRule);
        if (mosaicRuleError is not null)
        {
            return (default, mosaicRuleError);
        }

        var maskError = await ImageServerCatalogSecurity.ValidateMosaicAndTimeAsync(
            context,
            input.Resource,
            (timestamp, timeStart, parsedMosaicRule),
            "Tile export references a masked catalog field.",
            cancellationToken).ConfigureAwait(false);
        return maskError is not null
            ? (default, maskError)
            : (new ExportTemporalMosaicSelection { Timestamp = timestamp, TimeStart = timeStart, MosaicRule = parsedMosaicRule }, null);
    }

    private static (ImageServerMosaicRule Rule, IResult? Error) ParseExportMosaicRule(
        HttpContext context,
        string? rawMosaicRule)
    {
        if (!ImageServerMosaicRule.TryParse(rawMosaicRule, out var rule, out var parseError, out var isNotImplemented))
        {
            return (default, isNotImplemented
                ? StandardErrorHelpers.CreateNotImplemented(context, parseError)
                : StandardErrorHelpers.CreateBadRequest(context, parseError));
        }

        if (!rule.IsSupportedByTileExport)
        {
            return (default, StandardErrorHelpers.CreateNotImplemented(
                context,
                ImageServerMosaicRule.TileExportUnsupportedMethodMessage));
        }

        return (rule, null);
    }

    private static string ResolveEsriCacheFormat(RasterFormat format)
        => format switch
        {
            RasterFormat.PNG => "PNG",
            RasterFormat.JPEG => "JPEG",
            RasterFormat.TIFF => "TIFF",
            _ => "PNG",
        };


    private static bool TryParseExportTilesExtent(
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
        srid = CoreSpatialReference.WGS84.Wkid;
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

        srid = parsedSrid ?? CoreSpatialReference.WGS84.Wkid;
        if (!TryParseBbox(trimmed, out extent))
        {
            error = "Invalid exportExtent parameter. Expected xmin,ymin,xmax,ymax or an extent JSON object.";
            return false;
        }

        return true;
    }

    private static bool TryParseBbox(string value, out SkiaMapRenderer.RenderExtent extent)
    {
        extent = default;
        var parsed = BoundingBoxOrdinates.Parse(value);
        if (!parsed.Succeeded || parsed.Ordinates.Length != 4)
        {
            return false;
        }

        var (xmin, ymin, xmax, ymax) = BoundingBoxOrdinates.Horizontal(parsed.Ordinates);
        if (ymin >= ymax || xmin >= xmax)
        {
            return false;
        }

        extent = new SkiaMapRenderer.RenderExtent(xmin, ymin, xmax, ymax);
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

    private static bool TryResolveTileExtension(RasterFormat format, out string extension)
    {
        extension = format switch
        {
            RasterFormat.PNG => "png",
            RasterFormat.JPEG => "jpg",
            RasterFormat.TIFF => "tif",
            _ => string.Empty,
        };

        return extension.Length > 0;
    }

    // -----------------------------------------------------------------------
    // Asynchronous durable exportTiles (Compact Cache V2 / TPKX)
    // -----------------------------------------------------------------------

    internal const string CompactV2StorageMode = ExportTilesRequestParser.CompactV2StorageMode;

    private string? ResolveStorageFormat(IReadOnlyDictionary<string, StringValues> values, ExportTilesFormatMode mode)
    {
        var storageFormat = ImageServerRequestValues.GetString(values, "storageFormat");
        return mode == ExportTilesFormatMode.Estimate && _tileExportJobService is not null
            ? ExportTilesRequestParser.ResolveDurableEstimateStorageFormat(
                ImageServerRequestValues.GetString(values, "storageFormatType"), storageFormat)
            : storageFormat;
    }

    private static bool IsCompactV2Requested(IReadOnlyDictionary<string, StringValues> values)
        => ExportTilesRequestParser.IsCompactV2Requested(
            ImageServerRequestValues.GetString(values, "storageFormatType"),
            ImageServerRequestValues.GetString(values, "storageFormat"));

    private async Task<IResult> SubmitDurableExportAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        string? publicationId,
        CancellationToken cancellationToken)
    {
        var (plan, error) = await TryBuildDurableExportPlanAsync(
            context,
            layerId,
            values,
            publicationId,
            cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        try
        {
            var job = await _tileExportJobService!.SubmitAsync(
                plan!,
                idempotencyKey: ImageServerRequestValues.GetString(values, "idempotencyKey"),
                correlationId: context.TraceIdentifier,
                context.User,
                cancellationToken).ConfigureAwait(false);
            ImageServerLog.ExportTilesRequested(_logger, layerId, plan!.ZoomLevels.Length);
            return TypedResults.Json(
                new ImageServerExportTilesJobSubmitResponse { JobId = job.OperationId },
                ImageServerJsonContext.Default.ImageServerExportTilesJobSubmitResponse);
        }
        catch (Exception exception) when (TileExportAdapterResults.TryMap(context, exception) is { } mapped)
        {
            return mapped;
        }
    }

    public Task<IResult> GetJobStatusAsync(HttpContext context, int layerId, string jobId, CancellationToken cancellationToken)
        => GetJobStatusCoreAsync(context, jobId, ScopeFor(layerId), cancellationToken);

    public async Task<IResult> GetJobStatusAsync(
        HttpContext context,
        int layerId,
        string jobId,
        string publicationId,
        CancellationToken cancellationToken)
    {
        var publicationError = await AuthorizeJobPublicationAsync(
            context,
            layerId,
            publicationId,
            cancellationToken).ConfigureAwait(false);
        return publicationError ?? await GetJobStatusCoreAsync(
            context,
            jobId,
            ScopeFor(layerId, publicationId),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<IResult> GetJobStatusCoreAsync(
        HttpContext context,
        string jobId,
        TileExportJobScope scope,
        CancellationToken cancellationToken)
    {
        if (_tileExportJobService is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(context, "Asynchronous tile-export jobs are not available.");
        }

        try
        {
            var job = await _tileExportJobService
                .GetStatusAsync(jobId, scope, context.User, cancellationToken).ConfigureAwait(false);
            return TypedResults.Json(
                new ImageServerExportTilesJobStatusResponse
                {
                    JobId = job.OperationId,
                    JobStatus = GPServerStatusMapping.ToEsriJobStatus(job.Status),
                    PercentComplete = job.PercentComplete,
                    Messages = BuildJobMessages(job),
                },
                ImageServerJsonContext.Default.ImageServerExportTilesJobStatusResponse);
        }
        catch (Exception exception) when (TileExportAdapterResults.TryMap(context, exception) is { } mapped)
        {
            return mapped;
        }
    }

    public Task<IResult> CancelJobAsync(HttpContext context, int layerId, string jobId, CancellationToken cancellationToken)
        => CancelJobCoreAsync(context, jobId, ScopeFor(layerId), cancellationToken);

    public async Task<IResult> CancelJobAsync(
        HttpContext context,
        int layerId,
        string jobId,
        string publicationId,
        CancellationToken cancellationToken)
    {
        var publicationError = await AuthorizeJobPublicationAsync(
            context,
            layerId,
            publicationId,
            cancellationToken).ConfigureAwait(false);
        return publicationError ?? await CancelJobCoreAsync(
            context,
            jobId,
            ScopeFor(layerId, publicationId),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<IResult> CancelJobCoreAsync(
        HttpContext context,
        string jobId,
        TileExportJobScope scope,
        CancellationToken cancellationToken)
    {
        if (_tileExportJobService is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(context, "Asynchronous tile-export jobs are not available.");
        }

        try
        {
            await _tileExportJobService.CancelAsync(jobId, scope, context.User, cancellationToken).ConfigureAwait(false);
            var job = await _tileExportJobService.GetStatusAsync(jobId, scope, context.User, cancellationToken).ConfigureAwait(false);
            return TypedResults.Json(
                new ImageServerExportTilesJobStatusResponse
                {
                    JobId = job.OperationId,
                    JobStatus = GPServerStatusMapping.ToEsriJobStatus(job.Status),
                    PercentComplete = job.PercentComplete,
                    Messages = BuildJobMessages(job),
                },
                ImageServerJsonContext.Default.ImageServerExportTilesJobStatusResponse);
        }
        catch (Exception exception) when (TileExportAdapterResults.TryMap(context, exception) is { } mapped)
        {
            return mapped;
        }
    }

    public Task<IResult> GetJobResultAsync(HttpContext context, int layerId, string jobId, CancellationToken cancellationToken)
        => GetJobResultCoreAsync(context, jobId, ScopeFor(layerId), cancellationToken);

    public async Task<IResult> GetJobResultAsync(
        HttpContext context,
        int layerId,
        string jobId,
        string publicationId,
        CancellationToken cancellationToken)
    {
        var publicationError = await AuthorizeJobPublicationAsync(
            context,
            layerId,
            publicationId,
            cancellationToken).ConfigureAwait(false);
        return publicationError ?? await GetJobResultCoreAsync(
            context,
            jobId,
            ScopeFor(layerId, publicationId),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<IResult> GetJobResultCoreAsync(
        HttpContext context,
        string jobId,
        TileExportJobScope scope,
        CancellationToken cancellationToken)
    {
        if (_tileExportJobService is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(context, "Asynchronous tile-export jobs are not available.");
        }

        try
        {
            var result = await _tileExportJobService
                .GetResultAsync(jobId, scope, context.User, cancellationToken).ConfigureAwait(false);
            return TypedResults.Json(
                new ImageServerExportTilesJobResultResponse
                {
                    JobId = jobId,
                    Results = new ImageServerExportTilesJobResults
                    {
                        OutServiceUrl = new ImageServerExportTilesJobResultValue
                        {
                            Value = result.DownloadUrl,
                            ExpiresAt = result.ExpiresAt,
                        },
                    },
                },
                ImageServerJsonContext.Default.ImageServerExportTilesJobResultResponse);
        }
        catch (Exception exception) when (TileExportAdapterResults.TryMap(context, exception) is { } mapped)
        {
            return mapped;
        }
    }

    private async Task<IResult?> AuthorizeJobPublicationAsync(
        HttpContext context,
        int layerId,
        string publicationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationId);
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resolved = ImageServerV2Lookups.FindByPublicationId(snapshot, publicationId, context);
        if (resolved is not { } resolvedLayer || !snapshot.IsRoutable(resolvedLayer.Publication))
        {
            return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
        }

        if (resolvedLayer.Resource is not { } currentResource
            || !snapshot.Index.ServicesById.TryGetValue(resolvedLayer.Publication.ServiceId, out var currentService)
            || !ServiceProtocols.IsProtocolEnabled(currentService, ServiceProtocols.ImageServer)
            || snapshot.ResolveStorageLayerId(resolvedLayer.Publication) != layerId)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
        }

        return await AccessPolicyHelpers.RequireResourceAccessAsync(
            context,
            currentResource,
            AuthorizationOperation.Export,
            currentService,
            cancellationToken).ConfigureAwait(false);
    }

    private static TileExportJobScope ScopeFor(int layerId, string? publicationId = null)
        => new(TileExportSourceKind.Raster, BuildJobResourceId(layerId, publicationId));

    private static string BuildJobResourceId(int layerId, string? publicationId)
    {
        if (publicationId is null)
        {
            return layerId.ToString(CultureInfo.InvariantCulture);
        }

        var publicationHash = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(publicationId)));
        return string.Concat(
            "publication:",
            publicationHash,
            ":layer:",
            layerId.ToString(CultureInfo.InvariantCulture));
    }

    private static IReadOnlyList<ImageServerExportTilesJobMessage> BuildJobMessages(
        Honua.Core.Features.ControlPlane.Domain.ExecutionJobRecord job)
        => job.Status == Honua.Core.Features.ControlPlane.Domain.ExecutionJobStatus.Failed
            && !string.IsNullOrWhiteSpace(job.ErrorMessage)
                ? [new ImageServerExportTilesJobMessage { Type = "esriJobMessageTypeError", Description = job.ErrorMessage }]
                : [];

    private async Task<(TileExportJobPlan? Plan, IResult? Error)> TryBuildDurableExportPlanAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        string? publicationId,
        CancellationToken cancellationToken)
    {
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resolved = publicationId is null
            ? ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context)
            : ImageServerV2Lookups.FindByPublicationId(snapshot, publicationId, context);
        if (resolved is not { } resolvedLayer || !snapshot.IsRoutable(resolvedLayer.Publication))
        {
            return (null, StandardErrorHelpers.CreateNotFound(context, "Layer not found."));
        }

        if (resolvedLayer.Resource is not { } currentResource
            || !snapshot.Index.ServicesById.TryGetValue(resolvedLayer.Publication.ServiceId, out var currentService)
            || !ServiceProtocols.IsProtocolEnabled(currentService, ServiceProtocols.ImageServer))
        {
            return (null, StandardErrorHelpers.CreateNotFound(context, "Layer not found."));
        }

        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context,
            currentResource,
            AuthorizationOperation.Export,
            currentService,
            cancellationToken).ConfigureAwait(false);
        if (accessError is not null)
        {
            return (null, accessError);
        }

        var storageLayerId = snapshot.ResolveStorageLayerId(resolvedLayer.Publication) ?? layerId;
        if (publicationId is not null && storageLayerId != layerId)
        {
            return (null, StandardErrorHelpers.CreateNotFound(context, "Layer not found."));
        }

        if (!RasterParsingHelpers.TryParseRasterFormat(ImageServerRequestValues.GetString(values, "format"), out var rasterFormat)
            || !TryResolveDurableImageFormat(rasterFormat, out var tileImageFormat))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context, "Compact Cache V2 tile export supports only png or jpeg tile formats."));
        }

        var (durableMosaic, durableMosaicError) = await ResolveMosaicAndTimeAsync(
            context,
            (currentResource, values),
            cancellationToken).ConfigureAwait(false);
        if (durableMosaicError is not null)
        {
            return (null, durableMosaicError);
        }

        var limits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles;
        if (!ExportTilesRequestParser.TryParseExportTileLevels(
                ImageServerRequestValues.GetString(values, "levels"),
                ImageServerRequestValues.GetString(values, "minZoom"),
                ImageServerRequestValues.GetString(values, "maxZoom"),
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

        var maxTilesResult = GeoServicesExportTilesExtentParser.ParseMaxTiles(ImageServerRequestValues.GetString(values, "maxTiles"), limits);
        if (!maxTilesResult.IsValid)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, maxTilesResult.Error ?? "Invalid maxTiles parameter."));
        }
        var maxTiles = maxTilesResult.MaxTiles;

        if (!TryParseExportTilesExtent(
                ImageServerRequestValues.GetString(values, "exportExtent") ?? ImageServerRequestValues.GetString(values, "bbox"),
                ImageServerRequestValues.GetString(values, "exportExtentSR") ?? ImageServerRequestValues.GetString(values, "bboxSR"),
                out var sourceExtent,
                out var sourceSrid,
                out var extentError))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, extentError ?? "Invalid exportExtent parameter."));
        }

        var extentTransform = await TryTransformExtentAsync(
            context, sourceExtent, sourceSrid, CoreSpatialReference.WGS84.Wkid, cancellationToken).ConfigureAwait(false);
        if (!extentTransform.IsSuccess)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context, extentTransform.Error ?? "Invalid exportExtent spatial reference."));
        }

        var mosaicRuleRaw = ImageServerRequestValues.GetString(values, "mosaicRule");
        var mergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(resolvedLayer.Resource, durableMosaic.MosaicRule);
        if (await ImageServerExportTilesCogSupport.ValidateAsync(
                new CogExportValidationContext { HttpContext = context, Snapshot = snapshot, Publication = resolvedLayer.Publication, MergeStrategy = mergeStrategy, MosaicRule = mosaicRuleRaw },
                cancellationToken).ConfigureAwait(false) is { } cogError)
        {
            return (null, cogError);
        }

        var bounds = NormalizeExportTilesBounds(extentTransform.Extent);
        var timeRaw = ImageServerRequestValues.GetString(values, "time");

        var descriptor = new TileExportRasterSourceDescriptor(
            snapshot.Revision,
            storageLayerId.ToString(CultureInfo.InvariantCulture),
            string.IsNullOrWhiteSpace(mosaicRuleRaw) ? mergeStrategy.ToString() : mosaicRuleRaw.Trim(),
            string.IsNullOrWhiteSpace(timeRaw) ? null : timeRaw.Trim(),
            BuildRasterFingerprint(mergeStrategy, mosaicRuleRaw, timeRaw, tileImageFormat));

        var plan = new TileExportJobPlan
        {
            SourceKind = TileExportSourceKind.Raster,
            // HTTP routes bind to their exact resolved publication; publication-free handler
            // callers bind to the storage layer. A same-layer publication cannot adopt the job.
            ResourceId = BuildJobResourceId(storageLayerId, publicationId),
            Source = descriptor,
            ZoomLevels = [.. requestedZooms],
            West = bounds[0],
            South = bounds[1],
            East = bounds[2],
            North = bounds[3],
            TileImageFormat = tileImageFormat,
            PackageFormat = TileExportPackageFormat.Tpkx,
            MaxTiles = maxTiles,
            MaxArtifactBytes = 1024L * 1024 * 1024,
            RetentionSeconds = ResolveRetentionSeconds(context),
        };

        return (plan, null);
    }

    private static bool TryResolveDurableImageFormat(RasterFormat format, out string tileImageFormat)
    {
        tileImageFormat = format switch
        {
            RasterFormat.PNG => "PNG",
            RasterFormat.JPEG => "JPEG",
            _ => string.Empty,
        };
        return tileImageFormat.Length > 0;
    }

    private static int ResolveRetentionSeconds(HttpContext context)
    {
        var ttl = context.RequestServices.GetService<IOptions<CloudStorageOptions>>()?.Value.DefaultTimeToLive;
        var seconds = ttl is { } value && value > TimeSpan.Zero ? (long)value.TotalSeconds : 86_400L;
        return (int)Math.Clamp(seconds, 60L, 7L * 24 * 60 * 60);
    }

    private static string BuildRasterFingerprint(RasterMergeStrategy mergeStrategy, string? mosaicRule, string? time, string format)
    {
        var canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"{mergeStrategy}|{mosaicRule ?? string.Empty}|{time ?? string.Empty}|{format}");
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }
}
