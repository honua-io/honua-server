// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.MapServer.Models;
using Honua.Infrastructure.Rendering;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Primitives;
using SkiaSharp;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    private const int MaxImageDimension = 4096;
    private const int DefaultImageWidth = 400;
    private const int DefaultImageHeight = 400;
    private const int DefaultDpi = 96;
    private const string InvalidExportRequestMessage = "Invalid export request parameters.";
    private const string InvalidLayerTimeOptionsJsonMessage = "layerTimeOptions contains invalid JSON.";
    private const string InvalidDynamicLayersJsonMessage = "dynamicLayers contains invalid JSON.";
    private const string InvalidTimeParameterMessage = "Invalid time parameter.";
    private const string InvalidSpatialReferenceMessage = "Invalid spatial reference.";

    private static async Task<IResult> HandleExport(HttpContext context)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("Honua.Server.MapServerEndpoints");
        var responseFormat = context.Request.Query["f"].FirstOrDefault() ?? "image";

        try
        {
            var validation = await ValidateMapServerServiceAsync(context, serviceId, cancellationToken).ConfigureAwait(false);
            if (!validation.IsValid)
            {
                return validation.ErrorResult!;
            }

            var (values, readError) = await TryReadMapServerRequestValuesAsync(context);
            if (values == null)
            {
                if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
                {
                    return GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return CreateExportBadRequest(context, responseFormat, readError ?? "Invalid request body.");
            }

            responseFormat = GetValue(values, "f") ?? "image";
            if (!IsSupportedExportResponseFormat(responseFormat))
            {
                return CreateExportBadRequest(context, responseFormat,
                    $"Output format '{responseFormat}' is not supported.");
            }

            var bboxValue = GetValue(values, "bbox");

            // GET reads only the query string. Revalidate after waiting for a request body on POST.
            var (selection, publicationSelectionError) = HttpMethods.IsGet(context.Request.Method)
                ? (SelectMapServerPublications(context, validation.Service!, validation.Snapshot ??
                    await GetMapServerSnapshotAsync(context, cancellationToken).ConfigureAwait(false)), null)
                : await ResolveMapServerPublicationSelectionAsync(context, serviceId, cancellationToken).ConfigureAwait(false);
            if (publicationSelectionError is not null)
            {
                return publicationSelectionError;
            }
            var (service, snapshot, publishedLayers) = selection!;

            var maxDimensionW = service.Settings?.MaxImageWidth ?? MaxImageDimension;
            var maxDimensionH = service.Settings?.MaxImageHeight ?? MaxImageDimension;
            var defaultWidth = DefaultImageWidth;
            var defaultHeight = DefaultImageHeight;
            var defaultDpi = service.Settings?.DefaultDpi ?? DefaultDpi;
            var defaultFormat = service.Settings?.DefaultFormat ?? "png";
            var defaultTransparent = false;
            var maxFeatures = service.Settings?.MaxFeaturesPerLayer ?? MaxFeaturesPerLayer;

            if (!TryParseSize(GetValue(values, "size"), defaultWidth, defaultHeight, out var imageWidth, out var imageHeight, out var sizeError))
            {
                return CreateExportBadRequest(context, responseFormat, sizeError ?? "Invalid size parameter.");
            }

            if (!TryParseDpi(GetValue(values, "dpi"), defaultDpi, out var dpi, out var dpiError))
            {
                return CreateExportBadRequest(context, responseFormat, dpiError ?? "Invalid dpi parameter.");
            }

            if (!TryParseTransparent(GetValue(values, "transparent"), defaultTransparent, out var transparent, out var transparentError))
            {
                return CreateExportBadRequest(context, responseFormat, transparentError ?? "Invalid transparent parameter.");
            }

            var formatRaw = GetValue(values, "format");
            if (string.IsNullOrWhiteSpace(formatRaw))
            {
                formatRaw = defaultFormat;
            }

            if (!TryNormalizeImageFormat(formatRaw, out var imageFormat, out var formatError))
            {
                return CreateExportBadRequest(context, responseFormat, formatError ?? "Invalid format parameter.");
            }

            var bboxSrRaw = GetValue(values, "bboxSR");
            var imageSrRaw = GetValue(values, "imageSR");
            var bboxSrid = TryParseSrid(bboxSrRaw);
            if (!string.IsNullOrWhiteSpace(bboxSrRaw) && !bboxSrid.HasValue)
            {
                return CreateExportBadRequest(context, responseFormat, "Invalid bboxSR parameter.");
            }

            var imageSrid = TryParseSrid(imageSrRaw);
            if (!string.IsNullOrWhiteSpace(imageSrRaw) && !imageSrid.HasValue)
            {
                return CreateExportBadRequest(context, responseFormat, "Invalid imageSR parameter.");
            }

            var serviceSrid = ResolveExportServiceSrid(service, publishedLayers);
            // The service resource advertises the Web Mercator tile cache.
            // Clients that omit bboxSR/imageSR therefore send coordinates in that
            // CRS. serviceSrid stays the native CRS used to read features.
            bboxSrid ??= CachedMapSpatialReferenceId;
            imageSrid ??= CachedMapSpatialReferenceId;
            var bboxCrsDefinition = SpatialReferenceHelpers.TryParseCrsDefinition(
                bboxSrRaw ?? bboxSrid.Value.ToString(CultureInfo.InvariantCulture),
                out var resolvedBboxDefinition)
                ? resolvedBboxDefinition
                : new CrsDefinition(
                    string.Empty,
                    bboxSrid.Value,
                    AxisOrder.EastNorth,
                    SpatialReference.Create(bboxSrid.Value).IsGeographic);

            if (!TryNormalizeMapEnvelope(bboxValue, "bbox", out var normalizedBbox, out var bboxError))
            {
                return CreateExportBadRequest(context, responseFormat, bboxError!);
            }

            // GeoServices bbox is always xmin,ymin,xmax,ymax in CRS x/y (EastNorth) order
            // regardless of the bboxSR datum. GSR never sends lat/lon-first bbox strings;
            // passing the geographic CRS axis order (NorthEast) silently transposes extents
            // where |lon|<=90 (Europe, Africa, India, etc.).
            if (!TryParseBbox(normalizedBbox, AxisOrder.EastNorth, bboxCrsDefinition.IsGeographic, out var extent))
            {
                return CreateExportBadRequest(context, responseFormat,
                    "Invalid or missing bbox parameter. Expected an Esri JSON envelope or xmin,ymin,xmax,ymax.");
            }

            var transformResult = await TryTransformExtentAsync(
                context,
                extent,
                bboxSrid.Value,
                imageSrid.Value,
                cancellationToken);
            if (!transformResult.IsSuccess)
            {
                return CreateExportBadRequest(
                    context, responseFormat,
                    transformResult.Error ?? "Invalid spatial reference.");
            }
            var renderExtent = transformResult.Extent;

            if (imageWidth > maxDimensionW || imageHeight > maxDimensionH)
            {
                return CreateExportBadRequest(
                    context,
                    responseFormat,
                    $"Requested image size exceeds the service maximum of {maxDimensionW}x{maxDimensionH} pixels.");
            }

            var backgroundColorValue = GetValue(values, "backgroundColor");
            SKColor? backgroundColor = null;
            if (!string.IsNullOrWhiteSpace(backgroundColorValue))
            {
                if (!TryParseRgbList(backgroundColorValue, out var parsedColor))
                {
                    return CreateExportBadRequest(context, responseFormat,
                        "Invalid backgroundColor parameter. Expected format: r,g,b or r,g,b,a");
                }

                backgroundColor = parsedColor;
            }

            var (layerOptions, layerOptionsError) = ParseExportLayerOptions(context, selection!, values);
            if (layerOptionsError is not null)
            {
                return CreateExportBadRequest(context, responseFormat, layerOptionsError);
            }

            var timeValue = GetValue(values, "time");
            var timeRelationValue = GeoServicesLayerTimeResolver.NormalizeTimeRelation(GetValue(values, "timeRelation"));
            var layersValue = NormalizeEmptyLayerSelection(GetValue(values, "layers"));
            if (HasEmptyLayerToken(layersValue))
            {
                return CreateExportBadRequest(context, responseFormat, "layers parameter contains an empty layer id.");
            }

            if (HasNonIntegerExportLayerToken(layersValue))
            {
                return CreateExportBadRequest(context, responseFormat, "layers parameter must contain integer layer ids.");
            }

            MapServerLog.ExportRequested(logger, serviceId, imageWidth, imageHeight);
            var stopwatch = Stopwatch.StartNew();
            using var activity = HonuaTelemetry.ActivitySource.StartActivity(
                HonuaTelemetry.Activities.MapServerExport, ActivityKind.Internal);
            activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.MapServer);
            activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
            activity?.SetTag(HonuaTelemetry.Tags.Operation, "export");
            activity?.SetTag("honua.mapserver.width", imageWidth);
            activity?.SetTag("honua.mapserver.height", imageHeight);
            activity?.SetTag("honua.mapserver.format", imageFormat);

            var trace = new RasterRenderTrace(activity);
            var started = trace.Start();
            var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
                context,
                publishedLayers.Select(static layer => layer.Resource),
                service,
                AuthorizationOperation.Query,
                cancellationToken).ConfigureAwait(false);
            trace.Record(RasterRenderTrace.Metadata, started);
            var accessError = access.RequireAny(publishedLayers.Select(static layer => layer.Resource));
            if (accessError != null)
            {
                return accessError;
            }

            var parameters = new ExportParameters
            {
                Bbox = bboxValue,
                Size = GetValue(values, "size"),
                Dpi = dpi,
                Format = imageFormat,
                Transparent = transparent,
                Layers = layersValue,
                BboxSr = bboxSrRaw,
                ImageSr = imageSrRaw,
                F = responseFormat,
                BackgroundColor = backgroundColorValue
            };

            var (renderLease, renderError) = await HeavyWorkAdmissionHttpResults
                .TryAcquireCombinedRenderLeaseAsync(
                    context,
                    ("mapserver.export", imageWidth, imageHeight),
                    (null, cancellationToken))
                .ConfigureAwait(false);
            if (renderError is not null)
            {
                return renderError;
            }

            await using var renderScope = renderLease;

            var (renderLayers, renderLayersError) = ResolveRenderLayers(
                publishedLayers,
                access,
                parameters.Layers,
                layerOptions.DynamicLayers,
                context,
                responseFormat);
            if (renderLayersError is not null)
            {
                return renderLayersError;
            }

            if (renderLayers.Length == 0)
            {
                var emptyImage = RenderEmptyExport(
                    renderExtent, new SKSizeI(imageWidth, imageHeight), (parameters.Transparent, backgroundColor));

                stopwatch.Stop();
                MapServerLog.ExportCompleted(logger, serviceId, 0, stopwatch.Elapsed.TotalMilliseconds);
                HonuaTelemetry.SetSuccess(activity, 0);
                HonuaTelemetry.CategorizeLatency(activity, stopwatch.Elapsed.TotalMilliseconds);
                activity?.SetTag("honua.mapserver.layer_count", 0);

                return await ReturnImageResultAsync(
                    emptyImage,
                    parameters,
                    imageWidth,
                    imageHeight,
                    dpi,
                    renderExtent,
                    imageSrid.Value,
                    context,
                    cancellationToken);
            }

            var linearUnitFactor = await CoordinateTransformer.TryResolveLinearUnitFactorAsync(
                context.RequestServices.GetService<ICrsRegistry>(),
                bboxSrid.Value,
                cancellationToken).ConfigureAwait(false);
            var scaleDenominator = CoordinateTransformer.CalculateScaleDenominator(
                extent, imageWidth, dpi, bboxSrid.Value, linearUnitFactor);

            // GSR layer min/max scale gating (IsLayerVisibleAtScale) and MapLibre minzoom/maxzoom
            // gating are independent: the former is layer metadata, the latter belongs to the bound
            // style document. Both apply to an export.
            var renderZoom = await DeriveRenderZoomAsync(
                context,
                renderExtent,
                imageSrid.Value,
                imageWidth,
                imageHeight,
                cancellationToken).ConfigureAwait(false);

            var styleCatalog = context.RequestServices.GetRequiredService<ILayerStyleCatalog>();
            var geoServicesStyleConverter = context.RequestServices.GetRequiredService<IGeoServicesStyleConverter>();
            var filterExpressionService = context.RequestServices.GetRequiredService<IFilterExpressionService>();

            var totalFeatureCount = 0;
            var spatialFilter = CreateBboxSpatialFilter(extent, bboxSrid.Value);

            using var surface = SKSurface.Create(new SKImageInfo(imageWidth, imageHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surface is null)
            {
                return StandardErrorHelpers.CreateInternalServerError(context, "Failed to allocate render surface.");
            }

            var canvas = surface.Canvas;

            canvas.Clear(parameters.Transparent ? SKColors.Transparent : backgroundColor ?? SKColors.White);

            var transform = SkiaMapRenderer.BuildTransform(renderExtent, imageWidth, imageHeight);

            foreach (var renderLayer in MapServerPaintOrder.BottomFirst(renderLayers))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var layer = renderLayer.Layer;
                var resource = layer.Resource;
                if (!IsLayerVisibleAtScale(layer, scaleDenominator))
                {
                    continue;
                }

                if (!HasMapServerGeometry(resource))
                {
                    continue;
                }

                started = trace.Start();
                var filterResult = await ResolveCallerLayerFilterAsync(
                    new CallerLayerFilterRequest
                    {
                        Context = context,
                        FilterExpressionService = filterExpressionService,
                        Resource = resource,
                        LayerDefs = layerOptions.Definitions,
                        LayerId = renderLayer.Id,
                        PublicLayerId = layer.PublicLayerId,
                        DefinitionExpression = renderLayer.DefinitionExpression,
                        TimeValue = timeValue,
                        TimeRelationValue = timeRelationValue,
                        LayerTimeOptions = layerOptions.TimeOptions
                    },
                    cancellationToken).ConfigureAwait(false);
                trace.Record(RasterRenderTrace.Metadata, started);
                if (filterResult.Error is { } layerFilterError)
                {
                    return CreateExportBadRequest(context, responseFormat, layerFilterError);
                }

                var sqlFilter = filterResult.SqlFilter;

                var boundLayer = layer.ToServiceLayer(service, snapshot);
                FeatureProviderQueryRouter.StyledQuery? prepared = null;
                RasterStylePlan stylePlan;
                if (renderLayer.DrawingInfoJson is { } dynamicDrawingInfoJson)
                {
                    var withheldFields = await GeoServicesWithheldFields.WithheldFieldNamesAsync(
                        context, resource, cancellationToken).ConfigureAwait(false);
                    if (!TryConvertDynamicLayerDrawingInfo(
                            renderLayer.Id,
                            dynamicDrawingInfoJson,
                            layer.StorageLayerId,
                            layer.Name,
                            resource.ReadGeometryType(),
                            geoServicesStyleConverter,
                            out var dynamicMapLibreStyleJson,
                            out var dynamicStyleError,
                            withheldFields))
                    {
                        return CreateExportBadRequest(context, responseFormat,
                            dynamicStyleError ?? "Invalid dynamicLayers drawingInfo renderer.");
                    }

                    stylePlan = BuildRasterStylePlanFromJson(dynamicMapLibreStyleJson);
                    if (withheldFields.Count > 0 && stylePlan.ReferencedFields.Any(withheldFields.Contains))
                    {
                        return CreateExportBadRequest(context, responseFormat,
                            $"dynamicLayers entry '{renderLayer.Id}' drawingInfo renderer references an unavailable field.");
                    }
                }
                else
                {
                    var sources = new RasterStyleSources(styleCatalog, geoServicesStyleConverter,
                        context.RequestServices.GetService<FeatureProviderQueryRouter>());
                    started = trace.Start();
                    (stylePlan, prepared) = await PrepareRasterStyleAsync(sources, boundLayer, cancellationToken)
                        .ConfigureAwait(false);
                    trace.Record(RasterRenderTrace.Style, started);
                }
                var stableOrderField = resource.FindPrimaryIdField();
                var featureQuery = CreateRasterFeatureQuery(
                    stylePlan,
                    spatialFilter,
                    serviceSrid,
                    imageSrid,
                    maxFeatures,
                    sqlFilter,
                    stableOrderField: stableOrderField?.Name ?? GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource),
                    stableOrderFieldType: stableOrderField?.Type);
                started = trace.Start();
                var layerReader = prepared is null
                    ? await LayerFeatureReaders.ResolveAsync(context.RequestServices, boundLayer, cancellationToken).ConfigureAwait(false)
                    : await prepared.ResolveReaderAsync(cancellationToken).ConfigureAwait(false);
                trace.Record(RasterRenderTrace.Metadata, started);
                totalFeatureCount += await DrawAllLayerFeaturesAsync(
                    new RasterLayerDraw
                    {
                        Canvas = canvas,
                        Reader = layerReader,
                        Trace = trace,
                        RenderLease = renderScope?.RenderLease,
                        LayerId = layer.StorageLayerId,
                        GeometryType = resource.ReadGeometryType(),
                        StylePlan = stylePlan,
                        Query = featureQuery,
                        Extent = renderExtent,
                        ImageWidth = imageWidth,
                        ImageHeight = imageHeight,
                        Transform = transform,
                        Zoom = renderZoom
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            stopwatch.Stop();
            MapServerLog.ExportCompleted(logger, serviceId, totalFeatureCount, stopwatch.Elapsed.TotalMilliseconds);
            HonuaTelemetry.SetSuccess(activity, totalFeatureCount);
            HonuaTelemetry.CategorizeLatency(activity, stopwatch.Elapsed.TotalMilliseconds);
            activity?.SetTag("honua.mapserver.layer_count", renderLayers.Length);

            // Keep full compression for dense exports, including large images sent as base64.
            started = trace.Start();
            var imageBytes = parameters.Transparent
                ? SkiaMapRenderer.EncodeInteractiveSurface(surface, parameters.Format, pngFilter: null)
                : SkiaMapRenderer.EncodeSurface(surface, parameters.Format);
            trace.Record(RasterRenderTrace.Encode, started);
            return await ReturnImageResultAsync(
                imageBytes,
                parameters,
                imageWidth,
                imageHeight,
                dpi,
                renderExtent,
                imageSrid.Value,
                context,
                cancellationToken);
        }
        catch (ResourceAccessDeniedException)
        {
            return StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
        }
        catch (ArgumentException ex)
        {
            MapServerLog.ExportFailed(logger, serviceId, ex.Message, ex);
            return CreateExportBadRequest(context, responseFormat, InvalidExportRequestMessage);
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
            MapServerLog.ExportFailed(logger, serviceId, ex.Message, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "MapServer export failed.");
        }
    }

    private static byte[] RenderEmptyExport(
        SkiaMapRenderer.RenderExtent extent,
        SKSizeI size,
        (bool Transparent, SKColor? Color) background)
    {
        using var renderer = new SkiaMapRenderer();
        return renderer.RenderMap(
            [],
            [],
            extent,
            size.Width,
            size.Height,
            background.Transparent,
            background.Color,
            MetadataV2GeometryType.None,
            RenderZoom.NotDerivable("the export has no render layers"));
    }

    private static async Task<IResult> ReturnImageResultAsync(
        byte[] imageBytes,
        ExportParameters parameters,
        int imageWidth,
        int imageHeight,
        int dpi,
        SkiaMapRenderer.RenderExtent extent,
        int imageSrid,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var isJsonResponse = string.Equals(parameters.F, "json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parameters.F, "pjson", StringComparison.OrdinalIgnoreCase);
        if (isJsonResponse)
        {
            var imageContentType = SkiaMapRenderer.GetContentType(parameters.Format);
            var temporaryFileService = context.RequestServices.GetRequiredService<ITemporaryFileService>();
            string imageUrl;
            try
            {
                imageUrl = await temporaryFileService.StoreTemporaryFileAsync(
                    imageBytes,
                    imageContentType,
                    TimeSpan.FromHours(1),
                    principal: context.User,
                    cancellationToken: cancellationToken);
            }
            catch (TemporaryStorageLimitExceededException ex)
            {
                return StandardErrorHelpers.CreateServiceUnavailable(
                    context,
                    "Temporary export storage is currently at capacity. Please retry shortly.",
                    ex.RetryAfterSeconds);
            }

            var reportedUnitFactor = await CoordinateTransformer.TryResolveLinearUnitFactorAsync(
                context.RequestServices.GetService<ICrsRegistry>(),
                imageSrid,
                cancellationToken).ConfigureAwait(false);
            var scale = CoordinateTransformer.CalculateScaleDenominator(
                extent, imageWidth, dpi, imageSrid, reportedUnitFactor);

            var response = new ExportImageResponse
            {
                Href = BaseUrlResolver.ToAbsoluteUrl(context, imageUrl),
                Width = imageWidth,
                Height = imageHeight,
                Extent = new GeoServicesExtent
                {
                    Xmin = extent.MinX,
                    Ymin = extent.MinY,
                    Xmax = extent.MaxX,
                    Ymax = extent.MaxY,
                    SpatialReference = new SpatialReferenceJson
                    {
                        Wkid = imageSrid
                    }
                },
                Scale = scale
            };

            return Results.Json(response, MapServerJsonContext.Default.ExportImageResponse, contentType: "application/json");
        }

        var responseContentType = SkiaMapRenderer.GetContentType(parameters.Format);
        return Results.Bytes(imageBytes, responseContentType);
    }

    private static bool TryParseBbox(
        string? bbox,
        AxisOrder axisOrder,
        bool isGeographic,
        out SkiaMapRenderer.RenderExtent extent)
    {
        extent = default;
        if (bbox is null)
        {
            return false;
        }

        if (!TryParseBoundingBoxWithMapServerAxisFallback(
                axisOrder == AxisOrder.EastNorth ? OrderPositionalBboxY(bbox) : bbox,
                axisOrder,
                isGeographic,
                out var minX,
                out var minY,
                out var maxX,
                out var maxY))
        {
            return false;
        }

        if (minY >= maxY)
            return false;

        if (minX >= maxX && !CoordinateTransformer.IsWrappedGeographicExtent(new SkiaMapRenderer.RenderExtent(minX, minY, maxX, maxY)))
            return false;

        extent = new SkiaMapRenderer.RenderExtent(minX, minY, maxX, maxY);
        return true;
    }

    // The positional xmin,ymin,xmax,ymax form may list the y values max-first (a GSR dynamic
    // map layer does); it names the same envelope, so order y before any parse or axis fallback.
    private static string OrderPositionalBboxY(string bbox)
    {
        var parts = bbox.Split(',');
        if (parts.Length != 4
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var first)
            || !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var second)
            || !(first > second))
        {
            return bbox;
        }

        return string.Join(',', parts[0], parts[3], parts[2], parts[1]);
    }

    private static bool TryParseBoundingBoxWithMapServerAxisFallback(
        string bbox,
        AxisOrder axisOrder,
        bool isGeographic,
        out double minX,
        out double minY,
        out double maxX,
        out double maxY)
    {
        if (TryParseMapServerBoundingBox(bbox, axisOrder, isGeographic, out minX, out minY, out maxX, out maxY))
        {
            return true;
        }

        if (!isGeographic)
        {
            return false;
        }

        // Strict geographic parsing still accepts an in-range NorthEast envelope
        // whose EastNorth reading is out of range. That fallback has to win before
        // the relaxed parse, which would otherwise keep the wrong axis order.
        var fallbackAxisOrder = axisOrder == AxisOrder.NorthEast
            ? AxisOrder.EastNorth
            : AxisOrder.NorthEast;
        if (TryParseMapServerBoundingBox(bbox, fallbackAxisOrder, isGeographic: true, out minX, out minY, out maxX, out maxY))
        {
            return true;
        }

        // A geographic view padded past ±180/±90 is still a finite, ordered
        // envelope. RasterParsingHelpers rejects that range before MapServer can
        // see the ordinates, so retry without the geographic range gate.
        if (TryParseMapServerBoundingBox(bbox, axisOrder, isGeographic: false, out minX, out minY, out maxX, out maxY))
        {
            return true;
        }

        return TryParseMapServerBoundingBox(bbox, fallbackAxisOrder, isGeographic: false, out minX, out minY, out maxX, out maxY);
    }

    private static bool TryParseMapServerBoundingBox(
        string bbox,
        AxisOrder axisOrder,
        bool isGeographic,
        out double minX,
        out double minY,
        out double maxX,
        out double maxY)
        => RasterParsingHelpers.TryParseBoundingBox(
            bbox,
            axisOrder,
            isGeographic,
            out minX,
            out minY,
            out maxX,
            out maxY);

    private static bool TryParseSize(
        string? size,
        int defaultWidth,
        int defaultHeight,
        out int width,
        out int height,
        out string? error)
    {
        width = defaultWidth;
        height = defaultHeight;
        error = null;

        if (string.IsNullOrWhiteSpace(size))
        {
            return true;
        }

        var parts = size.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 ||
            string.IsNullOrWhiteSpace(parts[0]) ||
            string.IsNullOrWhiteSpace(parts[1]))
        {
            error = "Invalid size parameter. Expected format: width,height";
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out width) || width <= 0)
        {
            error = "Invalid size width.";
            return false;
        }

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out height) || height <= 0)
        {
            error = "Invalid size height.";
            return false;
        }

        return true;
    }

    private static bool TryParseDpi(string? dpiValue, int defaultDpi, out int dpi, out string? error)
    {
        dpi = defaultDpi;
        error = null;

        if (string.IsNullOrWhiteSpace(dpiValue))
        {
            return true;
        }

        if (!int.TryParse(dpiValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out dpi) || dpi <= 0)
        {
            error = "Invalid dpi parameter.";
            return false;
        }

        return true;
    }

    private static bool TryParseTransparent(string? transparentValue, bool defaultValue, out bool transparent, out string? error)
    {
        transparent = defaultValue;
        error = null;

        if (string.IsNullOrWhiteSpace(transparentValue))
        {
            return true;
        }

        if (bool.TryParse(transparentValue, out var parsed))
        {
            transparent = parsed;
            return true;
        }

        if (int.TryParse(transparentValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
        {
            transparent = numeric != 0;
            return true;
        }

        error = "Invalid transparent parameter.";
        return false;
    }

    private static bool IsSupportedExportResponseFormat(string format)
    {
        return string.Equals(format, "image", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(format, "pjson", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBinaryImageExportResponse(string format)
        => string.Equals(format, "image", StringComparison.OrdinalIgnoreCase);

    // An f=image rejection is a real HTTP 400, because an image client treats HTTP 200 as raster bytes; f=json and f=pjson keep the GeoServices HTTP 200 error envelope.
    private static IResult CreateExportBadRequest(HttpContext context, string responseFormat, string message)
        => IsBinaryImageExportResponse(responseFormat)
            ? StandardErrorResponseFormatter.FormatError(
                context,
                StandardErrorResponse.BadRequest(message),
                new ErrorResponseFormatterOptions { GeoServicesUseHttpStatus = true })
            : StandardErrorHelpers.CreateBadRequest(context, message);

    private static bool TryNormalizeImageFormat(string? format, out string normalized, out string? error)
    {
        normalized = "png";
        error = null;

        if (string.IsNullOrWhiteSpace(format))
        {
            return true;
        }

        var candidate = format.Trim().ToLowerInvariant();
        switch (candidate)
        {
            case "jpgpng":
                // GSR "jpgpng" means "JPEG where opaque, PNG where transparency is needed".
                // This handler emits a single concrete encoding, so normalise to png: it
                // preserves transparency and is the safe lossless choice for the combined
                // token. ImageServerExportHandler.TryResolveOutputFormat already does
                // exactly this, and the two services should not disagree about a format
                // GSR defines identically for both.
                //
                // Omitting it was a real interop break, not a style choice: jpgpng is the
                // Image Encoding QGIS's GeoServices REST Server connection defaults to, so a
                // stock QGIS user adding a Honua MapServer got an empty canvas and
                // "Error 400: Bad Request" while identify, legend and the service document
                // all worked.
                normalized = "png";
                return true;
            case "png":
            case "png8":
            case "png24":
            case "png32":
            case "jpg":
            case "jpeg":
                // gif is intentionally not accepted: SkiaSharp's default native build ships
                // no GIF encoder, so attempting it threw and surfaced as a 500. Reject it as
                // an unsupported format (clean 400) via the default branch below.
                normalized = candidate;
                return true;
            default:
                error = $"Output format '{format}' is not supported.";
                return false;
        }
    }

    private sealed record DynamicLayerDefinition(
        int Id,
        int MapLayerId,
        string? DefinitionExpression,
        string? DrawingInfoJson,
        DynamicLayerJoinDefinition? Join = null);

    private sealed record ExportRenderLayer(
        MapServerMetadataLayerDescriptor Layer,
        int Id,
        string? DefinitionExpression,
        string? DrawingInfoJson);

    private readonly record struct ExportLayerOptions(
        Dictionary<int, string?> Definitions,
        Dictionary<int, LayerTimeOptions> TimeOptions,
        IReadOnlyList<DynamicLayerDefinition> DynamicLayers);

    private static (ExportLayerOptions Options, string? Error) ParseExportLayerOptions(
        HttpContext context, MapServerPublicationSelection selection, Dictionary<string, StringValues> values)
    {
        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryParseLayerDefs(GetValue(values, "layerDefs"), queryValidator, out var layerDefs, out var layerDefsError))
        {
            return (default, layerDefsError ?? "Invalid layerDefs parameter.");
        }

        if (!TryParseLayerTimeOptions(GetValue(values, "layerTimeOptions"), out var layerTimeOptions, out var layerTimeOptionsError))
        {
            return (default, layerTimeOptionsError ?? "Invalid layerTimeOptions parameter.");
        }

        var dynamicLayersValue = GetValue(values, "dynamicLayers");
        if (string.IsNullOrWhiteSpace(dynamicLayersValue))
        {
            return (new(layerDefs, layerTimeOptions, []), null);
        }

        var sourceResolver = CreateDynamicLayerSourceResolver(
            context,
            selection.Snapshot,
            selection.Layers.Select(static layer => new DynamicLayerCandidate(layer.PublicLayerId, layer.Resource)));
        if (!TryParseDynamicLayers(dynamicLayersValue, sourceResolver, queryValidator, out var dynamicLayers, out var dynamicLayersError))
        {
            return (default, dynamicLayersError ?? "Invalid dynamicLayers parameter.");
        }

        return (new(layerDefs, layerTimeOptions, dynamicLayers), null);
    }

    private static bool TryParseLayerDefs(
        string? layerDefsValue,
        ICommonQueryValidator queryValidator,
        out Dictionary<int, string?> layerDefs,
        out string? error)
        => LayerDefsParser.TryParse(layerDefsValue, queryValidator, out layerDefs, out error);

    private sealed class CallerLayerFilterRequest
    {
        public required HttpContext Context { get; init; }
        public required IFilterExpressionService FilterExpressionService { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required Dictionary<int, string?> LayerDefs { get; init; }
        public required int LayerId { get; init; }
        public required int PublicLayerId { get; init; }
        public string? DefinitionExpression { get; init; }
        public string? TimeValue { get; init; }
        public string? TimeRelationValue { get; init; }
        public required IReadOnlyDictionary<int, LayerTimeOptions> LayerTimeOptions { get; init; }
    }

    private readonly record struct CallerLayerFilterResult(
        MetadataV2Object? CallerResource,
        SqlFragment? SqlFilter,
        string? Error);

    private static async Task<CallerLayerFilterResult> ResolveCallerLayerFilterAsync(
        CallerLayerFilterRequest request,
        CancellationToken cancellationToken)
    {
        request.LayerDefs.TryGetValue(request.PublicLayerId, out var layerDef);
        var combinedDefinition = CombineDefinitionExpressions(request.DefinitionExpression, layerDef);
        var callerResource = await GeoServicesWithheldFields.HideMaskedFieldsAsync(
            request.Context, request.Resource, cancellationToken).ConfigureAwait(false);
        if (FindWithheldFieldError(request.FilterExpressionService, callerResource, combinedDefinition) is { } withheldError)
        {
            return new CallerLayerFilterResult(null, null, withheldError);
        }

        var timeResolution = GeoServicesLayerTimeResolver.ResolveEffectiveTimeParameters(new EffectiveTimeRequest
        {
            GlobalTime = request.TimeValue,
            GlobalTimeRelation = request.TimeRelationValue,
            Target = new LayerTimeTarget(request.LayerId, request.PublicLayerId),
            LayerTimeOptions = request.LayerTimeOptions
        });
        if (!timeResolution.IsValid)
        {
            return new CallerLayerFilterResult(null, null, timeResolution.Error ?? "Invalid time parameter.");
        }

        if (!TryBuildLayerSqlFilter(
                request.FilterExpressionService, request.Resource, combinedDefinition,
                timeResolution.EffectiveTime, timeResolution.EffectiveTimeRelation,
                out var sqlFilter, out var filterError))
        {
            return new CallerLayerFilterResult(null, null, filterError ?? "Invalid filter parameter.");
        }

        return new CallerLayerFilterResult(callerResource, sqlFilter, null);
    }

    private static bool TryParseLayerTimeOptions(
        string? layerTimeOptionsValue,
        out Dictionary<int, LayerTimeOptions> layerTimeOptions,
        out string? error)
    {
        layerTimeOptions = new Dictionary<int, LayerTimeOptions>();
        error = null;

        if (string.IsNullOrWhiteSpace(layerTimeOptionsValue))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(layerTimeOptionsValue);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "layerTimeOptions must be a JSON object.";
                return false;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!int.TryParse(property.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId))
                {
                    error = $"Invalid layer id '{property.Name}' in layerTimeOptions.";
                    return false;
                }

                if (property.Value.ValueKind != JsonValueKind.Object)
                {
                    error = $"Invalid layerTimeOptions value for layer '{property.Name}'. Expected a JSON object.";
                    return false;
                }

                bool? useTime = null;
                var timeDataCumulative = false;
                double? timeOffset = null;
                string? timeOffsetUnits = null;
                string? time = null;
                string? timeRelation = null;

                foreach (var option in property.Value.EnumerateObject())
                {
                    switch (option.Name.ToLowerInvariant())
                    {
                        case "usetime":
                            if (option.Value.ValueKind == JsonValueKind.True ||
                                option.Value.ValueKind == JsonValueKind.False)
                            {
                                useTime = option.Value.GetBoolean();
                            }
                            else if (option.Value.ValueKind != JsonValueKind.Null)
                            {
                                error = $"Invalid useTime value for layer '{property.Name}'. Expected a boolean.";
                                return false;
                            }

                            break;
                        case "timedatacumulative":
                            if (option.Value.ValueKind == JsonValueKind.True ||
                                option.Value.ValueKind == JsonValueKind.False)
                            {
                                timeDataCumulative = option.Value.GetBoolean();
                            }
                            else if (option.Value.ValueKind != JsonValueKind.Null)
                            {
                                error = $"Invalid timeDataCumulative value for layer '{property.Name}'. Expected a boolean.";
                                return false;
                            }

                            break;
                        case "timeoffset":
                            if (option.Value.ValueKind == JsonValueKind.Number)
                            {
                                timeOffset = option.Value.GetDouble();
                            }
                            else if (option.Value.ValueKind == JsonValueKind.String &&
                                double.TryParse(option.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedOffset))
                            {
                                timeOffset = parsedOffset;
                            }
                            else if (option.Value.ValueKind != JsonValueKind.Null)
                            {
                                error = $"Invalid timeOffset value for layer '{property.Name}'. Expected a number.";
                                return false;
                            }

                            break;
                        case "timeoffsetunits":
                            if (option.Value.ValueKind == JsonValueKind.String)
                            {
                                timeOffsetUnits = option.Value.GetString();
                            }
                            else if (option.Value.ValueKind != JsonValueKind.Null)
                            {
                                error = $"Invalid timeOffsetUnits value for layer '{property.Name}'. Expected a string.";
                                return false;
                            }

                            break;
                        case "time":
                            if (!TryReadJsonStringOrNumber(option.Value, out time))
                            {
                                error = $"Invalid time value for layer '{property.Name}'. Expected a string or number.";
                                return false;
                            }

                            break;
                        case "timerelation":
                            if (option.Value.ValueKind == JsonValueKind.String)
                            {
                                timeRelation = option.Value.GetString();
                            }
                            else if (option.Value.ValueKind != JsonValueKind.Null)
                            {
                                error = $"Invalid timeRelation value for layer '{property.Name}'. Expected a string.";
                                return false;
                            }

                            break;
                    }
                }

                layerTimeOptions[layerId] = new LayerTimeOptions
                {
                    UseTime = useTime,
                    TimeDataCumulative = timeDataCumulative,
                    TimeOffset = timeOffset,
                    TimeOffsetUnits = timeOffsetUnits,
                    Time = string.IsNullOrWhiteSpace(time) ? null : time,
                    TimeRelation = string.IsNullOrWhiteSpace(timeRelation) ? null : timeRelation
                };
            }

            return true;
        }
        catch (JsonException)
        {
            error = InvalidLayerTimeOptionsJsonMessage;
            return false;
        }
    }

    private static bool TryParseDynamicLayers(
        string? dynamicLayersValue,
        DynamicLayerSourceResolver sourceResolver,
        ICommonQueryValidator queryValidator,
        out List<DynamicLayerDefinition> dynamicLayers,
        out string? error)
    {
        dynamicLayers = new List<DynamicLayerDefinition>();
        error = null;

        if (string.IsNullOrWhiteSpace(dynamicLayersValue))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(dynamicLayersValue);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "dynamicLayers must be a JSON array.";
                return false;
            }

            if (document.RootElement.GetArrayLength() > sourceResolver.MaxLayers)
            {
                error = $"dynamicLayers may contain at most {sourceResolver.MaxLayers.ToString(CultureInfo.InvariantCulture)} entries.";
                return false;
            }

            var seenIds = new HashSet<int>();

            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    error = "dynamicLayers entries must be JSON objects.";
                    return false;
                }

                if (!TryGetJsonInt(element, "id", out var id))
                {
                    error = "dynamicLayers entries must include an integer id.";
                    return false;
                }

                if (!seenIds.Add(id))
                {
                    error = $"Duplicate dynamic layer id '{id}'.";
                    return false;
                }

                if (!element.TryGetProperty("source", out var sourceElement) ||
                    sourceElement.ValueKind != JsonValueKind.Object)
                {
                    error = $"dynamicLayers entry '{id}' must include a source object.";
                    return false;
                }

                if (!sourceResolver.TryResolveSource(
                        sourceElement,
                        $"dynamicLayers entry '{id}'",
                        out var resolvedSource,
                        out error))
                {
                    return false;
                }

                var mapLayerId = resolvedSource.MapLayerId;

                string? definitionExpression = null;
                if (element.TryGetProperty("definitionExpression", out var definitionElement) &&
                    !TryReadJsonStringOrNumber(definitionElement, out definitionExpression))
                {
                    error = $"dynamicLayers entry '{id}' has an invalid definitionExpression.";
                    return false;
                }

                JsonElement? layerDefinitionElement = null;
                if (element.TryGetProperty("layerDefinition", out var candidateLayerDefinition) &&
                    candidateLayerDefinition.ValueKind == JsonValueKind.Object)
                {
                    layerDefinitionElement = candidateLayerDefinition;
                }

                if (definitionExpression == null &&
                    layerDefinitionElement is { } layerDefinition &&
                    layerDefinition.TryGetProperty("definitionExpression", out var nestedDefinition) &&
                    !TryReadJsonStringOrNumber(nestedDefinition, out definitionExpression))
                {
                    error = $"dynamicLayers entry '{id}' has an invalid layerDefinition.definitionExpression.";
                    return false;
                }

                string? drawingInfoJson = null;
                if (element.TryGetProperty("drawingInfo", out var drawingInfoElement))
                {
                    if (drawingInfoElement.ValueKind != JsonValueKind.Object)
                    {
                        error = $"dynamicLayers entry '{id}' has an invalid drawingInfo object.";
                        return false;
                    }

                    drawingInfoJson = drawingInfoElement.GetRawText();
                }
                else if (layerDefinitionElement is { } layerDefinitionWithDrawingInfo &&
                         layerDefinitionWithDrawingInfo.TryGetProperty("drawingInfo", out var nestedDrawingInfo))
                {
                    if (nestedDrawingInfo.ValueKind != JsonValueKind.Object)
                    {
                        error = $"dynamicLayers entry '{id}' has an invalid layerDefinition.drawingInfo object.";
                        return false;
                    }

                    drawingInfoJson = nestedDrawingInfo.GetRawText();
                }

                if (!string.IsNullOrWhiteSpace(definitionExpression))
                {
                    var validation = queryValidator.ValidateWhereClause(definitionExpression);
                    if (!validation.IsValid)
                    {
                        error = validation.ErrorMessage ?? $"Invalid definitionExpression for layer '{id}'.";
                        return false;
                    }
                }

                dynamicLayers.Add(new DynamicLayerDefinition(
                    id,
                    mapLayerId,
                    string.IsNullOrWhiteSpace(definitionExpression) ? null : definitionExpression,
                    string.IsNullOrWhiteSpace(drawingInfoJson) ? null : drawingInfoJson,
                    resolvedSource.Join));
            }

            return true;
        }
        catch (JsonException)
        {
            error = InvalidDynamicLayersJsonMessage;
            return false;
        }
    }

    private static (ExportRenderLayer[] Layers, IResult? Error) ResolveRenderLayers(
        IReadOnlyList<MapServerMetadataLayerDescriptor> publishedLayers,
        ResourceAccessSet access,
        string? layersParam,
        IReadOnlyList<DynamicLayerDefinition> dynamicLayers,
        HttpContext context,
        string responseFormat = "json")
    {
        if (dynamicLayers.Count == 0)
        {
            var accessibleLayers = publishedLayers
                .Where(layer => access.IsAccessible(layer.Resource))
                .ToArray();

            if (string.IsNullOrWhiteSpace(layersParam))
            {
                return (accessibleLayers
                    .Where(static layer => layer.Resource.Display?.DefaultVisibility ?? true)
                    .Select(static layer => new ExportRenderLayer(layer, layer.PublicLayerId, null, null))
                    .ToArray(), null);
            }

            var spec = layersParam.Trim();
            var (visibility, requestedStaticLayerIds) = ParseLayerVisibilitySpec(spec);
            if (IsAllLayersHiddenSentinel(visibility, requestedStaticLayerIds))
            {
                return (Array.Empty<ExportRenderLayer>(), null);
            }

            // An empty show list is malformed. An empty include or exclude list is the
            // default-visible set (include nothing extra, exclude nothing), not a 400.
            if (requestedStaticLayerIds.Count == 0 && visibility == ExportLayerVisibility.Show)
            {
                return (Array.Empty<ExportRenderLayer>(), CreateExportBadRequest(context, responseFormat, "Invalid layers parameter."));
            }

            var accessibleLayerIds = accessibleLayers.Select(static layer => layer.PublicLayerId).ToHashSet();
            if (requestedStaticLayerIds.Any(id => !accessibleLayerIds.Contains(id)))
            {
                return (Array.Empty<ExportRenderLayer>(), CreateExportBadRequest(
                    context, responseFormat,
                    "layers parameter references an invalid or inaccessible layer."));
            }

            // Apply GeoServices visibility semantics:
            //   show / (bare list) -> only the requested layers
            //   hide               -> all accessible layers except the requested ones
            //   include            -> default-visible layers plus the requested ones
            //   exclude            -> default-visible layers minus the requested ones
            bool LayerSelected(MapServerMetadataLayerDescriptor layer)
            {
                var requested = requestedStaticLayerIds.Contains(layer.PublicLayerId);
                var defaultVisible = layer.Resource.Display?.DefaultVisibility ?? true;
                return visibility switch
                {
                    ExportLayerVisibility.Show => requested,
                    ExportLayerVisibility.Hide => !requested,
                    ExportLayerVisibility.Include => defaultVisible || requested,
                    ExportLayerVisibility.Exclude => defaultVisible && !requested,
                    _ => requested,
                };
            }

            return (accessibleLayers
                .Where(LayerSelected)
                .Select(static layer => new ExportRenderLayer(layer, layer.PublicLayerId, null, null))
                .ToArray(), null);
        }

        var layerLookup = publishedLayers.ToDictionary(static layer => layer.PublicLayerId);
        IEnumerable<DynamicLayerDefinition> selected = dynamicLayers;
        HashSet<int>? requestedIds = null;

        if (!string.IsNullOrWhiteSpace(layersParam))
        {
            var spec = layersParam.Trim();
            var (visibility, ids) = ParseLayerVisibilitySpec(spec);
            if (IsAllLayersHiddenSentinel(visibility, ids))
            {
                return (Array.Empty<ExportRenderLayer>(), null);
            }

            requestedIds = ids;
            selected = visibility switch
            {
                ExportLayerVisibility.Hide => dynamicLayers.Where(layer => !ids.Contains(layer.Id)),
                ExportLayerVisibility.Include => dynamicLayers.Where(layer =>
                    layerLookup.TryGetValue(layer.MapLayerId, out var mapLayer) &&
                    ((mapLayer.Resource.Display?.DefaultVisibility ?? true) || ids.Contains(layer.Id))),
                ExportLayerVisibility.Exclude => dynamicLayers.Where(layer =>
                    layerLookup.TryGetValue(layer.MapLayerId, out var mapLayer) &&
                    (mapLayer.Resource.Display?.DefaultVisibility ?? true) && !ids.Contains(layer.Id)),
                _ => dynamicLayers.Where(layer => ids.Contains(layer.Id)),
            };

            if (requestedIds is { Count: > 0 })
            {
                var dynamicLayerIds = dynamicLayers.Select(layer => layer.Id).ToHashSet();
                if (requestedIds.Any(id => !dynamicLayerIds.Contains(id)))
                {
                    return (Array.Empty<ExportRenderLayer>(), CreateExportBadRequest(
                        context, responseFormat,
                        "layers parameter references an invalid or inaccessible layer."));
                }

                foreach (var requestedId in requestedIds)
                {
                    var dynamicLayer = dynamicLayers.FirstOrDefault(layer => layer.Id == requestedId);
                    if (dynamicLayer is null ||
                        !layerLookup.TryGetValue(dynamicLayer.MapLayerId, out var requestedMapLayer) ||
                        !access.IsAccessible(requestedMapLayer.Resource))
                    {
                        return (Array.Empty<ExportRenderLayer>(), CreateExportBadRequest(
                            context, responseFormat,
                            "layers parameter references an invalid or inaccessible layer."));
                    }
                }
            }
        }

        var renderLayers = new List<ExportRenderLayer>();
        foreach (var dynamicLayer in selected)
        {
            if (!layerLookup.TryGetValue(dynamicLayer.MapLayerId, out var layer))
            {
                return (Array.Empty<ExportRenderLayer>(), CreateExportBadRequest(
                    context, responseFormat,
                    "layers parameter references an invalid or inaccessible layer."));
            }

            if (!access.IsAccessible(layer.Resource))
            {
                return (Array.Empty<ExportRenderLayer>(), CreateExportBadRequest(
                    context, responseFormat,
                    "layers parameter references an invalid or inaccessible layer."));
            }

            // joinTable sources must also satisfy the right (secondary) layer's access policy: even
            // though export renders only the left geometry, gating both sides keeps the join's
            // authorization model identical across export/identify/metadata.
            if (dynamicLayer.Join is { } exportJoin &&
                (!layerLookup.TryGetValue(exportJoin.RightMapLayerId, out var rightLayer) ||
                 !access.IsAccessible(rightLayer.Resource)))
            {
                return (Array.Empty<ExportRenderLayer>(), CreateExportBadRequest(
                    context, responseFormat,
                    "layers parameter references an invalid or inaccessible layer."));
            }

            renderLayers.Add(new ExportRenderLayer(
                layer,
                dynamicLayer.Id,
                dynamicLayer.DefinitionExpression,
                dynamicLayer.DrawingInfoJson));
        }

        return (renderLayers.ToArray(), null);
    }

    private static bool IsAllLayersHiddenSentinel(
        ExportLayerVisibility visibility,
        HashSet<int> layerIds)
        => visibility == ExportLayerVisibility.Show &&
           layerIds.Count == 1 &&
           layerIds.Contains(-1);

    private static bool TryConvertDynamicLayerDrawingInfo(
        int dynamicLayerId,
        string dynamicDrawingInfoJson,
        int styleLayerId,
        string layerName,
        MetadataV2GeometryType geometryType,
        IGeoServicesStyleConverter geoServicesStyleConverter,
        out string? mapLibreStyleJson,
        out string? error,
        IReadOnlySet<string>? withheldFields = null)
    {
        mapLibreStyleJson = null;
        error = null;

        try
        {
            using var document = JsonDocument.Parse(dynamicDrawingInfoJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = $"dynamicLayers entry '{dynamicLayerId}' has an invalid drawingInfo object.";
                return false;
            }

            if (withheldFields is { Count: > 0 } && GeoServicesWithheldFields.NamesWithheldField(document.RootElement, withheldFields))
            {
                error = $"dynamicLayers entry '{dynamicLayerId}' drawingInfo renderer references an unavailable field.";
                return false;
            }

            var conversion = geoServicesStyleConverter.Convert(
                document.RootElement,
                styleLayerId,
                layerName,
                geometryType);

            if (conversion.Unsupported.Count > 0)
            {
                error = $"dynamicLayers entry '{dynamicLayerId}' has an unsupported drawingInfo renderer ({conversion.Unsupported[0].Code}).";
                return false;
            }

            if (StyleTranslator.ParseStyleLayers(conversion.MapLibreStyleJson).Length == 0)
            {
                error = $"dynamicLayers entry '{dynamicLayerId}' drawingInfo renderer could not be converted to a renderable style.";
                return false;
            }

            mapLibreStyleJson = conversion.MapLibreStyleJson;
            return true;
        }
        catch (JsonException)
        {
            error = InvalidDynamicLayersJsonMessage;
            return false;
        }
    }

    private static string? CombineDefinitionExpressions(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first))
        {
            return string.IsNullOrWhiteSpace(second) ? null : second;
        }

        if (string.IsNullOrWhiteSpace(second))
        {
            return first;
        }

        return $"({first}) AND ({second})";
    }

    private static bool TryReadJsonStringOrNumber(JsonElement element, out string? value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                value = element.GetString();
                return true;
            case JsonValueKind.Number:
                value = element.GetRawText();
                return true;
            case JsonValueKind.Null:
                value = null;
                return true;
            default:
                value = null;
                return false;
        }
    }

    private static bool TryGetJsonInt(JsonElement element, string propertyName, out int value)
    {
        value = default;
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value))
        {
            return true;
        }

        if (property.ValueKind == JsonValueKind.String &&
            int.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        return false;
    }

    private static bool TryGetJsonString(JsonElement element, string propertyName, out string? value)
    {
        value = null;
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString();
            return true;
        }

        if (property.ValueKind == JsonValueKind.Null)
        {
            value = null;
            return true;
        }

        return false;
    }

    private static bool TryParseRgbList(string value, out SKColor color)
    {
        color = SKColors.White;

        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length is < 3 or > 4 ||
            string.IsNullOrWhiteSpace(parts[0]) ||
            string.IsNullOrWhiteSpace(parts[1]) ||
            string.IsNullOrWhiteSpace(parts[2]) ||
            (parts.Length == 4 && string.IsNullOrWhiteSpace(parts[3])))
        {
            return false;
        }

        if (!byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b))
        {
            return false;
        }

        byte a = 255;
        if (parts.Length == 4 && !byte.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out a))
        {
            return false;
        }

        color = new SKColor(r, g, b, a);
        return true;
    }

    private static HashSet<int> ParseLayerIds(string idList)
    {
        var ids = new HashSet<int>();
        // Not rewritten as .Where(...): int.TryParse uses the Try-pattern (bool + out id),
        // so a LINQ equivalent would need an intermediate nullable projection that is
        // harder to read than the loop.
        ids.UnionWith(idList
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(
                part,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var id)
                    ? (int?)id
                    : null)
            .Where(id => id.HasValue)
            .Select(id => id.GetValueOrDefault()));

        return ids;
    }

    private enum ExportLayerVisibility
    {
        Show,

        Hide,

        Include,

        Exclude,
    }

    private static (ExportLayerVisibility Visibility, HashSet<int> Ids) ParseLayerVisibilitySpec(string spec)
    {
        if (spec.StartsWith("show:", StringComparison.OrdinalIgnoreCase))
        {
            return (ExportLayerVisibility.Show, ParseLayerIds(spec["show:".Length..]));
        }

        if (spec.StartsWith("hide:", StringComparison.OrdinalIgnoreCase))
        {
            return (ExportLayerVisibility.Hide, ParseLayerIds(spec["hide:".Length..]));
        }

        if (spec.StartsWith("include:", StringComparison.OrdinalIgnoreCase))
        {
            return (ExportLayerVisibility.Include, ParseLayerIds(spec["include:".Length..]));
        }

        if (spec.StartsWith("exclude:", StringComparison.OrdinalIgnoreCase))
        {
            return (ExportLayerVisibility.Exclude, ParseLayerIds(spec["exclude:".Length..]));
        }

        return (ExportLayerVisibility.Show, ParseLayerIds(spec));
    }

    // An empty layers=show: is QGIS asking for no restriction and takes the default-visible path; empty include, exclude, and hide keep their prefixes, and an empty id inside a longer list stays a 400.
    private static string? NormalizeEmptyLayerSelection(string? layersParam)
    {
        if (string.IsNullOrWhiteSpace(layersParam))
        {
            return layersParam;
        }

        var spec = layersParam.Trim();
        if (spec.StartsWith("show:", StringComparison.OrdinalIgnoreCase)
            && spec["show:".Length..].Trim().Length == 0)
        {
            return null;
        }

        return layersParam;
    }

    private static bool HasEmptyLayerToken(string? layersParam)
    {
        if (string.IsNullOrWhiteSpace(layersParam))
        {
            return false;
        }

        var spec = layersParam.Trim();
        if (spec.Equals("hide:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (spec.StartsWith("show:", StringComparison.OrdinalIgnoreCase))
        {
            spec = spec["show:".Length..];
        }
        else if (spec.StartsWith("hide:", StringComparison.OrdinalIgnoreCase))
        {
            spec = spec["hide:".Length..];
        }
        else if (spec.StartsWith("include:", StringComparison.OrdinalIgnoreCase))
        {
            spec = spec["include:".Length..];
        }
        else if (spec.StartsWith("exclude:", StringComparison.OrdinalIgnoreCase))
        {
            spec = spec["exclude:".Length..];
        }

        return spec.Split(',', StringSplitOptions.None).Any(token => token.Trim().Length == 0);
    }

    private static bool HasNonIntegerExportLayerToken(string? layersParam)
    {
        if (string.IsNullOrWhiteSpace(layersParam))
        {
            return false;
        }

        var spec = layersParam.Trim();
        if (spec.StartsWith("show:", StringComparison.OrdinalIgnoreCase))
        {
            spec = spec["show:".Length..];
        }
        else if (spec.StartsWith("hide:", StringComparison.OrdinalIgnoreCase))
        {
            spec = spec["hide:".Length..];
        }
        else if (spec.StartsWith("include:", StringComparison.OrdinalIgnoreCase))
        {
            spec = spec["include:".Length..];
        }
        else if (spec.StartsWith("exclude:", StringComparison.OrdinalIgnoreCase))
        {
            spec = spec["exclude:".Length..];
        }

        return spec.Split(',', StringSplitOptions.None)
            .Select(token => token.Trim())
            .Where(trimmed => trimmed.Length > 0)
            .Any(trimmed => !int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
    }

    private static int ResolveExportServiceSrid(
        MetadataV2Service service,
        IReadOnlyList<MapServerMetadataLayerDescriptor> layers)
        => service.SpatialReference?.ResolveSrid()
            ?? layers.Select(static layer => layer.Resource.ReadSrid()).FirstOrDefault(static srid => srid.HasValue)
            ?? SpatialReference.WGS84.Wkid;

    private static bool IsLayerVisibleAtScale(MapServerMetadataLayerDescriptor layer, double scaleDenominator)
    {
        if (scaleDenominator <= 0)
        {
            return true;
        }

        var display = layer.Resource.Display;
        if (display?.MinScale is > 0 && scaleDenominator > display.MinScale.Value)
        {
            return false;
        }

        if (display?.MaxScale is > 0 && scaleDenominator < display.MaxScale.Value)
        {
            return false;
        }

        return true;
    }

}
