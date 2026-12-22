// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.SharedCaching;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    // Map viewers issue GetMap requests in bursts. Share the bounded queue unless the operator overrides the wait.
    private static readonly HeavyWorkOperation GetMapAdmission = new("wms.getmap", DefaultAcquireTimeoutMs: 250);

    private static async Task<IResult> HandleWmsGetMap(
        HttpContext context,
        MetadataV2Service service,
        WmsLayer[] accessibleLayers,
        string serviceId,
        ILogger logger)
    {
        SharedCacheResponse.UseClass(context, ResponseCacheClass.Tile);
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        OgcClassicLog.WmsRequested(logger, serviceId, "GetMap");
        var stopwatch = Stopwatch.StartNew();
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.MapRender, ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OgcMaps);
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "wms-getmap");

        var query = context.Request.Query;
        if (!TryGetRequiredQueryValue(query, "LAYERS", out var layersParam))
        {
            return CreateWmsServiceException(context, "MissingParameterValue", "LAYERS parameter is required.");
        }

        if (!TryGetRequiredQueryValue(query, "STYLES", out var stylesParam, allowEmpty: true))
        {
            return CreateWmsServiceException(context, "MissingParameterValue", "STYLES parameter is required.");
        }

        if (!TryGetRequiredQueryValue(query, "BBOX", out var bboxValue))
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", "Invalid BBOX parameter. Expected format: xmin,ymin,xmax,ymax.");
        }

        if (!TryGetRequiredWmsVersion(query, out var versionValue))
        {
            return CreateWmsServiceException(context, "MissingParameterValue", "VERSION parameter is required.");
        }

        if (!IsSupportedWmsVersion(versionValue))
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", "Unsupported VERSION value. Supported values are 1.3.0 and 1.1.1.");
        }

        var crs = GetQueryValue(query, "CRS");
        var crsValue = string.IsNullOrWhiteSpace(crs) ? GetQueryValue(query, "SRS") : crs;
        if (!TryParseWmsCrs(crsValue, out var requestSrid, out var normalizedCrs))
        {
            return CreateWmsServiceException(context, "InvalidCRS", "Invalid or missing CRS/SRS parameter.");
        }

        if (!TryParseWmsBbox(bboxValue, normalizedCrs, versionValue, out var requestedExtent))
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", "Invalid BBOX parameter. Expected format: xmin,ymin,xmax,ymax.");
        }

        // Partial overlaps render at the full requested extent with the outside margin left blank.
        var bboxOutsideCrsBounds = !DoesExtentIntersectCrsBounds(requestedExtent, normalizedCrs);

        var (imageWidth, imageHeight, sizeError) = ReadWmsImageSize(context);
        if (sizeError is not null)
        {
            return sizeError;
        }

        if (!TryGetRequiredQueryValue(query, "FORMAT", out var formatValue))
        {
            return CreateWmsServiceException(context, "MissingParameterValue", "FORMAT parameter is required.");
        }

        if (!TryNormalizeWmsMapFormat(formatValue, out var imageFormat, out var contentType))
        {
            return CreateWmsServiceException(context, "InvalidFormat", "FORMAT must be image/png, image/png8, image/jpeg, or image/webp.");
        }

        var (requestedDpi, formatOptionsError) = ParseWmsFormatOptionsDpi(GetQueryValue(query, "FORMAT_OPTIONS"));
        if (formatOptionsError is not null)
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", formatOptionsError);
        }

        if (!IsSupportedWmsExceptionFormat(GetQueryValue(query, "EXCEPTIONS")))
        {
            return CreateWmsServiceException(context, "InvalidFormat", "Unsupported EXCEPTIONS format. Only XML exceptions are supported.");
        }

        var (transparent, backgroundColor, backgroundError) = ReadWmsBackground(context);
        if (backgroundError is not null)
        {
            return backgroundError;
        }

        if (!TryParseCsvTokens(layersParam, allowEmptyTokens: false, out var layerTokens))
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", "LAYERS must contain at least one layer name.");
        }

        var layerCountError = ValidateWmsLayerTokenCount(context, "LAYERS", layerTokens.Length, GetWmsMaxLayersPerRequest(context));
        if (layerCountError != null)
        {
            return layerCountError;
        }

        if (!TryResolveWmsRequestedLayers(accessibleLayers, layerTokens, out var renderLayers, out var unresolvedLayer))
        {
            var layerLabel = string.IsNullOrWhiteSpace(unresolvedLayer) ? "requested layer" : unresolvedLayer;
            return CreateWmsServiceException(context, "LayerNotDefined", $"Layer '{layerLabel}' is not defined.");
        }

        if (!ValidateWmsStyles(stylesParam, renderLayers.Length, out var styleError))
        {
            return CreateWmsServiceException(context, "StyleNotDefined", styleError);
        }

        var filterResult = TryParseWmsLayerFilters(context, query, renderLayers);
        if (filterResult.Error != null)
        {
            return filterResult.Error;
        }
        // STYLES and FILTER are positional against the requested LAYERS list, so they are
        // validated above before repeated storage layers collapse to their first occurrence.
        // Each surviving layer is queried and drawn once.
        (renderLayers, var layerFilters) = DeduplicateWmsLayers(renderLayers, filterResult.Filters);
        if (renderLayers.Length == 1)
        {
            SharedCacheResponse.UsePublication(context, service, renderLayers[0].Publication);
        }
        activity?.SetTag("wms.filter_applied", layerFilters is not null);

        var featureReader = context.RequestServices.GetRequiredService<IFeatureReader>();
        var temporalResult = await TryResolveWmsLayerTemporalFiltersAsync(
            context,
            query,
            renderLayers,
            featureReader,
            logger,
            cancellationToken).ConfigureAwait(false);
        if (temporalResult.Error != null)
        {
            return temporalResult.Error;
        }
        var layerTemporalFilters = temporalResult.Filters;
        AppendWmsWarnings(context, temporalResult.Warnings);
        activity?.SetTag("wms.time_applied", layerTemporalFilters is not null);

        var effectiveTransparent = transparent && !string.Equals(imageFormat, "jpg", StringComparison.OrdinalIgnoreCase);
        var rasterLayerCount = renderLayers.Count(static layer => OgcClassicRasterSupport.IsRasterResource(layer.Resource));
        var trace = new RasterRenderTrace(activity);
        var started = trace.Start();
        var (admission, admissionError) = await TryAdmitWmsAsync(
            context, (imageWidth, imageHeight, rasterLayerCount), cancellationToken).ConfigureAwait(false);
        trace.Record(RasterRenderTrace.Admission, started);
        if (admissionError is not null)
        {
            return admissionError;
        }

        using var renderScope = admission!;
        var limiter = context.RequestServices.GetRequiredService<RasterRenderCapacityLimiter>();
        PreparedRasterStyle? singleStyle = null;
        // Only overlap metadata I/O with other renders when the heavy-work gate bounds it.
        // The lookup releases its connection before we queue for canvas memory.
        if (renderScope.HasHeavyWorkLease && !bboxOutsideCrsBounds && renderLayers.Length == 1 &&
            rasterLayerCount == 0 && OgcClassicRasterSupport.ResourceHasGeometry(renderLayers[0].Resource) &&
            requestSrid == ResolveServiceSrid(service, renderLayers[0].Resource))
        {
            started = trace.Start();
            singleStyle = await PrepareRasterStyleAsync(
                GetStyleSources(context.RequestServices), GetRenderLayer(renderLayers[0], service), cancellationToken)
                .ConfigureAwait(false);
            trace.Record(RasterRenderTrace.Style, started);
        }

        started = trace.Start();
        var reserved = await renderScope.TryReserveRendererAsync(limiter, (imageWidth, imageHeight), cancellationToken)
            .ConfigureAwait(false);
        trace.Record(RasterRenderTrace.RendererWait, started);
        if (!reserved)
        {
            return CreateWmsServiceException(context, "NoApplicableCode",
                RasterRenderCapacityLimiter.CapacityExceededMessage, StatusCodes.Status503ServiceUnavailable);
        }

        var rasterBudget = rasterLayerCount > 0
            ? new OgcClassicRasterSupport.RasterMapRenderBudget { AdmissionLeaseHeld = true }
            : null;

        if (bboxOutsideCrsBounds)
        {
            return RenderOutsideWmsBounds(context, (imageWidth, imageHeight),
                (effectiveTransparent ? SKColors.Transparent : backgroundColor, imageFormat, contentType));
        }

        var singleTransparentPng = renderLayers.Length == 1 && effectiveTransparent
            && imageFormat == "png" && !requestedDpi.HasValue;
        if (singleTransparentPng && OgcClassicRasterSupport.IsRasterResource(renderLayers[0].Resource))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = BuildRasterMapRenderInput(renderLayers[0], requestedExtent, (requestSrid, imageWidth, imageHeight), rasterBudget);
            return await RenderSingleWmsRasterAsync(context, input, (contentType, stopwatch, activity, cancellationToken))
                .ConfigureAwait(false);
        }

        using var surface = CreateRenderSurface(imageWidth, imageHeight);
        if (surface is null)
        {
            return CreateWmsServiceException(context, "NoApplicableCode", "Failed to allocate render surface.", StatusCodes.Status500InternalServerError);
        }

        RasterStyleSources? styleSources = null;
        var maxFeatures = service.Settings?.MaxFeaturesPerLayer ?? MaxFeaturesPerLayer;
        var totalFeatureCount = 0;
        var pngFilter = SKPngEncoderFilterFlags.Sub;

        var canvas = surface.Canvas;
        canvas.Clear(effectiveTransparent ? SKColors.Transparent : backgroundColor);

        var (transformFn, zoomImageWidth, zoomImageHeight, canvasScale) = PrepareDpiCanvas(
            canvas, (requestedExtent, imageWidth, imageHeight), requestedDpi);

        // BBOX + WIDTH/HEIGHT + CRS (and optional FORMAT_OPTIONS=dpi:) fix the scale the map is
        // drawn at, which is what a style's minzoom/maxzoom is authored against.
        var renderZoom = await DeriveRenderZoomAsync(
            context,
            requestedExtent,
            requestSrid,
            zoomImageWidth,
            zoomImageHeight,
            cancellationToken).ConfigureAwait(false);
        activity?.SetTag("wms.render_zoom", renderZoom.Level);

        for (var i = 0; i < renderLayers.Length; i++)
        {
            var layer = renderLayers[i];
            cancellationToken.ThrowIfCancellationRequested();

            if (OgcClassicRasterSupport.IsRasterResource(layer.Resource))
            {
                var (drawn, rasterError) = await DrawWmsRasterLayerAsync(
                    context,
                    (canvas, BuildRasterMapRenderInput(layer, requestedExtent, (requestSrid, imageWidth, imageHeight), rasterBudget), requestedDpi.HasValue),
                    cancellationToken).ConfigureAwait(false);
                if (rasterError is not null)
                {
                    return rasterError;
                }

                totalFeatureCount += drawn;
                continue;
            }

            if (!OgcClassicRasterSupport.ResourceHasGeometry(layer.Resource))
            {
                continue;
            }

            // Per-layer source SRID — see ResolveServiceSrid for the resolution order.
            // The feature store stores geometries in this CRS, so the request bbox is
            // reprojected into it before the SpatialFilter is issued.
            var serviceSrid = ResolveServiceSrid(service, layer.Resource);
            var queryExtent = requestedExtent;
            if (requestSrid != serviceSrid)
            {
                var extentTransformResult = await TryTransformExtentAsync(
                    context,
                    requestedExtent,
                    requestSrid,
                    serviceSrid,
                    cancellationToken);
                if (!extentTransformResult.IsSuccess)
                {
                    return CreateWmsServiceException(context, "InvalidCRS", extentTransformResult.Error ?? "Invalid spatial reference.");
                }

                queryExtent = extentTransformResult.Extent;
            }

            var spatialFilter = CreateBboxSpatialFilter(queryExtent, serviceSrid);
            var geometryType = layer.Resource.ReadGeometryType();

            if (singleStyle is not { } layerStyle)
            {
                var boundLayer = GetRenderLayer(layer, service);
                started = trace.Start();
                layerStyle = await PrepareRasterStyleAsync(
                    styleSources ??= GetStyleSources(context.RequestServices), boundLayer, cancellationToken).ConfigureAwait(false);
                trace.Record(RasterRenderTrace.Style, started);
            }

            var (stylePlan, prepared) = layerStyle;
            if (!StyleTranslator.IsAnyLayerInZoomRange(stylePlan.StyleLayers, renderZoom))
            {
                continue;
            }

            var stableOrderField = layer.Resource.FindPrimaryIdField();
            var featureQuery = CreateRasterFeatureQuery(
                stylePlan,
                spatialFilter,
                serviceSrid,
                requestSrid,
                maxFeatures,
                layerFilters?[i],
                layerTemporalFilters?[i],
                stableOrderField?.Name,
                stableOrderField?.Type);

            using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
            started = trace.Start();
            var layerReader = prepared is null
                ? await ResolveLayerReaderAsync(context, layer, featureReader, cancellationToken).ConfigureAwait(false)
                : await ResolvePreparedLayerReaderAsync(prepared, featureReader, cancellationToken).ConfigureAwait(false);
            trace.Record(RasterRenderTrace.Metadata, started);
            totalFeatureCount += await DrawAllLayerFeaturesAsync(
                new RasterLayerDraw
                {
                    Canvas = canvas,
                    Reader = layerReader,
                    Trace = trace,
                    RenderLease = renderScope.RenderLease,
                    LayerId = layer.StorageLayerId,
                    GeometryType = geometryType,
                    StylePlan = stylePlan,
                    Query = featureQuery,
                    Extent = requestedExtent,
                    ImageWidth = imageWidth,
                    ImageHeight = imageHeight,
                    Transform = transformFn,
                    Zoom = renderZoom,
                    CanvasDpiScale = canvasScale
                },
                cancellationToken).ConfigureAwait(false);

            if (singleTransparentPng && totalFeatureCount > 0 && geometryType == MetadataV2GeometryType.Point
                && stylePlan.SimpleCircleStyle is { StrokeWidth: 0, FillColor.Alpha: byte.MaxValue })
            {
                // Repeated circles on transparency compress better without horizontal prediction.
                pngFilter = SKPngEncoderFilterFlags.None;
            }
        }

        started = trace.Start();
        var imageBytes = SkiaMapRenderer.EncodeInteractiveSurface(surface, imageFormat, pngFilter);
        trace.Record(RasterRenderTrace.Encode, started);

        stopwatch.Stop();
        HonuaTelemetry.SetSuccess(activity, totalFeatureCount);
        HonuaTelemetry.CategorizeLatency(activity, stopwatch.Elapsed.TotalMilliseconds);

        return Results.Bytes(imageBytes, contentType);
    }

    private static IResult RenderOutsideWmsBounds(
        HttpContext context,
        (int Width, int Height) size,
        (SKColor Background, string Format, string ContentType) image)
    {
        using var outsideSurface = CreateRenderSurface(size.Width, size.Height);
        if (outsideSurface is null)
        {
            return CreateWmsServiceException(context, "NoApplicableCode", "Failed to allocate render surface.", StatusCodes.Status500InternalServerError);
        }

        outsideSurface.Canvas.Clear(image.Background);
        var outsideBytes = SkiaMapRenderer.EncodeInteractiveSurface(outsideSurface, image.Format);
        return Results.Bytes(outsideBytes, image.ContentType);
    }

    private static async Task<IResult> RenderSingleWmsRasterAsync(
        HttpContext context,
        OgcClassicRasterSupport.RasterMapRenderInput input,
        (string ContentType, Stopwatch Stopwatch, Activity? Activity, CancellationToken CancellationToken) request)
    {
        var (contentType, stopwatch, activity, cancellationToken) = request;
        var result = await OgcClassicRasterSupport.TryRenderRasterMapLayerAsync(
            context, input, cancellationToken).ConfigureAwait(false);
        if (result.ErrorResult is not null)
        {
            return result.ErrorResult;
        }

        var png = RenderSingleRasterPng(result.ImageBytes, input.Width, input.Height);
        if (png is null)
        {
            return CreateWmsServiceException(context, "NoApplicableCode", "Failed to allocate render surface.", StatusCodes.Status500InternalServerError);
        }

        stopwatch.Stop();
        HonuaTelemetry.SetSuccess(activity, result.ImageBytes is { Length: > 0 } ? 1 : 0);
        HonuaTelemetry.CategorizeLatency(activity, stopwatch.Elapsed.TotalMilliseconds);
        return Results.Bytes(png, contentType);
    }

    private static (int Width, int Height, IResult? Error) ReadWmsImageSize(HttpContext context)
    {
        var (width, widthError) = ReadDimension("WIDTH");
        if (widthError is not null)
        {
            return (0, 0, widthError);
        }

        var (height, heightError) = ReadDimension("HEIGHT");
        return (width, height, heightError);

        (int Dimension, IResult? Error) ReadDimension(string name)
        {
            if (!TryGetRequiredQueryValue(context.Request.Query, name, out var value))
            {
                return (0, CreateWmsServiceException(context, "MissingParameterValue", $"{name} parameter is required."));
            }

            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dimension) ||
                dimension <= 0 || dimension > WmsMaxImageDimension)
            {
                return (0, CreateWmsServiceException(context, "InvalidParameterValue", $"{name} must be an integer between 1 and {WmsMaxImageDimension.ToString(CultureInfo.InvariantCulture)}."));
            }

            return (dimension, null);
        }
    }

    private static (bool Transparent, SKColor BackgroundColor, IResult? Error) ReadWmsBackground(HttpContext context)
    {
        var query = context.Request.Query;
        if (!TryParseWmsTransparent(GetQueryValue(query, "TRANSPARENT"), out var transparent))
        {
            return (false, default, CreateWmsServiceException(context, "InvalidParameterValue", "TRANSPARENT must be TRUE or FALSE."));
        }

        var backgroundColor = SKColors.White;
        var backgroundValue = GetQueryValue(query, "BGCOLOR");
        if (!string.IsNullOrWhiteSpace(backgroundValue) &&
            !TryParseWmsBackgroundColor(backgroundValue, out backgroundColor))
        {
            return (false, default, CreateWmsServiceException(context, "InvalidParameterValue", "BGCOLOR must be formatted as 0xRRGGBB or #RRGGBB."));
        }

        return (transparent, backgroundColor, null);
    }

    private static OgcClassicRasterSupport.RasterMapRenderInput BuildRasterMapRenderInput(
        WmsLayer layer,
        SkiaMapRenderer.RenderExtent extent,
        (int RequestSrid, int Width, int Height) viewport,
        OgcClassicRasterSupport.RasterMapRenderBudget? budget)
        => new()
        {
            StorageLayerId = layer.StorageLayerId,
            PublicationId = layer.Publication.Metadata.Id,
            Snapshot = layer.Snapshot,
            Extent = extent,
            RequestSrid = viewport.RequestSrid,
            Width = viewport.Width,
            Height = viewport.Height,
            Budget = budget
        };

    private static Task<(int Drawn, IResult? Error)> DrawWmsRasterLayerAsync(
        HttpContext context,
        (SKCanvas Canvas, OgcClassicRasterSupport.RasterMapRenderInput Input, bool Unscaled) target,
        CancellationToken cancellationToken)
        => target.Unscaled
            ? DrawWmsRasterLayerUnscaledAsync(context, (target.Canvas, target.Input), cancellationToken)
            : TryDrawWmsRasterLayerAsync(context, (target.Canvas, target.Input), cancellationToken);

    private static async Task<(int Drawn, IResult? Error)> TryDrawWmsRasterLayerAsync(
        HttpContext context,
        (SKCanvas Canvas, OgcClassicRasterSupport.RasterMapRenderInput Input) target,
        CancellationToken cancellationToken)
    {
        var result = await OgcClassicRasterSupport.TryRenderRasterMapLayerAsync(
            context, target.Input, cancellationToken).ConfigureAwait(false);
        if (result.ErrorResult is not null)
        {
            return (0, result.ErrorResult);
        }

        if (result.ImageBytes is not { Length: > 0 })
        {
            return (0, null);
        }

        OgcClassicRasterSupport.DrawEncodedRaster(
            target.Canvas, result.ImageBytes, new SKRect(0, 0, target.Input.Width, target.Input.Height));
        return (1, null);
    }

    private static async Task<(RasterAdmissionLeaseScope? Lease, IResult? Error)> TryAdmitWmsAsync(
        HttpContext context,
        (int Width, int Height, int RasterLayerCount) dimensions,
        CancellationToken cancellationToken)
    {
        RasterAdmissionDecision? admissionLease = null;
        if (dimensions.RasterLayerCount > 0)
        {
            var preEstimate = RasterWorkEstimators.ForGridRender(new GridRenderWorkInput
            {
                Surface = RasterSurface.Wms,
                Operation = "get-map",
                Width = Math.Max(1, dimensions.Width),
                Height = Math.Max(1, dimensions.Height),
                Sources = dimensions.RasterLayerCount,
                IncludesDatabaseRead = true
            });
            var (admitted, admissionError) = RasterAdmissionHttpResults.TryAdmit(context, preEstimate);
            if (admissionError is not null)
            {
                return (null, admissionError);
            }

            admissionLease = admitted;
        }

        var (heavyLease, heavyError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireWithPriorLeaseAsync(context, GetMapAdmission, (admissionLease, cancellationToken))
            .ConfigureAwait(false);
        if (heavyError is not null)
        {
            return (null, heavyError);
        }

        return (new RasterAdmissionLeaseScope(admissionLease, null, heavyLease), null);
    }

    private static RasterStyleSources GetStyleSources(IServiceProvider services)
        => new RasterStyleSources(
            services.GetRequiredService<ILayerStyleCatalog>(),
            services.GetService<IGeoServicesStyleConverter>(),
            services.GetService<IMetadataV2GraphProvider>() is null
                ? null
                : services.GetService<FeatureProviderQueryRouter>());

    private static MetadataV2ServiceLayerTriple GetRenderLayer(WmsLayer layer, MetadataV2Service fallback)
    {
        // Only prepare a reader when the same service used by ResolveLayerReaderAsync is available.
        layer.Snapshot.Index.ServicesById.TryGetValue(layer.Publication.ServiceId, out var service);
        return new MetadataV2ServiceLayerTriple(service ?? fallback, layer.Publication, layer.Resource)
        {
            StorageLayerId = layer.StorageLayerId,
            Snapshot = service is null ? null : layer.Snapshot
        };
    }

    private static async Task<IFeatureReader> ResolvePreparedLayerReaderAsync(
        FeatureProviderQueryRouter.StyledQuery prepared, IFeatureReader fallback, CancellationToken cancellationToken)
    {
        var binding = await prepared.ResolveBindingAsync(cancellationToken).ConfigureAwait(false);
        var read = StorageBoundFeatureReader.Create(binding);
        return read.UseInjectedReader ? fallback : read.Reader;
    }
}
