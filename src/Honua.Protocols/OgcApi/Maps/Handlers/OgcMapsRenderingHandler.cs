// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Maps;
using Honua.Protocols.Ogc.Api.Maps.Models;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.Ogc.Api.Maps.Handlers;

internal sealed class OgcMapsRenderingHandler
{
    private const string OgcApiMapsProtocol = "OGC-API-Maps";
    private const int DefaultImageDimension = 256;
    private const int MaxImageDimension = 4096;
    private const int DefaultBboxCrsSrid = 4326;
    private static readonly Regex _backgroundColorPattern = new("^0x[0-9A-Fa-f]{6}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, RasterFormat> _acceptMediaTypeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = RasterFormat.PNG,
        ["image/jpeg"] = RasterFormat.JPEG,
        ["image/tiff"] = RasterFormat.TIFF
    };

    private static readonly string[] _supportedImageMediaTypes =
    [
        "image/png",
        "image/jpeg",
        "image/tiff"
    ];

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterMapRenderer _mapRenderer;
    private readonly IOgcStyleProjection _styleProjection;
    private readonly ILogger<OgcMapsRenderingHandler> _logger;

    public OgcMapsRenderingHandler(
        IMetadataV2GraphProvider graphProvider,
        IRasterMapRenderer mapRenderer,
        IOgcStyleProjection styleProjection,
        ILogger<OgcMapsRenderingHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _mapRenderer = mapRenderer ?? throw new ArgumentNullException(nameof(mapRenderer));
        _styleProjection = styleProjection ?? throw new ArgumentNullException(nameof(styleProjection));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> RenderCollectionMapAsync(
        int layerId,
        OgcMapRequest request,
        HttpContext? context = null,
        CancellationToken cancellationToken = default)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "render",
            HonuaTelemetry.Protocols.OgcMaps,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "render-collection-map");

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var (collection, accessError) = await OgcMapsResourceResolver.ResolveAuthorizedCollectionAsync(
                snapshot, (layerId, context, _logger), cancellationToken).ConfigureAwait(false);
            if (accessError is not null)
            {
                return accessError;
            }
            var (resource, service) = collection!;

            var (renderRequest, requestError) = await PrepareCollectionRenderRequestAsync(
                (request, resource, layerId), context, cancellationToken).ConfigureAwait(false);
            if (renderRequest is null)
            {
                return requestError!;
            }

            var editionError = RequireProEditionForDatetime(context, renderRequest.Value);
            if (editionError != null)
            {
                return editionError;
            }

            var (temporalFilters, temporalError) = CreateVectorTemporalFilters(
                request.Datetime,
                [(layerId, resource)]);
            if (temporalError is not null)
            {
                return CreateBadRequestResult(context, temporalError);
            }

            OgcMapsLog.CollectionMapRenderStarted(_logger, layerId, renderRequest.Value.Width, renderRequest.Value.Height);

            // Flow the handler-resolved resource identity into the renderer so it does not
            // re-resolve the layer through the first-wins storage-layer index, which would
            // pick the wrong (e.g. raster) resource for a colliding StorageLayerId.
            var mapRenderRequest = renderRequest.Value with
            {
                ResolvedLayers = new[] { CreateResolvedLayer(snapshot, (layerId, resource, service), context) },
                TemporalFiltersByResourceId = temporalFilters
            };

            var (renderLease, capacityError) = await TryAcquireMapRenderLeaseAsync(
                context, (renderRequest.Value.Width, renderRequest.Value.Height), cancellationToken).ConfigureAwait(false);
            if (capacityError is not null)
            {
                return capacityError;
            }
            await using var _ = renderLease;

            var result = await _mapRenderer.RenderCollectionMapAsync(layerId, mapRenderRequest, cancellationToken);
            if (result.Data.Length == 0)
            {
                OgcMapsLog.NoMapDataFound(_logger, layerId);
                return CreateNotFoundResult(context, $"No map data found for collection {layerId}");
            }

            OgcMapsLog.CollectionMapRenderCompleted(_logger, layerId, result.Data.Length);
            scope.SetSuccess(1);

