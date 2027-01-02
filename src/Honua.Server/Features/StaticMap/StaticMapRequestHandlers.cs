// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Features.Validation;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.ServiceDefaults;
using SkiaSharp;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Features.StaticMap;

internal static partial class StaticMapEndpoints
{
    private const int DefaultWidth = 600;
    private const int DefaultHeight = 400;
    private const int DefaultDpi = 72;
    private const int MinDimension = 1;
    private const int MaxZoom = 22;
    private const int MaxFeaturesPerLayer = 10_000;
    private const float MaxPathStrokeWidth = 100f;
    // Safety cap on render surface allocation. At high DPI the effective pixel count
    // can exceed edition dimension limits, so both checks are needed. For example,
    // 4096x4096 at 150 DPI (~72.8 M pixels) exceeds this cap — users must reduce
    // dimensions or DPI. The edition limits and this cap are intentionally independent.
    private const long MaxRenderPixels = 64_000_000; // ~8192x8192, caps surface at ~244 MB
    private const double EarthCircumference = SpatialConstants.EarthRadius * 2 * Math.PI;

    internal static async Task<IResult> HandleCenterZoom(HttpContext context)
    {
        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        // Parse center: "lon,lat,zoom"
        var centerRaw = context.Request.RouteValues["center"]?.ToString();
        if (!TryParseCenterZoom(centerRaw, out var lon, out var lat, out var zoom))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid center parameter. Expected format: lon,lat,zoom");
        }

