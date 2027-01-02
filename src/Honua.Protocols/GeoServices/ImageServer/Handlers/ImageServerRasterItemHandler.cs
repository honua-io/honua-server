// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Raster;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerRasterItemHandler
{
    private const int DefaultBinCount = 256;
    private readonly IRasterStore _rasterStore;
    private readonly ILogger<ImageServerRasterItemHandler> _logger;

    public ImageServerRasterItemHandler(
        IRasterStore rasterStore,
        ILogger<ImageServerRasterItemHandler> logger)
    {
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IResult> GetInfoAsync(HttpContext context, int layerId, long rasterId, CancellationToken cancellationToken)
        => ExecuteAsync(context, layerId, rasterId, "raster-item-info", raster =>
        {
            var transform = raster.GeoTransform;
            var spatialReference = raster.Srid is { } srid
                ? new SpatialReference { Wkid = srid, LatestWkid = srid }
                : null;
            var response = new RasterItemInfoResponse
            {
                Origin = transform is { Length: >= 6 }
                    ? new Point { X = transform[0], Y = transform[3] }
                    : null,
                BlockWidth = raster.Width,
                BlockHeight = raster.Height,
                PixelSizeX = transform is { Length: >= 6 } ? Math.Abs(transform[1]) : null,
                PixelSizeY = transform is { Length: >= 6 } ? Math.Abs(transform[5]) : null,
                Extent = BuildExtent(raster.Extent, spatialReference),
                BandCount = raster.BandCount,
                PixelType = ImageServerPixelTypes.ToServicePixelType(raster.PixelType) ?? "U8",
            };
            return Task.FromResult<(IResult Result, int Count)>((
                Results.Json(response, ImageServerJsonContext.Default.RasterItemInfoResponse), 1));
        }, cancellationToken);

    public Task<IResult> GetKeyPropertiesAsync(HttpContext context, int layerId, long rasterId, CancellationToken cancellationToken)
        => ExecuteAsync(context, layerId, rasterId, "raster-item-key-properties", raster =>
            Task.FromResult<(IResult Result, int Count)>((Results.Json(
                ImageServerKeyPropertiesHandler.BuildResponse(raster),
                ImageServerJsonContext.Default.KeyPropertiesResponse), raster.BandCount)), cancellationToken);

    public Task<IResult> GetHistogramsAsync(HttpContext context, int layerId, long rasterId, CancellationToken cancellationToken)
        => ExecuteAsync(context, layerId, rasterId, "raster-item-histograms", async raster =>
        {
            var histograms = await _rasterStore.GetHistogramsAsync(
                layerId, raster.Id, bands: null, DefaultBinCount, cancellationToken: cancellationToken);
            var entries = histograms.Select(ImageServerHistogramProjection.Project).ToArray();
            return (Results.Json(new HistogramsResourceResponse { Histograms = entries },
                ImageServerJsonContext.Default.HistogramsResourceResponse), entries.Length);
        }, cancellationToken);

    public Task<IResult> GetImageSupportDataAsync(HttpContext context, int layerId, long rasterId, CancellationToken cancellationToken)
        => ExecuteAsync(context, layerId, rasterId, "raster-item-image-support-data", async raster =>
        {
            // Adapt to the shared sensor-metadata companion rather than a new data pathway.
            // A raster item only carries image support data when its sensor/camera/orientation
            // row is modeled; plain COGs have none, so report not-available honestly instead of
            // fabricating an empty support-data document.
            var sensorMetadata = await _rasterStore.GetSensorMetadataAsync(new[] { raster.Id }, cancellationToken);
            if (!sensorMetadata.TryGetValue(raster.Id, out var metadata))
            {
                return (StandardErrorHelpers.CreateNotFound(
                    context, "Image support data is not available for this raster item."), 0);
            }

            var maskedFields = await ImageServerCatalogSecurity
                .TryResolveMasksAsync(context, layerId, cancellationToken)
                .ConfigureAwait(false);
            var response = new RasterItemImageSupportDataResponse
            {
                RasterId = raster.Id,
                Name = ImageServerCatalogSecurity.IsMasked(maskedFields, "Name") ? null : raster.Name,
                SensorName = metadata.SensorName,
                CameraModel = metadata.CameraModel,
                HasInteriorOrientation = !string.IsNullOrWhiteSpace(metadata.InteriorOrientationJson),
                HasExteriorOrientation = !string.IsNullOrWhiteSpace(metadata.ExteriorOrientationJson),
                HasRationalPolynomialCoefficients = !string.IsNullOrWhiteSpace(metadata.RpcJson),
                DemSource = metadata.DemSource,
            };

            return (Results.Json(response, ImageServerJsonContext.Default.RasterItemImageSupportDataResponse), 1);
        }, cancellationToken);

    public Task<IResult> GetRasterFileAsync(HttpContext context, int layerId, long rasterId, CancellationToken cancellationToken)
        => ExecuteAsync(context, layerId, rasterId, "raster-item-raster-file", raster =>
            // Honua stores raster pixels in the provider (PostGIS raster / analytic stores) rather
            // than referencing a downloadable source raster file, so there is no source file path to
            // stream. The raster item is confirmed to exist (ExecuteAsync resolved it), so this is a
            // precise capability-honest not-available response rather than a missing-item 404.
            Task.FromResult<(IResult Result, int Count)>((
                StandardErrorHelpers.CreateNotFound(
                    context,
                    "The source raster file is not available for download from this image service."),
                0)), cancellationToken);

    private async Task<IResult> ExecuteAsync(
        HttpContext context,
        int layerId,
        long rasterId,
        string operation,
        Func<RasterInfo, Task<(IResult Result, int Count)>> execute,
        CancellationToken cancellationToken)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            operation,
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, operation);
        scope.WithTag("honua.raster.id", rasterId);

        try
        {
            var raster = await _rasterStore.GetRasterInfoAsync(layerId, rasterId, cancellationToken);
            if (raster is not { } found)
            {
                ImageServerLog.NoRastersFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Raster item not found.");
            }

            var result = await execute(found);
            scope.SetSuccess(result.Count);
            return result.Result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.ServiceInfoFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while retrieving raster item metadata.");
        }
    }

    private static ImageServerExtent? BuildExtent(RasterExtent? extent, SpatialReference? fallbackSpatialReference)
        => extent is not { } value || (value.Srid is null && fallbackSpatialReference is null)
            ? null
            : new ImageServerExtent
            {
                XMin = value.XMin,
                YMin = value.YMin,
                XMax = value.XMax,
                YMax = value.YMax,
                SpatialReference = value.Srid is { } srid
                    ? new SpatialReference { Wkid = srid, LatestWkid = srid }
                    : fallbackSpatialReference!,
            };
}