            return CreateMapFileResult(context, result, (renderRequest.Value, request.Crs));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcMapsLog.CollectionMapRenderFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return CreateErrorResult(context, ex, "An error occurred while rendering the collection map.");
        }
    }

    public async Task<IResult> RenderDatasetMapAsync(
        int[] layerIds,
        OgcMapRequest request,
        HttpContext? context = null,
        CancellationToken cancellationToken = default)
    {
        if (layerIds.Length > OgcMapsLimits.MaxCollectionsPerDatasetMapRequest)
        {
            return CreateBadRequestResult(
                context,
                $"A maximum of {OgcMapsLimits.MaxCollectionsPerDatasetMapRequest} collections can be requested at once.");
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "render",
            HonuaTelemetry.Protocols.OgcMaps,
            string.Join(",", layerIds));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "render-dataset-map");

        var resolvedLayerCount = layerIds.Length;
        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var requiresAuth = false;
            var hasDeniedEnabledLayer = false;

            // Resolve dataset entries (storage layer id + V2 resource + service) from explicit
            // selection or all accessible V2 resources that expose OGC API Maps.
            var entries = new List<(int LayerId, MetadataV2Object Resource, MetadataV2Service? Service)>();
            int[] resolvedLayerIds;

            if (layerIds.Length == 0)
            {
                // Dataset discovery and dataset rendering enumerate through the same shared
                // helper so /ogc/maps describes exactly what /ogc/maps/map renders.
                var allEntries = OgcMapsResourceResolver.EnumerateDatasetEntries(snapshot, _logger, context is null ? null : TenantScopeHelpers.ResolveRequestTenantId(context));
                if (allEntries.Count == 0)
                {
                    return CreateNotFoundResult(context, "No collections available for dataset map rendering.");
                }

                if (context is not null)
                {
                    var sawEnabledLayer = false;
                    foreach (var entry in allEntries.OrderBy(e => e.LayerId))
                    {
                        if (!IsOgcApiMapsEnabled(entry.Service))
                        {
                            continue;
                        }

                        sawEnabledLayer = true;
                        // A foreign-tenant layer is not part of this dataset. Skipping it
                        // silently keeps the response from turning into 401/403 merely
                        // because another tenant published a Maps layer.
                        if (!TenantScopeHelpers.IsTenantVisible(context, entry.Resource, entry.Service))
                        {
                            continue;
                        }

                        var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
                            context,
                            entry.Resource,
                            entry.Service,
                            AuthorizationOperation.Query,
                            cancellationToken).ConfigureAwait(false);

                        if (decision.IsAllowed)
                        {
                            entries.Add(entry);
                            if (entries.Count > OgcMapsLimits.MaxCollectionsPerDatasetMapRequest)
                            {
                                return CreateBadRequestResult(
                                    context,
                                    $"A maximum of {OgcMapsLimits.MaxCollectionsPerDatasetMapRequest} collections can be rendered in a dataset map request. " +
                                    "Specify the collections parameter to narrow the request.");
                            }
                        }
                        else
                        {
                            hasDeniedEnabledLayer = true;
                            if (decision.RequiresAuthentication)
                            {
                                requiresAuth = true;
                            }
                        }
                    }

                    if (!sawEnabledLayer)
                    {
                        return CreateNotFoundResult(context, "No collections available for dataset map rendering.");
                    }
                }
                else
                {
                    if (allEntries.Count > OgcMapsLimits.MaxCollectionsPerDatasetMapRequest)
                    {
                        return CreateBadRequestResult(
                            context,
                            $"A maximum of {OgcMapsLimits.MaxCollectionsPerDatasetMapRequest} collections can be rendered in a dataset map request. " +
                            "Specify the collections parameter to narrow the request.");
                    }

                    entries.AddRange(allEntries.OrderBy(e => e.LayerId).Where(entry => IsOgcApiMapsEnabled(entry.Service)));
                }

                if (entries.Count == 0)
                {
                    if (context is not null && hasDeniedEnabledLayer)
                    {
                        return requiresAuth
                            ? StandardErrorHelpers.CreateUnauthorized(context, AccessPolicyHelpers.AuthRequiredMessage)
                            : StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
                    }

                    return CreateNotFoundResult(context, "No collections available for dataset map rendering.");
                }

                if (entries.Count > OgcMapsLimits.MaxCollectionsPerDatasetMapRequest)
                {
                    return CreateBadRequestResult(
                        context,
                        $"A maximum of {OgcMapsLimits.MaxCollectionsPerDatasetMapRequest} collections can be rendered in a dataset map request.");
                }

                resolvedLayerIds = entries.Select(e => e.LayerId).ToArray();
            }
            else
            {
                foreach (var layerId in layerIds)
                {
                    var (collection, accessError) = await OgcMapsResourceResolver.ResolveAuthorizedCollectionAsync(
                        snapshot, (layerId, context, _logger), cancellationToken).ConfigureAwait(false);
                    if (accessError is not null)
                    {
                        return accessError;
                    }
                    var (resource, service) = collection!;

                    entries.Add((layerId, resource, service));
                }

                resolvedLayerIds = layerIds;
            }

            resolvedLayerCount = resolvedLayerIds.Length;
            scope.WithTag("layer_count", resolvedLayerCount);

            var defaultExtentResource = entries[0].Resource;
            var defaultExtentLayerId = entries[0].LayerId;

            // The default dataset viewport is only the fallback for a caller who did
            // not supply one, so an explicit bbox must not pay for it - nor be refused by it.
            // When it IS needed, combine through the canonical transform service and answer
            // an untransformable dataset with an actionable 400 instead of an unmapped 500.
            FeatureExtent? datasetExtent = null;
            if (string.IsNullOrEmpty(request.Bbox))
            {
                var (combinedExtent, transformUnavailable) = await OgcMapsResourceResolver.BuildDatasetExtentAsync(
                    entries.Select(entry => entry.Resource),
                    context?.RequestServices.GetService<ICoordinateTransformService>(),
                    cancellationToken,
                    snapshot).ConfigureAwait(false);
                if (transformUnavailable)
                {
                    return CreateBadRequestResult(
                        context,
                        "The collections in this dataset declare bounds in coordinate reference systems that cannot be combined into a single default viewport. Supply an explicit bbox.");
                }

                datasetExtent = combinedExtent;
            }

            if (ValidateAcceptFormat(request, context) is { } formatError)
            {
                return formatError;
            }

            var (renderRequest, validationError) = CreateMapRenderRequest(
                request,
                defaultExtentResource,
                defaultExtentLayerId,
                context,
                datasetExtentOverride: datasetExtent);
            if (renderRequest == null)
            {
                OgcMapsLog.InvalidMapParameters(_logger, 0, validationError!);
                return CreateBadRequestResult(context, validationError!);
            }

            var parsedRenderRequest = renderRequest.Value;
            (renderRequest, validationError) = await NormalizeBoundingBoxForOutputCrsAsync(
                parsedRenderRequest,
                context,
                cancellationToken).ConfigureAwait(false);
            if (renderRequest == null)
            {
                OgcMapsLog.InvalidMapParameters(_logger, 0, validationError!);
                return CreateBadRequestResult(context, validationError!);
            }

            var editionError = RequireProEditionForDatetime(context, renderRequest.Value);
            if (editionError != null)
            {
                return editionError;
            }

            var (temporalFilters, temporalError) = CreateVectorTemporalFilters(
                request.Datetime,
                entries.Select(entry => (entry.LayerId, entry.Resource)));
            if (temporalError is not null)
            {
                return CreateBadRequestResult(context, temporalError);
            }

            OgcMapsLog.DatasetMapRenderStarted(_logger, resolvedLayerCount, renderRequest.Value.Width, renderRequest.Value.Height);

            // Flow the handler-resolved resource identities into the renderer so it does not
            // re-resolve each layer through the first-wins storage-layer index.
            var datasetRenderRequest = renderRequest.Value with
            {
                ResolvedLayers = entries.Select(e => CreateResolvedLayer(snapshot, (e.LayerId, e.Resource, e.Service), context)).ToArray(),
                TemporalFiltersByResourceId = temporalFilters
            };

            var (renderLease, capacityError) = await TryAcquireMapRenderLeaseAsync(
                context, (renderRequest.Value.Width, renderRequest.Value.Height), cancellationToken).ConfigureAwait(false);
            if (capacityError is not null)
            {
                return capacityError;
            }
            await using var _ = renderLease;

            var result = await _mapRenderer.RenderDatasetMapAsync(resolvedLayerIds, datasetRenderRequest, cancellationToken);
            if (result.Data.Length == 0)
            {
                OgcMapsLog.NoDatasetMapDataFound(_logger, resolvedLayerCount);
                return CreateNotFoundResult(context, "No map data found for dataset");
            }

            OgcMapsLog.DatasetMapRenderCompleted(_logger, resolvedLayerCount, result.Data.Length);
            scope.SetSuccess(resolvedLayerCount);

            return CreateMapFileResult(context, result, (renderRequest.Value, request.Crs));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcMapsLog.DatasetMapRenderFailed(_logger, ex, resolvedLayerCount);
            scope.RecordException(ex);
            return CreateErrorResult(context, ex, "An error occurred while rendering the dataset map.");
        }
    }

    private static async Task<(RasterAdmissionLeaseScope? Lease, IResult? Error)> TryAcquireMapRenderLeaseAsync(
        HttpContext? context,
        (int Width, int Height) dimensions,
        CancellationToken cancellationToken)
    {
        if (context is null)
        {
            return (null, null);
        }

        var (heavyLease, heavyError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireAsync(context, "ogc-maps.render", cancellationToken)
            .ConfigureAwait(false);
        if (heavyError is not null)
        {
            return (null, heavyError);
        }

        var limiter = context.RequestServices.GetService<RasterRenderCapacityLimiter>();
        var scope = await RasterAdmissionLeaseScope.TryCombineWithRenderLimiterAsync(
                (limiter, null, heavyLease),
                dimensions,
                cancellationToken)
            .ConfigureAwait(false);
        return scope is not null
            ? (scope, null)
            : (null, StandardErrorHelpers.CreateServiceUnavailable(
                context,
                RasterRenderCapacityLimiter.CapacityExceededMessage,
                RasterRenderCapacityLimiter.RetryAfterSeconds));
    }

    private static ResolvedMapLayer CreateResolvedLayer(
        MetadataV2GraphSnapshot snapshot,
        (int LayerId, MetadataV2Object Resource, MetadataV2Service? Service) layer,
        HttpContext? context)
        => new(layer.LayerId, layer.Resource.Metadata.Id)
        {
            Source = OgcMapsResourceResolver.ResolveRenderSource(
                snapshot,
                layer,
                context is null ? null : TenantScopeHelpers.ResolveRequestTenantId(context))
        };

    private static bool IsOgcApiMapsEnabled(MetadataV2Service? service)
        => OgcMapsResourceResolver.IsProtocolEnabled(service, OgcApiMapsProtocol);

    public async Task<IResult> RenderStyledMapAsync(
        int layerId,
        string styleId,
        OgcMapRequest request,
        HttpContext? context = null,
        CancellationToken cancellationToken = default)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "render",
            HonuaTelemetry.Protocols.OgcMaps,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "render-styled-map")
             .WithTag("style_id", styleId);

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var (collection, accessError) = await OgcMapsResourceResolver.ResolveAuthorizedCollectionAsync(
                snapshot, (layerId, context, _logger), cancellationToken).ConfigureAwait(false);
            if (accessError is not null)
            {
                return accessError;
            }
            var (resource, service) = collection!;

            var styleMayBeAssociated =
                string.Equals(resource.Metadata.Name, styleId, StringComparison.Ordinal) ||
                IsStyleAssociatedWithResource(snapshot, resource, styleId);
            if (!styleMayBeAssociated)
            {
                return CreateNotFoundResult(context, $"Style '{styleId}' is not associated with collection {layerId}");
            }

            var stylesheet = await _styleProjection
                .GetAssociatedStylesheetAsync(
                    resource.Metadata.Id,
                    styleId,
                    OgcStyleEncoding.MapboxStyle,
                    cancellationToken)
                .ConfigureAwait(false);
            if (stylesheet is null)
            {
                return CreateNotFoundResult(context, $"Style '{styleId}' is not associated with collection {layerId}");
            }

            var (renderRequest, requestError) = await PrepareCollectionRenderRequestAsync(
                (request, resource, layerId), context, cancellationToken).ConfigureAwait(false);
            if (renderRequest is null)
            {
                return requestError!;
            }

            var editionError = RequireProEditionForDatetime(context, renderRequest.Value);
            if (editionError != null)
            {
                return editionError;
            }

            var (temporalFilters, temporalError) = CreateVectorTemporalFilters(
                request.Datetime,
                [(layerId, resource)]);
            if (temporalError is not null)
            {
                return CreateBadRequestResult(context, temporalError);
            }

            var styledRequest = renderRequest.Value with
            {
                TemporalFiltersByResourceId = temporalFilters
            };

            OgcMapsLog.StyledMapRenderStarted(_logger, layerId, styleId, styledRequest.Width, styledRequest.Height);

            // Renderer dispatch (ADR-0048): vector collections render through the shared
            // Skia pipeline with an explicit styleId-resolved MapLibre style (the same path
            // WMS GetMap / MapServer export use). Raster coverages keep the raster-only
            // renderer, which reports an honest 501 for styled requests.
            if (ResourceHasGeometry(resource))
            {
                return await RenderStyledVectorMapAsync(
                    CreateResolvedLayer(snapshot, (layerId, resource, service), context),
                    styleId,
                    resource,
                    service,
                    stylesheet.Content,
                    (styledRequest, request.Crs),
                    context,
                    scope,
                    cancellationToken).ConfigureAwait(false);
            }

            // Render the styled map (raster path). Flow the handler-resolved resource
            // identity so the renderer does not re-resolve the layer first-wins.
            var styledRenderRequest = styledRequest with
            {
                ResolvedLayers = new[] { CreateResolvedLayer(snapshot, (layerId, resource, service), context) }
            };
            var result = await _mapRenderer.RenderStyledMapAsync(layerId, styleId, styledRenderRequest, cancellationToken);
            if (result.Data.Length == 0)
            {
                OgcMapsLog.NoMapDataFound(_logger, layerId);
                return CreateNotFoundResult(context, $"No map data found for collection {layerId}");
            }

            OgcMapsLog.StyledMapRenderCompleted(_logger, layerId, styleId, result.Data.Length);
            scope.SetSuccess(1);

            return CreateMapFileResult(context, result, (styledRequest, request.Crs));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NotSupportedException ex)
        {
            OgcMapsLog.StyledMapRenderFailed(_logger, ex, layerId, styleId);
            scope.RecordException(ex);
            return Results.Problem(
                title: "Styled maps are not currently supported for raster collections.",
                detail: "Styled map rendering is not available for this collection type.",
                statusCode: StatusCodes.Status501NotImplemented);
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcMapsLog.StyledMapRenderFailed(_logger, ex, layerId, styleId);
            scope.RecordException(ex);
            return CreateErrorResult(context, ex, "An error occurred while rendering the styled map.");
        }
    }

    private async Task<IResult> RenderStyledVectorMapAsync(
        ResolvedMapLayer layer,
        string styleId,
        MetadataV2Object resource,
        MetadataV2Service? service,
        string mapLibreStyleJson,
        (MapRenderRequest Request, string? Crs) rendering,
        HttpContext? context,
        HonuaTelemetryScope scope,
        CancellationToken cancellationToken)
    {
        var layerId = layer.LayerId;
        var renderRequest = rendering.Request;
        // The Skia pipeline resolves request-scoped services (feature reader, capacity
        // limiter, coordinate transform) from the HTTP context, so styled vector rendering
        // requires a live request. Without one we surface the same honest 501 as raster.
        if (context is null)
        {
            return Results.Problem(
                title: "Styled vector map rendering requires an active request context.",
                statusCode: StatusCodes.Status501NotImplemented);
        }

        // The styled-vector renderer is Skia-based and has no GeoTIFF encoder; TIFF output is
        // only produced by the GDAL raster-coverage pipeline. Rather than silently emit PNG
        // bytes mislabeled as image/tiff, reject the format honestly so the returned
        // bytes always match the Content-Type.
        if (renderRequest.Format == RasterFormat.TIFF)
        {
            return CreateBadRequestResult(
                context,
                "Format 'tiff' is not supported for styled vector collections. Supported formats: png, jpeg.");
        }

        var geometryType = resource.ReadGeometryType();
        var serviceSrid = service?.SpatialReference?.ResolveSrid()
            ?? resource.ReadSrid()
            ?? DefaultBboxCrsSrid;
        var requestSrid = renderRequest.Crs ?? renderRequest.BoundingBoxCrs ?? DefaultBboxCrsSrid;
        var requestExtent = new SkiaMapRenderer.RenderExtent(
            renderRequest.BoundingBox[0],
            renderRequest.BoundingBox[1],
            renderRequest.BoundingBox[2],
            renderRequest.BoundingBox[3]);
        // TIFF is rejected above (the Skia vector renderer has no GeoTIFF encoder), so only
        // JPEG/PNG can reach this point.
        var format = renderRequest.Format == RasterFormat.JPEG ? "jpeg" : "png";

        var renderResult = await RasterMapRenderingPipeline.RenderVectorCollectionAsync(
            context,
            new RasterMapRenderingPipeline.VectorCollectionLayer(layerId, layer.Source),
            geometryType,
            serviceSrid,
            mapLibreStyleJson,
            requestExtent,
            requestSrid,
            renderRequest.Width,
            renderRequest.Height,
            format,
            renderRequest.Transparent,
            RasterMapRenderingPipeline.ResolveBackgroundColor(renderRequest.BackgroundColor),
            temporalFilter: renderRequest.TemporalFiltersByResourceId is not null &&
                renderRequest.TemporalFiltersByResourceId.TryGetValue(resource.Metadata.Id, out var temporalFilter)
                    ? temporalFilter
                    : null,
            cancellationToken).ConfigureAwait(false);

        if (!renderResult.IsSuccess)
        {
            return renderResult.Error!;
        }

        OgcMapsLog.StyledMapRenderCompleted(_logger, layerId, styleId, renderResult.ImageBytes.Length);
        scope.SetSuccess(renderResult.FeatureCount);

        var result = new RasterResult
        {
            Data = renderResult.ImageBytes,
            ContentType = renderRequest.Format.ToContentType(),
            Width = renderRequest.Width,
            Height = renderRequest.Height,
            Srid = requestSrid,
            Extent = new RasterExtent
            {
                XMin = requestExtent.MinX,
                YMin = requestExtent.MinY,
                XMax = requestExtent.MaxX,
                YMax = requestExtent.MaxY,
                Srid = requestSrid
            }
        };

        return CreateMapFileResult(context, result, rendering);
    }

    private static bool ResourceHasGeometry(MetadataV2Object resource)
    {
        if (resource.ReadGeometryType() != MetadataV2GeometryType.None)
        {
            return true;
        }

        // V2 graphs that don't fill in the typed Spatial slot still surface geometry through
        // the schema (Geometry/Geography field). Match the WMS/WMTS V2 ports — both treat
        // such a layer as renderable.
        return resource.FindPrimaryGeometryField() is not null;
    }

    internal static bool IsStyleAssociatedWithResource(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        string styleId)
        => resource.StyleResourceIds.Any(styleResourceId =>
            snapshot.Index.ResourcesById.TryGetValue(styleResourceId, out var styleResource) &&
            styleResource.Type == MetadataV2ObjectType.Style &&
            string.Equals(styleResource.Metadata.Name, styleId, StringComparison.Ordinal));

    private static IResult? ValidateAcceptFormat(OgcMapRequest request, HttpContext? context)
    {
        if (!string.IsNullOrWhiteSpace(request.F) || ResolveOutputFormat(request.F, context) is not null)
        {
            return null;
        }

        const string message = "No supported image format matches the Accept header. Supported formats: png, jpeg, tiff.";
        return context is not null
            ? StandardErrorHelpers.CreateNotAcceptable(context, message)
            : Results.Problem(message, statusCode: StatusCodes.Status406NotAcceptable);
    }

    private static IResult CreateBadRequestResult(HttpContext? context, string message)
        => context is not null
            ? StandardErrorHelpers.CreateBadRequest(context, message)
            : Results.BadRequest(message);

    private static async Task<(MapRenderRequest? Request, string? Error)> NormalizeBoundingBoxForOutputCrsAsync(
        MapRenderRequest request,
        HttpContext? context,
        CancellationToken cancellationToken)
    {
        if (!request.Crs.HasValue ||
            !request.BoundingBoxCrs.HasValue ||
            request.Crs.Value == request.BoundingBoxCrs.Value)
        {
            return (request, null);
        }

        var sourceSrid = request.BoundingBoxCrs.Value;
        var outputSrid = request.Crs.Value;
        var sourceExtent = new SkiaMapRenderer.RenderExtent(
            request.BoundingBox[0],
            request.BoundingBox[1],
            request.BoundingBox[2],
            request.BoundingBox[3]);

        SkiaMapRenderer.RenderExtent outputExtent;
        if (context is not null)
        {
            var transform = await RasterMapRenderingPipeline.TryTransformExtentAsync(
                context,
                sourceExtent,
                sourceSrid,
                outputSrid,
                cancellationToken).ConfigureAwait(false);
            if (!transform.IsSuccess)
            {
                return (null, transform.Error ?? "The bbox could not be transformed to the requested output CRS.");
            }

            outputExtent = transform.Extent;
        }
        else
        {
            try
            {
                outputExtent = CoordinateTransformer.TransformExtent(sourceExtent, sourceSrid, outputSrid);
            }
            catch (NotSupportedException)
            {
                return (null, "The bbox could not be transformed to the requested output CRS.");
            }
        }

        return (request with
        {
            BoundingBox = [outputExtent.MinX, outputExtent.MinY, outputExtent.MaxX, outputExtent.MaxY],
            BoundingBoxCrs = outputSrid
        }, null);
    }

    private static (IReadOnlyDictionary<string, TemporalFilter>? Filters, string? Error) CreateVectorTemporalFilters(
        string? datetime,
        IEnumerable<(int LayerId, MetadataV2Object Resource)> layers)
    {
        if (string.IsNullOrWhiteSpace(datetime))
        {
            return (null, null);
        }

        var filters = new Dictionary<string, TemporalFilter>(StringComparer.Ordinal);
        foreach (var (layerId, resource) in layers)
        {
            if (!ResourceHasGeometry(resource))
            {
                continue;
            }

            if (!OgcTemporalFilterParser.TryParse(datetime, resource, out var temporalFilter, out var errorMessage))
            {
                return (null,
                    $"Collection {layerId} cannot satisfy the requested datetime filter. " +
                    (errorMessage ?? "Invalid datetime parameter."));
            }

            if (temporalFilter.HasValue)
            {
                filters[resource.Metadata.Id] = temporalFilter.Value;
            }
        }

        return (filters.Count == 0 ? null : filters, null);
    }

    private static IResult? RequireProEditionForDatetime(HttpContext? context, MapRenderRequest renderRequest)
    {
        if (context == null || (!renderRequest.DateTime.HasValue && !renderRequest.DateTimeFrom.HasValue))
        {
            return null;
        }

        return LicenseGate.RequireEntitlement(
            context,
            "raster.temporal-mosaic",
            "Temporal raster mosaic");
    }

    private static IResult CreateNotFoundResult(HttpContext? context, string message)
        => context is not null
            ? StandardErrorHelpers.CreateNotFound(context, message)
            : Results.NotFound();

    private static IResult CreateErrorResult(HttpContext? context, Exception exception, string message)
        => context is not null
            ? StandardErrorHelpers.CreateReadFailure(context, exception, message)
            : Results.Problem(message, statusCode: 500);

    private static IResult CreateMapFileResult(
        HttpContext? context, RasterResult result, (MapRenderRequest Request, string? Crs) rendering)
    {
        var renderRequest = rendering.Request;
        if (context is not null)
        {
            string? contentBboxHeader = null;
            int? bboxSrid = null;
            if (result.Extent.HasValue)
            {
                contentBboxHeader = FormatContentBboxHeader(result.Extent.Value);
                bboxSrid = result.Extent.Value.Srid ?? result.Srid ?? renderRequest.Crs ?? renderRequest.BoundingBoxCrs;
            }
            else if (renderRequest.BoundingBox.Length == 4)
            {
                contentBboxHeader = FormatContentBboxHeader(renderRequest.BoundingBox);
                bboxSrid = renderRequest.BoundingBoxCrs ?? renderRequest.Crs ?? result.Srid;
            }

            var spatialHeaders = ResolveSpatialHeaders(rendering.Crs, bboxSrid, contentBboxHeader);
            contentBboxHeader = spatialHeaders.Bbox;
            var contentCrsHeader = spatialHeaders.Crs;
            if (contentBboxHeader is not null)
            {
                context.Response.Headers["Content-Bbox"] = contentBboxHeader;
            }
            if (contentCrsHeader != null)
            {
                context.Response.Headers["Content-Crs"] = contentCrsHeader;
            }

            // Add self/alternate Link headers per RFC 8288 for format discovery
            AppendLinkHeaders(context, result.ContentType);
        }

        return EncodedRasterResults.File(result.Data, result.ContentType);
    }

    private static (string? Crs, string? Bbox) ResolveSpatialHeaders(string? requestedCrs, int? bboxSrid, string? bbox)
    {
        var crs = FormatContentCrsHeader(bboxSrid);
        if (SpatialReferenceHelpers.TryParseCrsDefinition(requestedCrs, out var outputCrs) &&
            (bboxSrid is null or <= 0 || outputCrs.Srid == bboxSrid))
        {
            crs = $"<{outputCrs.Uri}>";
            if (bbox is not null && outputCrs.AxisOrder == AxisOrder.NorthEast)
            {
                var coordinates = bbox.Split(',');
                bbox = $"{coordinates[1]},{coordinates[0]},{coordinates[3]},{coordinates[2]}";
            }
        }
        return (crs, bbox);
    }

    private static void AppendLinkHeaders(HttpContext context, string currentContentType)
    {
        var requestPath = context.Request.Path + context.Request.QueryString;
        context.Response.Headers.Append("Link", $"<{requestPath}>; rel=\"self\"; type=\"{currentContentType}\"");

        foreach (var (mediaType, _) in _acceptMediaTypeMap)
        {
            if (!string.Equals(mediaType, currentContentType, StringComparison.OrdinalIgnoreCase))
            {
                var altPath = ReplaceFormatInPath(context, mediaType);
                context.Response.Headers.Append("Link", $"<{altPath}>; rel=\"alternate\"; type=\"{mediaType}\"");
            }
        }
    }

    private static string ReplaceFormatInPath(HttpContext context, string mediaType)
    {
        var shortName = mediaType switch
        {
            "image/png" => "png",
            "image/jpeg" => "jpeg",
            "image/tiff" => "tiff",
            _ => "png"
        };

        var query = context.Request.Query;
        var parts = new List<string>();
        foreach (var kvp in query)
        {
            if (string.Equals(kvp.Key, "f", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            parts.Add($"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value.ToString())}");
        }

        parts.Add($"f={shortName}");
        return $"{context.Request.Path}?{string.Join("&", parts)}";
    }

    private static string? FormatContentCrsHeader(int? srid)
    {
        if (srid is null or <= 0)
        {
            return null;
        }

        if (srid == SpatialReference.WGS84.Wkid)
        {
            return "<http://www.opengis.net/def/crs/OGC/1.3/CRS84>";
        }

        return FormattableString.Invariant($"<http://www.opengis.net/def/crs/EPSG/0/{srid.Value}>");
    }

    private static string FormatContentBboxHeader(RasterExtent extent)
        => FormattableString.Invariant($"{extent.XMin},{extent.YMin},{extent.XMax},{extent.YMax}");

    private static string FormatContentBboxHeader(double[] bbox)
        => FormattableString.Invariant($"{bbox[0]},{bbox[1]},{bbox[2]},{bbox[3]}");

    internal static RasterFormat? ResolveOutputFormat(string? fParam, HttpContext? context)
    {
        // f query parameter takes precedence when explicitly provided
        if (!string.IsNullOrWhiteSpace(fParam))
        {
            return fParam.Trim().ToLowerInvariant() switch
            {
                "png" => RasterFormat.PNG,
                "jpeg" or "jpg" => RasterFormat.JPEG,
                "tiff" or "tif" => RasterFormat.TIFF,
                _ => null // unsupported format
            };
        }

        // Fall back to HTTP Accept header content negotiation
        if (context is not null)
        {
            var acceptHeader = context.Request.Headers.Accept;
            if (!StringValues.IsNullOrEmpty(acceptHeader))
            {
                var acceptRanges = ContentNegotiationHelpers.ParseAcceptHeader(acceptHeader);
                if (acceptRanges.IsDefaultOrEmpty)
                {
                    return null;
                }

                if (ContentNegotiationHelpers.TrySelectBestMediaType(
                        _supportedImageMediaTypes,
                        acceptHeader,
                        out var selectedMediaType) &&
                    _acceptMediaTypeMap.TryGetValue(selectedMediaType, out var format))
                {
                    return format;
                }

                // Accept header present but no supported type matched
                return null;
            }
        }

        // Default to PNG when no format preference is expressed
        return RasterFormat.PNG;
    }

    private async Task<(MapRenderRequest? Request, IResult? Error)> PrepareCollectionRenderRequestAsync(
        (OgcMapRequest Request, MetadataV2Object Resource, int LayerId) parameters,
        HttpContext? context,
        CancellationToken cancellationToken)
    {
        if (ValidateAcceptFormat(parameters.Request, context) is { } formatError)
        {
            return (null, formatError);
        }

        var (renderRequest, validationError) = CreateMapRenderRequest(
            parameters.Request, parameters.Resource, parameters.LayerId, context);
        if (renderRequest is { } initialRequest)
        {
            (renderRequest, validationError) = await NormalizeBoundingBoxForOutputCrsAsync(
                initialRequest, context, cancellationToken).ConfigureAwait(false);
        }

        if (renderRequest is not null)
        {
            return (renderRequest, null);
        }

        OgcMapsLog.InvalidMapParameters(_logger, parameters.LayerId, validationError!);
        return (null, CreateBadRequestResult(context, validationError!));
    }

    private (MapRenderRequest?, string?) CreateMapRenderRequest(
        OgcMapRequest request,
        MetadataV2Object resource,
        int layerId,
        HttpContext? context = null,
        FeatureExtent? datasetExtentOverride = null)
    {
        try
        {
            // Parse CRS - log when requested CRS is not recognized
            var outputCrs = SpatialReferenceHelpers.TryParseSrid(request.Crs);
            if (!string.IsNullOrEmpty(request.Crs) && outputCrs == null)
            {
                OgcMapsLog.UnsupportedCrs(_logger, request.Crs);
                return (null, $"Unsupported CRS: '{request.Crs}'. Use EPSG codes or OGC URI format.");
            }

            var hasRequestedBboxCrs = SpatialReferenceHelpers.TryParseCrsDefinition(request.BboxCrs, out var requestedBboxCrsDefinition);
            if (!string.IsNullOrEmpty(request.BboxCrs) && !hasRequestedBboxCrs)
            {
                OgcMapsLog.UnsupportedCrs(_logger, request.BboxCrs);
                return (null, $"Unsupported bbox-crs: '{request.BboxCrs}'. Use EPSG codes or OGC URI format.");
            }

            // Parse bounding box
            double[] bbox;
            int? bboxCrs;
            if (!string.IsNullOrEmpty(request.Bbox))
            {
                var bboxAxisOrder = hasRequestedBboxCrs
                    ? requestedBboxCrsDefinition.AxisOrder
                    : AxisOrder.EastNorth;
                var bboxIsGeographic = !hasRequestedBboxCrs || requestedBboxCrsDefinition.IsGeographic;

                if (!RasterParsingHelpers.TryParseBoundingBox(
                        request.Bbox,
                        bboxAxisOrder,
                        bboxIsGeographic,
                        out var minX,
                        out var minY,
                        out var maxX,
                        out var maxY))
                {
                    return (null, "Invalid bbox format or coordinate values. Expected minX,minY,maxX,maxY values consistent with bbox-crs.");
                }

                bbox = [minX, minY, maxX, maxY];
                bboxCrs = hasRequestedBboxCrs
                    ? requestedBboxCrsDefinition.Srid
                    : DefaultBboxCrsSrid;
            }
            else
            {
                FeatureExtent? defaultExtent = datasetExtentOverride;
                if (!defaultExtent.HasValue)
                {
                    var resourceBbox = resource.ReadBbox();
                    if (resourceBbox is not null)
                    {
                        var srid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
                        defaultExtent = FeatureExtent.Create(
                            resourceBbox.West,
                            resourceBbox.South,
                            resourceBbox.East,
                            resourceBbox.North,
                            srid);
                    }
                }

                if (!defaultExtent.HasValue)
                {
                    return (null, "No bbox provided and the collection has no default extent.");
                }
                var extent = defaultExtent.Value;
                bbox = [extent.MinX, extent.MinY, extent.MaxX, extent.MaxY];
                bboxCrs = extent.SpatialReference;
                OgcMapsLog.UsingDefaultBounds(_logger, layerId, extent.MinX, extent.MinY, extent.MaxX, extent.MaxY);
            }

            // Resolve format from f parameter and/or Accept header
            var format = ResolveOutputFormat(request.F, context);
            if (format == null)
            {
                return (null, $"Unsupported format: '{request.F ?? "(from Accept header)"}'. Supported formats: png, jpeg, tiff.");
            }

            // Parse and validate dimensions (prevent DoS via oversized images)
            var (width, height) = ResolveImageSize(
                request.Width,
                request.Height,
                ToOutputExtent(bbox, bboxCrs, outputCrs));
            if (width < 1 || width > MaxImageDimension || height < 1 || height > MaxImageDimension)
            {
                OgcMapsLog.MapDimensionsExceeded(_logger, width, height, MaxImageDimension, MaxImageDimension);
                return (null, $"Map dimensions must be between 1 and {MaxImageDimension} pixels. Received: {width}x{height}.");
            }

            if (request.Quality is < 1 or > 100)
            {
                return (null, "Quality must be between 1 and 100.");
            }

            if (!string.IsNullOrEmpty(request.BackgroundColor) && !_backgroundColorPattern.IsMatch(request.BackgroundColor))
            {
                return (null, $"Invalid background color: '{request.BackgroundColor}'. Expected 0xRRGGBB hex format.");
            }

            // Parse datetime as an OGC API instant or interval (RFC 3339).
            DateTimeOffset? datetimeFrom = null;
            DateTimeOffset? datetimeTo = null;
            if (!string.IsNullOrEmpty(request.Datetime))
            {
                var isDatetimeInterval = request.Datetime.Contains('/', StringComparison.Ordinal);
                if (!OgcTemporalFilterParser.TryParseRange(request.Datetime, out datetimeFrom, out datetimeTo, out var datetimeError))
                {
                    return (null, $"Invalid datetime format: '{request.Datetime}'. {datetimeError ?? "Use an RFC 3339 instant or interval (start/end, ../end, start/..)."}");
                }

                if (!isDatetimeInterval)
                {
                    datetimeFrom = null;
                }
            }

            return (new MapRenderRequest
            {
                BoundingBox = bbox,
                BoundingBoxCrs = bboxCrs,
                Crs = outputCrs,
                Width = width,
                Height = height,
                Format = format.Value,
                Transparent = request.Transparent ?? true,
                BackgroundColor = request.BackgroundColor,
                DateTime = datetimeTo,
                DateTimeFrom = datetimeFrom,
                Quality = request.Quality
            }, null);
        }
        catch (FormatException)
        {
            return (null, "Invalid numeric format in request parameters.");
        }
        catch (OverflowException)
        {
            return (null, "Numeric parameter value is out of range.");
        }
        catch (ArgumentException)
        {
            return (null, "Invalid map request parameters.");
        }
    }

    // conf/scaling: a missing width or height follows the bbox aspect ratio so the map is not
    // stretched; with neither, the longer side gets the default size.
    internal static (int Width, int Height) ResolveImageSize(
        int? width,
        int? height,
        SkiaMapRenderer.RenderExtent outputExtent)
    {
        if (width.HasValue && height.HasValue)
        {
            return (width.Value, height.Value);
        }

        var spanX = CoordinateTransformer.GetEffectiveWidth(outputExtent);
        var spanY = outputExtent.MaxY - outputExtent.MinY;
        if (!(spanX > 0 && spanY > 0))
        {
            return (width ?? DefaultImageDimension, height ?? DefaultImageDimension);
        }

        var aspect = spanX / spanY;
        return (width, height) switch
        {
            ({ } fixedWidth, null) => (fixedWidth, ScaleDimension(fixedWidth / aspect)),
            (null, { } fixedHeight) => (ScaleDimension(fixedHeight * aspect), fixedHeight),
            _ => aspect >= 1
                ? (DefaultImageDimension, ScaleDimension(DefaultImageDimension / aspect))
                : (ScaleDimension(DefaultImageDimension * aspect), DefaultImageDimension)
        };
    }

    // The image is drawn in the output CRS, so its aspect ratio follows the bbox reprojected there.
    // Pairs the in-memory transform cannot reproject keep the bbox's own aspect ratio.
    internal static SkiaMapRenderer.RenderExtent ToOutputExtent(double[] bbox, int? bboxSrid, int? outputSrid)
    {
        var extent = new SkiaMapRenderer.RenderExtent(bbox[0], bbox[1], bbox[2], bbox[3]);
        if (bboxSrid is not { } from || outputSrid is not { } to || from == to ||
            CoordinateTransformer.IsWrappedGeographicExtent(extent))
        {
            return extent;
        }

        try
        {
            var (minX, minY) = CoordinateTransformer.TransformPoint(bbox[0], bbox[1], from, to);
            var (maxX, maxY) = CoordinateTransformer.TransformPoint(bbox[2], bbox[3], from, to);
            return new SkiaMapRenderer.RenderExtent(minX, minY, maxX, maxY);
        }
        catch (NotSupportedException)
        {
            return extent;
        }
    }

    private static int ScaleDimension(double pixels)
        => (int)Math.Clamp(Math.Round(pixels, MidpointRounding.AwayFromZero), 1, MaxImageDimension);
}