        if (!TryParseDimensions(context, out var width, out var height, out var format))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid dimensions. Expected format: {width}x{height}.{png|jpeg|webp}");
        }

        var dpi = ParseDpiQueryParam(context);

        // Convert center+zoom to bbox in EPSG:4326
        var extent = CenterZoomToExtent(lon, lat, zoom, width, height);

        var parameters = new StaticMapParameters
        {
            Lon = lon,
            Lat = lat,
            Zoom = zoom,
            Width = width,
            Height = height,
            Format = NormalizeFormat(format),
            Dpi = dpi,
            Layers = context.Request.Query["layers"].FirstOrDefault(),
            Markers = context.Request.Query["markers"].FirstOrDefault(),
            Path = context.Request.Query["path"].FirstOrDefault(),
            Filter = context.Request.Query["filter"].FirstOrDefault()
        };

        return await RenderStaticMap(context, serviceId, parameters, extent, renderSrid: 3857);
    }

    internal static async Task<IResult> HandleBbox(HttpContext context)
    {
        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        var bboxRaw = context.Request.RouteValues["bbox"]?.ToString();
        if (!TryParseBbox(bboxRaw, out var extent))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid bbox parameter. Expected format: xmin,ymin,xmax,ymax");
        }

        if (!TryParseDimensions(context, out var width, out var height, out var format))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid dimensions. Expected format: {width}x{height}.{png|jpeg|webp}");
        }

        var dpi = ParseDpiQueryParam(context);

        var parameters = new StaticMapParameters
        {
            Bbox = bboxRaw,
            Width = width,
            Height = height,
            Format = NormalizeFormat(format),
            Dpi = dpi,
            Layers = context.Request.Query["layers"].FirstOrDefault(),
            Markers = context.Request.Query["markers"].FirstOrDefault(),
            Path = context.Request.Query["path"].FirstOrDefault(),
            Filter = context.Request.Query["filter"].FirstOrDefault()
        };

        return await RenderStaticMap(context, serviceId, parameters, extent);
    }

    private static async Task<IResult> RenderStaticMap(
        HttpContext context,
        string serviceId,
        StaticMapParameters parameters,
        RenderExtent extent,
        int renderSrid = 4326)
    {
        var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("Honua.Server.StaticMapEndpoints");

        try
        {
            var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
            var serviceV2Result = await ServiceResourceValidationHelpers.ValidateServiceV2Async(
                resourceValidator,
                serviceId,
                MetadataV2ServiceProtocols.MapServer,
                context,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
            if (!serviceV2Result.IsValid)
            {
                return serviceV2Result.ErrorResult!;
            }

            var service = serviceV2Result.Service!;
            var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
            var snapshot = await snapshotProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
            var availableLayers = ResolveAvailableLayers(snapshot, service, context).ToArray();

            // Enforce static map entitlement limits before any provider work.
            if (parameters.Width > StaticMapEditionLimits.ProMaxDimension ||
                parameters.Height > StaticMapEditionLimits.ProMaxDimension)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"Image dimensions exceed the maximum limit of {StaticMapEditionLimits.ProMaxDimension}x{StaticMapEditionLimits.ProMaxDimension}.");
            }

            if (parameters.Width > StaticMapEditionLimits.CommunityMaxDimension ||
                parameters.Height > StaticMapEditionLimits.CommunityMaxDimension)
            {
                var gate = LicenseGate.RequireEntitlement(
                    context,
                    "staticmap.large-dimensions",
                    "Large static map rendering",
                    logger);
                if (gate is not null)
                {
                    return gate;
                }
            }

            if (parameters.Dpi > StaticMapEditionLimits.ProMaxDpi)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"DPI {parameters.Dpi} exceeds the maximum limit of {StaticMapEditionLimits.ProMaxDpi}.");
            }

            if (parameters.Dpi > StaticMapEditionLimits.CommunityMaxDpi)
            {
                var gate = LicenseGate.RequireEntitlement(
                    context,
                    "staticmap.high-dpi",
                    "High-DPI static map rendering",
                    logger);
                if (gate is not null)
                {
                    return gate;
                }
            }

            // Validate format
            if (!IsSupportedFormat(parameters.Format))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"Unsupported format '{parameters.Format}'. Supported: png, jpeg, webp.");
            }

            // Parse overlays with entitlement-aware limits.
            var markerCount = CountMarkerSegments(parameters.Markers);
            var pathVertexCount = CountPathVertices(parameters.Path);
            if (markerCount > StaticMapEditionLimits.ProMaxMarkers)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"Too many markers ({markerCount}). Maximum allowed: {StaticMapEditionLimits.ProMaxMarkers}.");
            }

            if (pathVertexCount > StaticMapEditionLimits.ProMaxPathVertices)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"Too many path vertices ({pathVertexCount}). Maximum allowed: {StaticMapEditionLimits.ProMaxPathVertices}.");
            }

            var requiresRichOverlays =
                markerCount > StaticMapEditionLimits.CommunityMaxMarkers ||
                pathVertexCount > StaticMapEditionLimits.CommunityMaxPathVertices;
            if (requiresRichOverlays)
            {
                var gate = LicenseGate.RequireEntitlement(
                    context,
                    "staticmap.rich-overlays",
                    "Rich static map overlays",
                    logger);
                if (gate is not null)
                {
                    return gate;
                }
            }

            var maxMarkers = requiresRichOverlays
                ? StaticMapEditionLimits.ProMaxMarkers
                : StaticMapEditionLimits.CommunityMaxMarkers;
            var maxPathVertices = requiresRichOverlays
                ? StaticMapEditionLimits.ProMaxPathVertices
                : StaticMapEditionLimits.CommunityMaxPathVertices;

            if (!TryParseMarkers(parameters.Markers, maxMarkers, out var markers, out var markerError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, markerError!);
            }

            if (!TryParsePath(parameters.Path, maxPathVertices, out var path, out var pathError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, pathError!);
            }

            StaticMapLog.Requested(logger, serviceId, parameters.Width, parameters.Height, parameters.Format, parameters.Dpi);
            var stopwatch = Stopwatch.StartNew();
            using var activity = HonuaTelemetry.ActivitySource.StartActivity(
                HonuaTelemetry.Activities.StaticMapRender, ActivityKind.Internal);
            activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.StaticMap);
            activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
            activity?.SetTag(HonuaTelemetry.Tags.Operation, "render");
            activity?.SetTag("honua.staticmap.width", parameters.Width);
            activity?.SetTag("honua.staticmap.height", parameters.Height);
            activity?.SetTag("honua.staticmap.format", parameters.Format);
            activity?.SetTag("honua.staticmap.dpi", parameters.Dpi);

            var resourceAccess = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
                context,
                availableLayers.Select(static layer => layer.Resource),
                service,
                AuthorizationOperation.Query,
                context.RequestAborted).ConfigureAwait(false);
            var accessError = resourceAccess.RequireAny(availableLayers.Select(static layer => layer.Resource));
            if (accessError != null)
            {
                return accessError;
            }

            // Scale dimensions by DPI factor for high-res rendering
            var dpiFactor = parameters.Dpi / 72.0;
            var renderWidth = (int)Math.Round(parameters.Width * dpiFactor);
            var renderHeight = (int)Math.Round(parameters.Height * dpiFactor);

            if ((long)renderWidth * renderHeight > MaxRenderPixels)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"Effective render size {renderWidth}x{renderHeight} at {parameters.Dpi} DPI exceeds the maximum of {MaxRenderPixels:N0} pixels. Reduce dimensions or DPI.");
            }

            // Resolve layers to render (filtered by per-layer access policy)
            var (renderLayers, layerError) = ResolveLayers(parameters.Layers, availableLayers, resourceAccess, context);
            if (layerError is not null)
            {
                return layerError;
            }

            // Query features and render
            var styleCatalog = context.RequestServices.GetRequiredService<ILayerStyleCatalog>();
            var styleConverter = context.RequestServices.GetService<IGeoServicesStyleConverter>();
            var styleSources = new RasterStyleSources(styleCatalog, styleConverter);

            var totalFeatureCount = 0;
            var spatialFilter = CreateBboxSpatialFilter(extent);

            var (renderLease, renderError) = await HeavyWorkAdmissionHttpResults
                .TryAcquireCombinedRenderLeaseAsync(
                    context,
                    ("staticmap.render", renderWidth, renderHeight),
                    (null, context.RequestAborted))
                .ConfigureAwait(false);
            if (renderError is not null)
            {
                return renderError;
            }

            await using var renderScope = renderLease;

            using var surface = SKSurface.Create(new SKImageInfo(renderWidth, renderHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surface is null)
            {
                return StandardErrorHelpers.CreateInternalServerError(context, "Failed to allocate render surface.");
            }

            var canvas = surface.Canvas;
            canvas.Clear(parameters.Format == "jpeg" ? SKColors.White : SKColors.Transparent);

            // For center/zoom (renderSrid=3857), keep the unclamped Mercator extent so
            // low-zoom or near-antimeridian views keep uniform scale and center placement.
            // For bbox (renderSrid=4326), render in geographic as the user-specified extent defines.
            var useMercator = renderSrid == 3857;
            var renderExtent = useMercator && parameters.Lon.HasValue && parameters.Lat.HasValue && parameters.Zoom.HasValue
                ? CenterZoomToMercatorExtent(
                    (parameters.Lon.Value, parameters.Lat.Value, parameters.Zoom.Value),
                    (parameters.Width, parameters.Height))
                : useMercator
                    ? CoordinateTransformer.TransformExtent(extent, 4326, 3857)
                    : extent;
            var transform = SkiaMapRenderer.BuildTransform(renderExtent, renderWidth, renderHeight);

            // Derived from the rendered extent rather than parameters.Zoom: the static map zoom is
            // defined against 256px tiles (see CenterZoomToExtent) while a MapLibre style's
            // minzoom/maxzoom is against MapLibre's 512px camera zoom, so the two differ by one.
            // Deriving also covers the bbox route, which carries no zoom at all.
            var renderZoom = RenderZoom.FromExtent(renderExtent, renderWidth, renderHeight, renderSrid);

            // Overlay markers/paths are always specified in lon/lat — project to Mercator first
            // when rendering in 3857, otherwise use the same transform.
            var overlayTransform = useMercator
                ? (double lon, double lat) =>
                {
                    var (mx, my) = CoordinateTransformer.LonLatToWebMercator(lon, lat);
                    return transform(mx, my);
                }
            : transform;

            // Map services list layer 0 on top, so paint from the end of that list.
            foreach (var layer in Enumerable.Reverse(renderLayers))
            {
                context.RequestAborted.ThrowIfCancellationRequested();

                var (sqlFilter, filterError) = await BuildFilterSqlAsync(parameters.Filter, layer, context).ConfigureAwait(false);
                if (filterError is not null)
                {
                    return StandardErrorHelpers.CreateBadRequest(context, filterError);
                }

                var featureQuery = new FeatureQuery
                {
                    SpatialFilter = spatialFilter,
                    SpatialReferenceSrid = service.ResolveSrid(layer.Resource),
                    OutputSrid = renderSrid,
                    Limit = MaxFeaturesPerLayer,
                    SqlFilter = sqlFilter
                };

                var stylePlan = await RasterMapRenderingPipeline
                    .GetRasterStylePlanAsync(styleSources, layer.Resource, layer.StorageLayerId, context.RequestAborted)
                    .ConfigureAwait(false);
                var styleLayers = stylePlan.StyleLayers;

                var source = new LayerFeatureSource
                {
                    Reader = await LayerFeatureReaders.ResolveAsync(context.RequestServices, layer.Source, context.RequestAborted)
                        .ConfigureAwait(false),
                    LayerId = layer.StorageLayerId,
                    Publication = layer.Source.Publication,
                    Query = featureQuery
                };
                await foreach (var features in RasterMapRenderingPipeline.ReadDrawBatchesAsync(source, styleLayers, context.RequestAborted))
                {
                    totalFeatureCount += features.Length;
                    RasterMapRenderingPipeline.RenderLayerToCanvas(canvas, features, styleLayers, transform, layer.GeometryType, renderZoom);
                }
            }

            // Render overlay markers
            if (markers.Length > 0)
            {
                RenderMarkers(canvas, markers, overlayTransform, (float)dpiFactor);
            }

            // Render overlay path
            if (path is not null)
            {
                RenderPath(canvas, path, overlayTransform, (float)dpiFactor);
            }

            var imageBytes = SkiaMapRenderer.EncodeSurface(surface, parameters.Format);
            var contentType = SkiaMapRenderer.GetContentType(parameters.Format);

            stopwatch.Stop();
            StaticMapLog.Completed(logger, serviceId, totalFeatureCount, stopwatch.Elapsed.TotalMilliseconds);
            HonuaTelemetry.SetSuccess(activity, totalFeatureCount);
            HonuaTelemetry.CategorizeLatency(activity, stopwatch.Elapsed.TotalMilliseconds);

            var etagService = context.RequestServices.GetRequiredService<IETagService>();
            var response = ResponseCacheUtilities.CreateCachedResponse(imageBytes, contentType, etagService);
            return ResponseCacheUtilities.CreateResultFromCachedResponse(context, response, etagService);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        // Intentional catch-all: this is the request-handling boundary for static map
        // rendering; the failure is logged and mapped to a generic error response.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StaticMapLog.Failed(logger, serviceId, ex.Message, ex);
            return StandardErrorHelpers.CreateQueryFailure(context, ex, "Static map rendering failed.");
        }
    }

    // ----- Parsing helpers -----

    internal static bool TryParseCenterZoom(string? value, out double lon, out double lat, out int zoom)
    {
        lon = lat = 0;
        zoom = 0;

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var parts = value.Split(',');
        if (parts.Length != 3)
        {
            return false;
        }

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out lon) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lat) ||
            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out zoom) ||
            !double.IsFinite(lon) ||
            !double.IsFinite(lat))
        {
            return false;
        }

        if (lon < -180 || lon > 180 || lat < -90 || lat > 90 || zoom < 0 || zoom > MaxZoom)
        {
            return false;
        }

        return true;
    }

    private static bool TryParseBbox(string? value, out RenderExtent extent)
    {
        extent = default;
        var parsed = BoundingBoxOrdinates.Parse(value);
        if (!parsed.Succeeded || parsed.Ordinates.Length != 4)
        {
            return false;
        }

        var (xmin, ymin, xmax, ymax) = BoundingBoxOrdinates.Horizontal(parsed.Ordinates);
        if (xmin < -180.0 || xmin > 180.0 ||
            xmax < -180.0 || xmax > 180.0 ||
            ymin < -90.0 || ymin > 90.0 ||
            ymax < -90.0 || ymax > 90.0)
        {
            return false;
        }

        if (ymin >= ymax)
        {
            return false;
        }

        if (xmin >= xmax && !CoordinateTransformer.IsWrappedGeographicExtent(new SkiaMapRenderer.RenderExtent(xmin, ymin, xmax, ymax)))
        {
            return false;
        }

        extent = new RenderExtent(xmin, ymin, xmax, ymax);
        return true;
    }

    private static bool TryParseDimensions(HttpContext context, out int width, out int height, out string format)
    {
        width = DefaultWidth;
        height = DefaultHeight;
        format = "png";

        var dimensionsRaw = context.Request.RouteValues["dimensions"]?.ToString();
        var formatRaw = context.Request.RouteValues["format"]?.ToString();

        if (string.IsNullOrWhiteSpace(dimensionsRaw) || string.IsNullOrWhiteSpace(formatRaw))
        {
            return false;
        }

        format = formatRaw;

        var parts = dimensionsRaw.Split('x');
        if (parts.Length != 2)
        {
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out width) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out height))
        {
            return false;
        }

        return width >= MinDimension && height >= MinDimension;
    }

    private static int ParseDpiQueryParam(HttpContext context)
    {
        var dpiRaw = context.Request.Query["dpi"].FirstOrDefault();
        if (int.TryParse(dpiRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dpi) && IsSupportedDpi(dpi))
        {
            return dpi;
        }

        return DefaultDpi;
    }

    internal static bool TryParseMarkers(string? value, int maxMarkers, out MapMarker[] markers, out string? error)
    {
        markers = [];
        error = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var segments = value.Split('|');
        if (segments.Length > maxMarkers)
        {
            error = $"Too many markers ({segments.Length}). Maximum allowed: {maxMarkers}.";
            return false;
        }

        var result = new MapMarker[segments.Length];
        for (var i = 0; i < segments.Length; i++)
        {
            var parts = segments[i].Split(',');
            if (parts.Length < 2)
            {
                error = $"Invalid marker at index {i}. Expected format: lon,lat[,color].";
                return false;
            }

            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var mLon) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var mLat) ||
                !double.IsFinite(mLon) ||
                !double.IsFinite(mLat) ||
                mLon < -180 || mLon > 180 ||
                mLat < -90 || mLat > 90)
            {
                error = $"Invalid marker coordinates at index {i}.";
                return false;
            }

            var color = parts.Length > 2 ? parts[2] : "#FF0000";
            result[i] = new MapMarker(mLon, mLat, color);
        }

        markers = result;
        return true;
    }

    private static int CountMarkerSegments(string? value)
        => string.IsNullOrWhiteSpace(value) ? 0 : value.Split('|').Length;

    internal static bool TryParsePath(string? value, int maxVertices, out MapPath? path, out string? error)
    {
        path = null;
        error = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        // Format: color:width|lon1,lat1|lon2,lat2|...
        // or just: lon1,lat1|lon2,lat2|...
        var segments = value.Split('|');
        var startIndex = 0;
        var color = "#FF0000";
        var strokeWidth = 2f;

        // Check if first segment is style spec (contains ':')
        if (segments.Length > 0 && segments[0].Contains(':'))
        {
            var styleParts = segments[0].Split(':');
            if (styleParts.Length >= 1)
            {
                color = styleParts[0];
            }

            if (styleParts.Length >= 2)
            {
                if (!float.TryParse(styleParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sw) ||
                    sw is not (> 0f and <= MaxPathStrokeWidth))
                {
                    error = "Invalid path stroke width.";
                    return false;
                }

                strokeWidth = sw;
            }

            startIndex = 1;
        }

        var vertexCount = segments.Length - startIndex;
        if (vertexCount < 2)
        {
            error = "Path requires at least 2 vertices.";
            return false;
        }

        if (vertexCount > maxVertices)
        {
            error = $"Too many path vertices ({vertexCount}). Maximum allowed: {maxVertices}.";
            return false;
        }

        var vertices = new (double Lon, double Lat)[vertexCount];
        for (var i = startIndex; i < segments.Length; i++)
        {
            var parts = segments[i].Split(',');
            if (parts.Length != 2)
            {
                error = $"Invalid path vertex at index {i - startIndex}. Expected format: lon,lat.";
                return false;
            }

            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var pLon) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pLat) ||
                !double.IsFinite(pLon) ||
                !double.IsFinite(pLat) ||
                pLon < -180 || pLon > 180 ||
                pLat < -90 || pLat > 90)
            {
                error = $"Invalid path vertex coordinates at index {i - startIndex}.";
                return false;
            }

            vertices[i - startIndex] = (pLon, pLat);
        }

        path = new MapPath
        {
            Vertices = vertices,
            Color = color,
            StrokeWidth = strokeWidth
        };
        return true;
    }

    private static int CountPathVertices(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        var segments = value.Split('|');
        var startIndex = segments.Length > 0 && segments[0].Contains(':', StringComparison.Ordinal)
            ? 1
            : 0;
        return Math.Max(0, segments.Length - startIndex);
    }

    // ----- Coordinate helpers -----

    internal static RenderExtent CenterZoomToMercatorExtent(
        (double Lon, double Lat, int Zoom) center,
        (int Width, int Height) size)
    {
        var metersPerPixel = EarthCircumference / (256.0 * Math.Pow(2, center.Zoom));
        var (cx, cy) = CoordinateTransformer.LonLatToWebMercator(center.Lon, center.Lat);
        var halfW = size.Width / 2.0 * metersPerPixel;
        var halfH = size.Height / 2.0 * metersPerPixel;
        return new RenderExtent(cx - halfW, cy - halfH, cx + halfW, cy + halfH);
    }

    internal static RenderExtent CenterZoomToExtent(
        double lon, double lat, int zoom, int width, int height)
    {
        var mercator = CenterZoomToMercatorExtent((lon, lat, zoom), (width, height));

        // Clamp to the Web Mercator world bounds before inverse-projecting.
        var worldHalf = SpatialConstants.EarthRadius * Math.PI; // ≈ 20 037 508.34 m
        var minX = Math.Clamp(mercator.MinX, -worldHalf, worldHalf);
        var maxX = Math.Clamp(mercator.MaxX, -worldHalf, worldHalf);
        var minY = Math.Clamp(mercator.MinY, -worldHalf, worldHalf);
        var maxY = Math.Clamp(mercator.MaxY, -worldHalf, worldHalf);

        // Inverse-project corners back to geographic coordinates.
        var (minLon, minLat) = CoordinateTransformer.WebMercatorToLonLat(minX, minY);
        var (maxLon, maxLat) = CoordinateTransformer.WebMercatorToLonLat(maxX, maxY);

        // Guard against floating-point overshoot at the world boundary.
        return new RenderExtent(
            Math.Clamp(minLon, -180, 180),
            Math.Clamp(minLat, -SpatialConstants.WebMercatorMaxLatitude, SpatialConstants.WebMercatorMaxLatitude),
            Math.Clamp(maxLon, -180, 180),
            Math.Clamp(maxLat, -SpatialConstants.WebMercatorMaxLatitude, SpatialConstants.WebMercatorMaxLatitude));
    }

    // ----- Rendering helpers -----

    private static IEnumerable<StaticMapRenderLayer> ResolveAvailableLayers(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        HttpContext context)
    {
        foreach (var publication in snapshot.LayersServedThrough(
                     service, (MetadataV2ServiceProtocols.MapServer, TenantScopeHelpers.ResolveRequestTenantId(context))))
        {
            var resource = snapshot.ResolveResource(publication)!;
            var geometryType = resource.ReadGeometryType();
            if (geometryType is MetadataV2GeometryType.None)
            {
                continue;
            }

            var publicLayerId = publication.LayerIndex;
            var storageLayerId = snapshot.ResolveStorageLayerId(publication)
                ?? snapshot.ResolveStorageLayerId(resource);
            if (!publicLayerId.HasValue || !storageLayerId.HasValue)
            {
                continue;
            }

            yield return new StaticMapRenderLayer(resource, publicLayerId.Value, storageLayerId.Value, geometryType)
            {
                Source = new(service, publication, resource) { StorageLayerId = storageLayerId.Value, Snapshot = snapshot }
            };
        }
    }

    private static (StaticMapRenderLayer[] Layers, IResult? Error) ResolveLayers(
        string? layerParam,
        IReadOnlyList<StaticMapRenderLayer> availableLayers,
        ResourceAccessSet resourceAccess,
        HttpContext context)
    {
        var accessibleLayers = availableLayers
            .Where(layer => resourceAccess.IsAccessible(layer.Resource))
            .ToArray();

        if (string.IsNullOrWhiteSpace(layerParam))
        {
            // Default: accessible layers with default visibility
            return (accessibleLayers
                .Where(static layer => layer.Resource.Display?.DefaultVisibility ?? true)
                .ToArray(), null);
        }

        var requestedIds = new HashSet<int>();
        var tokens = layerParam.Split(',', StringSplitOptions.TrimEntries);
        if (tokens.Length == 0 || tokens.Any(string.IsNullOrWhiteSpace))
        {
            return (Array.Empty<StaticMapRenderLayer>(), StandardErrorHelpers.CreateBadRequest(context, "Invalid layers parameter."));
        }
        foreach (var segment in tokens)
        {
            if (int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                requestedIds.Add(id);
                continue;
            }

            return (Array.Empty<StaticMapRenderLayer>(), StandardErrorHelpers.CreateBadRequest(context, $"Invalid layers parameter '{layerParam}'."));
        }

        var accessibleLayerIds = accessibleLayers.Select(static layer => layer.PublicLayerId).ToHashSet();
        if (requestedIds.Any(id => !accessibleLayerIds.Contains(id)))
        {
            return (Array.Empty<StaticMapRenderLayer>(), StandardErrorHelpers.CreateBadRequest(
                context,
                "layers parameter references an invalid or inaccessible layer."));
        }

        return (accessibleLayers
            .Where(layer => requestedIds.Contains(layer.PublicLayerId))
            .ToArray(), null);
    }

    private static SpatialFilter CreateBboxSpatialFilter(RenderExtent extent)
    {
        return SpatialFilterHelpers.CreateBboxSpatialFilter(
            extent.MinX, extent.MinY, extent.MaxX, extent.MaxY, 4326);
    }

    internal static async Task<(SqlFragment? Filter, string? Error)> BuildFilterSqlAsync(
        string? filterExpression, StaticMapRenderLayer layer, HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(filterExpression))
        {
            return (null, null);
        }

        var filterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var parseResult = filterService.Parse(FilterLanguage.Cql2Text, filterExpression);
        if (!parseResult.IsSuccess)
        {
            return (null, parseResult.ErrorMessage ?? "Invalid filter expression.");
        }

        var visibleResource = (await CallerVisibleSchema.HideMaskedFieldsAsync(
                context, layer.Resource, context.RequestAborted).ConfigureAwait(false))
            .WithoutHiddenSchemaFields();

        var result = filterService.Translate(parseResult.Expression, visibleResource);
        if (!result.IsSuccess)
        {
            return (null, result.ErrorMessage ?? "Invalid filter expression.");
        }

        return (result.SqlFilter, null);
    }

    internal readonly record struct StaticMapRenderLayer(
        MetadataV2Object Resource,
        int PublicLayerId,
        int StorageLayerId,
        MetadataV2GeometryType GeometryType)
    {
        public required MetadataV2ServiceLayerTriple Source { get; init; }
    }

    private static void RenderMarkers(
        SKCanvas canvas,
        MapMarker[] markers,
        Func<double, double, SKPoint> transform,
        float dpiFactor)
    {
        var radius = 6f * dpiFactor;
        var strokeWidth = 2f * dpiFactor;

        foreach (var marker in markers)
        {
            var point = transform(marker.Lon, marker.Lat);

            var fillColor = TryParseSkColor(marker.Color) ?? SKColors.Red;

            using var fillPaint = new SKPaint
            {
                Style = SKPaintStyle.Fill,
                Color = fillColor,
                IsAntialias = true
            };
            canvas.DrawCircle(point, radius, fillPaint);

            using var strokePaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = SKColors.White,
                StrokeWidth = strokeWidth,
                IsAntialias = true
            };
            canvas.DrawCircle(point, radius, strokePaint);
        }
    }

    private static void RenderPath(
        SKCanvas canvas,
        MapPath path,
        Func<double, double, SKPoint> transform,
        float dpiFactor)
    {
        if (path.Vertices.Length < 2)
        {
            return;
        }

        var strokeColor = TryParseSkColor(path.Color) ?? SKColors.Red;

        using var paint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = strokeColor,
            StrokeWidth = path.StrokeWidth * dpiFactor,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };

        using var skPath = new SKPath();
        var first = transform(path.Vertices[0].Lon, path.Vertices[0].Lat);
        skPath.MoveTo(first);

        for (var i = 1; i < path.Vertices.Length; i++)
        {
            var pt = transform(path.Vertices[i].Lon, path.Vertices[i].Lat);
            skPath.LineTo(pt);
        }

        canvas.DrawPath(skPath, paint);
    }

    // ----- Utility helpers -----

    private static string NormalizeFormat(string format)
    {
        var lower = format.ToLowerInvariant();
        return lower switch
        {
            "jpg" => "jpeg",
            _ => lower
        };
    }

    private static bool IsSupportedFormat(string format)
        => format is "png" or "jpeg" or "webp";

    private static bool IsSupportedDpi(int dpi)
        => dpi is 72 or 150 or 300;

    private static SKColor? TryParseSkColor(string colorStr)
    {
        if (string.IsNullOrWhiteSpace(colorStr))
        {
            return null;
        }

        if (SKColor.TryParse(colorStr, out var color))
        {
            return color;
        }

        // Try with # prefix
        if (!colorStr.StartsWith('#') && SKColor.TryParse("#" + colorStr, out color))
        {
            return color;
        }

        return null;
    }
}
