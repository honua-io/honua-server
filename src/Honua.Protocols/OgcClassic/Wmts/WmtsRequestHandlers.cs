// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using MetadataV2TemporalRange = Honua.Infrastructure.Helpers.TemporalExtentHelpers.MetadataV2TemporalRange;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static Honua.Infrastructure.Helpers.DelimitedParameterHelpers;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

using Honua.Core.Features.Metadata.Services;

namespace Honua.Protocols.Ogc.Classic.Wmts;

internal static partial class WmtsRequestHandlers
{
    private const double WebMercatorOrigin = SpatialConstants.WebMercatorExtent;
    private const int WmtsMaxZoom = 22;
    private const double WmtsGoogleMapsCompatibleScaleDenominator0 = 559082264.0287178;
    // OGC WorldCRS84Quad well-known scale set: scale denominator at TileMatrix 0.
    // Halves with each subsequent level (256px tiles, 2x1 grid at level 0).
    private const double WmtsWorldCrs84QuadScaleDenominator0 = 279541132.0143589;
    private const double Crs84OriginLon = -180.0;
    private const double Crs84OriginLat = 90.0;
    private const string WmtsVersion = "1.0.0";
    private const int WmtsRestTileSegmentCount = 6;
    private const int WmtsRestFeatureInfoSegmentCount = 8;
    private const string WmtsMimeType = "application/xml";
    private const string WmtsTextXmlMimeType = "text/xml";
    private const string WmtsUpdateSequence = "20260223";
    private const string WmtsExceptionSchemaLocation =
        "http://www.opengis.net/ows/1.1 http://schemas.opengis.net/ows/1.1.0/owsExceptionReport.xsd";
    private const string WmtsCapabilitiesSchemaLocation =
        "http://www.opengis.net/wmts/1.0 http://schemas.opengis.net/wmts/1.0/wmtsGetCapabilities_response.xsd";
    private const string WmtsProtocolName = "Wmts";
    private static readonly char[] _wmtsAdditionalQuerySeparators = ['&', ';'];

    private readonly record struct WmtsLayer(
        MetadataV2Object Resource,
        MetadataV2Layer Publication,
        int StorageLayerId,
        string Identifier)
    {
        public MetadataV2GraphSnapshot? Snapshot { get; init; }
    }

    private static bool IsProtocolEnabled(MetadataV2Service? service, string protocol)
        => service?.Protocols.Any(enabled => string.Equals(enabled, protocol, StringComparison.OrdinalIgnoreCase)) == true;

    [Flags]
    private enum WmtsCapabilitiesSections
    {
        None = 0,
        ServiceIdentification = 1 << 0,
        ServiceProvider = 1 << 1,
        OperationsMetadata = 1 << 2,
        Contents = 1 << 3,
        Themes = 1 << 4,
        All = ServiceIdentification | ServiceProvider | OperationsMetadata | Contents | Themes
    }

    internal static async Task<IResult> HandleWmts(HttpContext context)
    {
        if (ShouldDisableWmtsCaching(context))
        {
            // WMTS conformance tests may require cache bypass to avoid stale responses.
            context.Response.Headers.CacheControl = "no-store";
        }

        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.MapRender, ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OgcTiles);
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "wmts");

        var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("Honua.Protocols.Ogc.Classic.Wmts.WmtsRequestHandlers");
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);

        try
        {
            var request = context.Request.Query;
            var service = GetQueryValue(request, "SERVICE");
            var requestType = GetQueryValue(request, "REQUEST");
            var hasAnyQuery = request.Count > 0;
            if (!hasAnyQuery && string.IsNullOrWhiteSpace(requestType))
            {
                // Keep no-parameter convenience behavior for existing integration tests.
                // SERVICE/REQUEST validation below is skipped entirely in this branch, so
                // `service` is not reassigned here — it is never read again.
                requestType = "GetCapabilities";
            }
            else
            {
                if (string.IsNullOrWhiteSpace(service))
                {
                    return CreateWmtsExceptionReport(context,
                        "MissingParameterValue",
                        "service",
                        "SERVICE parameter is required.");
                }

                if (!string.Equals(service, "WMTS", StringComparison.OrdinalIgnoreCase))
                {
                    return CreateWmtsExceptionReport(context,
                        "InvalidParameterValue",
                        "service",
                        "SERVICE must be WMTS.");
                }

                if (string.IsNullOrWhiteSpace(requestType))
                {
                    return CreateWmtsExceptionReport(context,
                        "MissingParameterValue",
                        "request",
                        "REQUEST parameter is required.");
                }
            }

            var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
            var serviceResult = await resourceValidator.ValidateServiceV2Async(serviceId, cancellationToken);
            serviceResult = ServiceResourceValidationHelpers.ValidateResolvedServicePath(context, serviceResult);
            if (!serviceResult.IsValid)
            {
                var errorMessage = serviceResult.ErrorMessage ?? "Service not found.";
                if (serviceResult.ErrorCode == ResourceValidationError.InvalidIdentifier)
                {
                    return StandardErrorHelpers.CreateBadRequest(context, errorMessage);
                }

                return StandardErrorHelpers.CreateNotFound(context, errorMessage);
            }

            var svcDef = serviceResult.Resource!;
            if (!IsProtocolEnabled(svcDef, WmtsProtocolName))
            {
                return StandardErrorHelpers.CreateNotFound(context, $"{WmtsProtocolName} is not enabled for this service.");
            }

            if (serviceResult.Snapshot is not { } snapshot)
            {
                return StandardErrorHelpers.CreateServiceUnavailable(context,
                    ServiceResourceValidationHelpers.ServiceCatalogUnavailableMessage, retryable: true);
            }

            // Resolve all WMTS layers on the service up-front: walk publications, dedupe by
            // resource (prefer IsPrimary), drop those without a usable storage layer id, and
            // sort by storage layer id so capabilities/themes order is stable.
            var (accessibleLayers, accessError) = await ResolveAccessibleWmtsLayersAsync(
                context, snapshot, svcDef).ConfigureAwait(false);
            if (accessError != null)
            {
                return accessError;
            }

            var wmtsMaxZoom = ResolveWmtsMaxZoom(context);
            if (context.Request.Path.Value?.Contains("/MapServer/WMTS", StringComparison.OrdinalIgnoreCase) == true &&
                !MetadataV2MapServerDrawing.UsesCachedDrawing(svcDef))
            {
                return StandardErrorHelpers.CreateNotFound(context, "Dynamic MapServer drawing does not provide a cached WMTS service.");
            }

            if (string.Equals(requestType, "GetTile", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleWmtsGetTile(context, svcDef, accessibleLayers, serviceId, logger, wmtsMaxZoom);
            }

            if (string.Equals(requestType, "GetFeatureInfo", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleWmtsGetFeatureInfo(context, svcDef, accessibleLayers, serviceId, logger, wmtsMaxZoom);
            }

            if (!string.Equals(requestType, "GetCapabilities", StringComparison.OrdinalIgnoreCase))
            {
                return CreateWmtsExceptionReport(context,
                    "InvalidParameterValue",
                    "request",
                    $"Unsupported REQUEST value '{requestType}'.");
            }

            if (!IsWmtsCapabilitiesAcceptable(context.Request.Headers.Accept.ToString()))
            {
                return Results.StatusCode(StatusCodes.Status406NotAcceptable);
            }

            var responseMimeType = WmtsMimeType;
            if (request.ContainsKey("ACCEPTFORMATS"))
            {
                var acceptFormats = GetQueryValue(request, "ACCEPTFORMATS");
                if (string.IsNullOrWhiteSpace(acceptFormats))
                {
                    return CreateWmtsExceptionReport(context,
                        "MissingParameterValue",
                        "acceptFormats",
                        "ACCEPTFORMATS parameter value is required.");
                }

                if (HasEmptyCommaSeparatedToken(acceptFormats))
                {
                    return CreateWmtsExceptionReport(context,
                        "InvalidParameterValue",
                        "acceptFormats",
                        "ACCEPTFORMATS contains an empty format value.");
                }

                responseMimeType = ResolveWmtsCapabilitiesMimeType(acceptFormats);
            }

            var acceptVersions = GetQueryValue(request, "ACCEPTVERSIONS");
            if (!string.IsNullOrWhiteSpace(acceptVersions))
            {
                if (HasEmptyCommaSeparatedToken(acceptVersions))
                {
                    return CreateWmtsExceptionReport(context,
                        "InvalidParameterValue",
                        "acceptVersions",
                        "ACCEPTVERSIONS contains an empty version value.");
                }

                var versions = acceptVersions
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (!versions.Contains(WmtsVersion, StringComparer.OrdinalIgnoreCase))
                {
                    return CreateWmtsExceptionReport(context,
                        "VersionNegotiationFailed",
                        null,
                        "Only WMTS version 1.0.0 is supported.");
                }
            }

            var version = GetQueryValue(request, "VERSION");
            if (!string.IsNullOrWhiteSpace(version) &&
                !string.Equals(version, WmtsVersion, StringComparison.OrdinalIgnoreCase))
            {
                return CreateWmtsExceptionReport(context,
                    "InvalidParameterValue",
                    "version",
                    $"VERSION must be {WmtsVersion}.");
            }

            var updateSequence = GetQueryValue(request, "UPDATESEQUENCE");
            if (request.ContainsKey("UPDATESEQUENCE"))
            {
                if (string.IsNullOrWhiteSpace(updateSequence))
                {
                    return CreateWmtsExceptionReport(context,
                        "MissingParameterValue",
                        "updateSequence",
                        "UPDATESEQUENCE parameter value is required.");
                }

                var updateComparison = Wfs20Utilities.CompareUpdateSequence(updateSequence, WmtsUpdateSequence);
                if (updateComparison > 0)
                {
                    return CreateWmtsExceptionReport(context,
                        "InvalidUpdateSequence",
                        null,
                        "UPDATESEQUENCE is greater than the current capabilities update sequence.");
                }

                if (updateComparison == 0)
                {
                    OgcClassicLog.WmtsRequested(logger, serviceId, "GetCapabilities");
                    var minimalXml = BuildWmtsMinimalCapabilities();
                    return Results.Content(minimalXml, responseMimeType);
                }
            }

            var sectionsParam = GetQueryValue(request, "SECTIONS");
            if (request.ContainsKey("SECTIONS") && string.IsNullOrWhiteSpace(sectionsParam))
            {
                return CreateWmtsExceptionReport(context,
                    "MissingParameterValue",
                    "sections",
                    "SECTIONS parameter value is required.");
            }

            if (HasEmptyCommaSeparatedToken(sectionsParam))
            {
                return CreateWmtsExceptionReport(context,
                    "InvalidParameterValue",
                    "sections",
                    "SECTIONS contains an empty section value.");
            }

            if (!TryParseWmtsSections(sectionsParam, out var sections, out var sectionsError))
            {
                return CreateWmtsExceptionReport(context,
                    "InvalidParameterValue",
                    "sections",
                    sectionsError ?? "Invalid SECTIONS parameter.");
            }

            OgcClassicLog.WmtsRequested(logger, serviceId, "GetCapabilities");
            var capabilitiesFeatureReader = context.RequestServices.GetService<IFeatureReader>();
            var tileMatrixSetRegistry = context.RequestServices.GetService<ITileMatrixSetRegistry>();
            // Capabilities advertises resources that carry geometry or raster imagery and that the
            // caller is allowed to read.
            var visibleLayers = accessibleLayers
                .Where(l => OgcClassicRasterSupport.IsRenderableResource(l.Resource))
                .ToArray();
            var cacheKey = ShouldDisableWmtsCaching(context)
                ? null
                : CapabilitiesDocumentCacheHelper.BuildWmtsKey(
                    new WmtsCapabilitiesCacheRequest
                    {
                        Context = context,
                        SnapshotEtag = snapshot.Etag,
                        ServiceId = svcDef.Metadata.Id,
                        ResponseMimeType = responseMimeType,
                        SectionsMask = (int)sections,
                        MaxZoom = wmtsMaxZoom
                    },
                    Array.ConvertAll(visibleLayers, static l => new CachedLayerIdentity(l.StorageLayerId, l.Resource, l.Publication)));
            return await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(context, cacheKey, async () =>
            {
                var capabilities = PooledTextBuilder.Rent();
                try
                {
                    await BuildWmtsCapabilitiesAsync(
                        capabilities, context.Request, svcDef, visibleLayers, snapshot.Graph,
                        sections, wmtsMaxZoom, capabilitiesFeatureReader, tileMatrixSetRegistry, logger, cancellationToken)
                        .ConfigureAwait(false);
                    return PooledTextBuilder.ToUtf8Result(capabilities, responseMimeType);
                }
                finally
                {
                    PooledTextBuilder.Return(capabilities);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NotSupportedException ex)
        {
            // Read-only providers (MySQL/MariaDB, SQL Server) throw
            // NotSupportedException for unsupported operations such as
            // applying a TemporalFilter. Surface as a protocol-level error
            // (HTTP 400) instead of NoApplicableCode 500 so OGC clients can
            // distinguish "request invalid for this layer" from "server
            // failed". The detail is logged but not echoed in the SOR.
            OgcClassicLog.WmtsFailed(logger, serviceId, ex.Message, ex);
            return CreateWmtsExceptionReport(context,
                "OperationNotSupported",
                "request",
                "WMTS request includes an option the configured feature provider does not support.",
                StatusCodes.Status400BadRequest);
        }
        catch (ResourceAccessDeniedException ex)
        {
            OgcClassicLog.WmtsFailed(logger, serviceId, ex.Message, ex);
            return CreateWmtsExceptionReport(context,
                "AccessDenied",
                "request",
                AccessPolicyHelpers.AccessForbiddenMessage,
                StatusCodes.Status403Forbidden);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ExceptionMapper.IsLayerSourceRefusal(ex))
        {
            // Intentional catch-all: outermost WMTS request-dispatch boundary. Already
            // logged (with exception) and mapped to a WMTS ServiceExceptionReport.
            OgcClassicLog.WmtsFailed(logger, serviceId, ex.Message, ex);
            return CreateWmtsExceptionReport(context,
                "NoApplicableCode",
                "request",
                "WMTS request failed.",
                StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<(WmtsLayer[] Layers, IResult? Error)> ResolveAccessibleWmtsLayersAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service svcDef)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var layers = ResolveWmtsLayers(snapshot, svcDef, context);

        // Gate the request the same way the v1 path did: 401/403 when nothing on the
        // service is readable for this caller, including zero-layer secured services.
        var accessError = layers.Length == 0
            ? await AccessPolicyHelpers.RequireServiceAccessAsync(
                context, svcDef, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false)
            : await AccessPolicyHelpers.RequireAnyResourceAccessAsync(
                context,
                layers.Select(l => l.Resource),
                svcDef,
                AuthorizationOperation.Query,
                cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return ([], accessError);
        }

        var accessibleLayerList = new List<WmtsLayer>(layers.Length);
        foreach (var layer in layers)
        {
            if (await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context, layer.Resource, svcDef, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false)
                && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                    context, layer.Resource, cancellationToken).ConfigureAwait(false) is { } callerResource)
            {
                accessibleLayerList.Add(layer with { Resource = callerResource });
            }
        }

        return (accessibleLayerList.ToArray(), null);
    }

    internal static async Task<IResult> HandleWmtsRestful(HttpContext context)
    {
        if (ShouldDisableWmtsCaching(context))
        {
            // Prevent stale capabilities/tile responses from masking RESTful error handling assertions.
            context.Response.Headers.CacheControl = "no-store";
        }

        var restPathRaw = context.Request.RouteValues.TryGetValue("restPath", out var restPathValue)
            ? restPathValue?.ToString()
            : null;

        if (string.IsNullOrWhiteSpace(restPathRaw))
        {
            return Results.NotFound();
        }

        var segments = restPathRaw.Split('/', StringSplitOptions.None);
        if (segments.Length == 2 &&
            string.Equals(segments[1], "WMTSCapabilities.xml", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsWmtsCapabilitiesAcceptable(context.Request.Headers.Accept.ToString()))
            {
                return Results.StatusCode(StatusCodes.Status406NotAcceptable);
            }

            if (!TryUnescapeWmtsValue(segments[0], out var capabilitiesVersion))
            {
                return CreateWmtsExceptionReport(context,
                    "InvalidParameterValue",
                    "request",
                    "WMTS RESTful path contains malformed percent-encoding.");
            }

            ApplyWmtsSyntheticQuery(context, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["SERVICE"] = "WMTS",
                ["REQUEST"] = "GetCapabilities",
                ["VERSION"] = capabilitiesVersion
            });

            return await HandleWmts(context);
        }

        if (segments.Length is not (WmtsRestTileSegmentCount or WmtsRestFeatureInfoSegmentCount))
        {
            return Results.NotFound();
        }

        if (!TryUnescapeWmtsValue(segments[0], out var layerValue) ||
            !TryUnescapeWmtsValue(segments[1], out var styleValue) ||
            !TryUnescapeWmtsValue(segments[2], out var tileMatrixSetValue) ||
            !TryUnescapeWmtsValue(segments[3], out var tileMatrixValue) ||
            !TryUnescapeWmtsValue(segments[4], out var tileRowValue) ||
            !TryParseWmtsResourceSegment(
                segments[5],
                PngMimeType,
                ParseWmtsTileFormatFromExtension,
                out var tileColValue,
                out var tileFormatMimeType))
        {
            return CreateWmtsExceptionReport(context,
                "InvalidParameterValue",
                "request",
                "WMTS RESTful path contains malformed percent-encoding.");
        }

        var queryValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SERVICE"] = "WMTS",
            ["VERSION"] = WmtsVersion,
            ["LAYER"] = layerValue,
            ["STYLE"] = styleValue,
            ["FORMAT"] = tileFormatMimeType,
            ["TILEMATRIXSET"] = tileMatrixSetValue,
            ["TILEMATRIX"] = tileMatrixValue,
            ["TILEROW"] = tileRowValue,
            ["TILECOL"] = tileColValue
        };

        if (segments.Length == WmtsRestFeatureInfoSegmentCount)
        {
            if (!TryUnescapeWmtsValue(segments[6], out var pixelJ) ||
                !TryParseWmtsResourceSegment(
                    segments[7],
                    PlainTextMimeType,
                    ParseWmtsFeatureInfoFormatFromExtension,
                    out var pixelI,
                    out var infoFormatMimeType))
            {
                return CreateWmtsExceptionReport(context,
                    "InvalidParameterValue",
                    "request",
                    "WMTS RESTful path contains malformed percent-encoding.");
            }

            queryValues["REQUEST"] = "GetFeatureInfo";
            queryValues["J"] = pixelJ;
            queryValues["I"] = pixelI;
            queryValues["INFOFORMAT"] = infoFormatMimeType;
        }
        else
        {
            queryValues["REQUEST"] = "GetTile";
        }

        foreach (var (queryKey, queryValue) in ParseWmtsRestfulAdditionalQueryParameters(context.Request.QueryString.Value))
        {
            if (queryValues.ContainsKey(queryKey))
            {
                continue;
            }

            queryValues[queryKey] = queryValue;
        }

        ApplyWmtsSyntheticQuery(context, queryValues);
        return await HandleWmts(context);
    }

    private static (WmtsLayer Layer, IResult? Error) ValidateWmtsVersionAndLayer(
        HttpContext context,
        MetadataV2Service service,
        IReadOnlyList<WmtsLayer> accessibleLayers)
    {
        var query = context.Request.Query;
        var version = GetQueryValue(query, "VERSION");
        if (string.IsNullOrWhiteSpace(version))
        {
            return (default, CreateWmtsExceptionReport(context,
                "MissingParameterValue",
                "version",
                "VERSION parameter is required."));
        }

        if (!string.Equals(version, WmtsVersion, StringComparison.OrdinalIgnoreCase))
        {
            return (default, CreateWmtsExceptionReport(context,
                "InvalidParameterValue",
                "version",
                $"VERSION must be {WmtsVersion}."));
        }

        if (!TryGetRequiredQueryValue(query, "LAYER", out var layerValue))
        {
            return (default, CreateWmtsExceptionReport(context, "MissingParameterValue", "layer", "LAYER parameter is required."));
        }

        if (!TryResolveWmtsLayer(accessibleLayers, layerValue, out var layer))
        {
            return (default, CreateWmtsExceptionReport(context, "InvalidParameterValue", "layer", "Invalid LAYER parameter."));
        }

        SharedCacheResponse.UsePublication(context, service, layer.Publication);
        return (layer, null);
    }

    private static async Task<IResult> HandleWmtsGetTile(
        HttpContext context,
        MetadataV2Service service,
        IReadOnlyList<WmtsLayer> accessibleLayers,
        string serviceId,
        ILogger logger,
        int wmtsMaxZoom)
    {
        SharedCacheResponse.UseClass(context, ResponseCacheClass.Tile);
        OgcClassicLog.WmtsRequested(logger, serviceId, "GetTile");

        var query = context.Request.Query;
        var (layer, layerError) = ValidateWmtsVersionAndLayer(context, service, accessibleLayers);
        if (layerError is not null)
        {
            return layerError;
        }

        // The layer set passed in is already filtered to publications the caller is
        // allowed to read; resolve-on-name above is the per-layer access gate.
        if (!TryGetRequiredQueryValue(query, "STYLE", out var styleValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "style", "STYLE parameter is required.");
        }

        if (!string.Equals(styleValue, "default", StringComparison.OrdinalIgnoreCase))
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "Style", "Only STYLE=default is supported.");
        }

        if (!TryValidateWmtsDimensionParameters(context, query, layer.Resource, out var dimensionError))
        {
            return dimensionError;
        }

        // Build the optional temporal filter from the validated `time` dimension.
        // The validator guarantees the value is parseable, "default", or "current";
        // this resolver maps default/current to the layer's max timestamp via the
        // shared TemporalExtentHelpers so request handling matches what
        // GetCapabilities advertised.
        var tileTemporalCancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var (tileTemporalFilter, tileTemporalFilterError) = await TryResolveWmtsTileTemporalFilterAsync(
            context, (query, layer), tileTemporalCancellationToken).ConfigureAwait(false);
        if (tileTemporalFilterError is not null)
        {
            return tileTemporalFilterError;
        }

        if (!TryGetRequiredQueryValue(query, "FORMAT", out var formatValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "format", "FORMAT parameter is required.");
        }

        if (!string.Equals(formatValue, "image/png", StringComparison.OrdinalIgnoreCase))
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "format", "Only FORMAT=image/png is supported.");
        }

        if (!TryGetRequiredQueryValue(query, "TILEMATRIXSET", out var tileMatrixSet))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "TileMatrixSet", "TILEMATRIXSET parameter is required.");
        }

        var tileMatrixSetRegistry = context.RequestServices.GetService<ITileMatrixSetRegistry>();
        var isBuiltInGrid = TryResolveWmtsTileGrid(tileMatrixSet, out var tileGrid);
        GridGeometry? customGridGeometry = null;
        // Operator-defined custom gridset (advertised in GetCapabilities). The custom grid's
        // own levels bound the valid TILEMATRIX/TILEROW/TILECOL ranges (the global wmtsMaxZoom
        // applies only to the built-in pyramids).
        if (!isBuiltInGrid &&
            (tileMatrixSetRegistry is null ||
             !tileMatrixSetRegistry.TryGet(tileMatrixSet!, out var customEntry) ||
             customEntry.IsBuiltIn ||
             !tileMatrixSetRegistry.TryGetGeometry(customEntry.Id, wmtsMaxZoom, out customGridGeometry)))
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileMatrixSet", "Supported TILEMATRIXSET values are WebMercatorQuad and WorldCRS84Quad.");
        }

        if (!TryGetRequiredQueryValue(query, "TILEMATRIX", out var tileMatrixValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "TileMatrix", "TILEMATRIX parameter is required.");
        }

        if (!int.TryParse(tileMatrixValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tileMatrix) ||
            tileMatrix < 0 ||
            (isBuiltInGrid && tileMatrix > wmtsMaxZoom))
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileMatrix", "Invalid TILEMATRIX parameter.");
        }

        GridLevel? customLevel = null;
        if (!isBuiltInGrid)
        {
            customLevel = customGridGeometry!.FindLevel(tileMatrix);
            if (customLevel is null)
            {
                return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileMatrix", "Invalid TILEMATRIX parameter.");
            }
        }

        if (!TryGetRequiredQueryValue(query, "TILEROW", out var tileRowValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "TileRow", "TILEROW parameter is required.");
        }

        if (!int.TryParse(tileRowValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tileRow) || tileRow < 0)
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileRow", "Invalid TILEROW parameter.");
        }

        if (!TryGetRequiredQueryValue(query, "TILECOL", out var tileColValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "TileCol", "TILECOL parameter is required.");
        }

        if (!int.TryParse(tileColValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tileCol) || tileCol < 0)
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileCol", "Invalid TILECOL parameter.");
        }

        var maxRowIndex = isBuiltInGrid
            ? GetWmtsMaxTileRowIndex(tileMatrix)
            : (int)(customLevel!.Value.MatrixHeight - 1);
        var maxColIndex = isBuiltInGrid
            ? GetWmtsMaxTileColIndex(tileGrid, tileMatrix)
            : (int)(customLevel!.Value.MatrixWidth - 1);
        if (tileRow > maxRowIndex)
        {
            return CreateWmtsExceptionReport(context, "TileOutOfRange", "TileRow", "TILEROW is outside the valid range for TILEMATRIX.");
        }

        if (tileCol > maxColIndex)
        {
            return CreateWmtsExceptionReport(context, "TileOutOfRange", "TileCol", "TILECOL is outside the valid range for TILEMATRIX.");
        }

        if (OgcClassicRasterSupport.IsRasterResource(layer.Resource))
        {
            return await RenderWmtsRasterTileResultAsync(
                context,
                (layer, tileMatrix, tileRow, tileCol, isBuiltInGrid ? (TileGridKind?)tileGrid : null, customGridGeometry),
                tileTemporalCancellationToken).ConfigureAwait(false);
        }

        var serviceSrid = ResolveServiceSrid(service, layer.Resource);

        // Resolve the optional elevation/vertical selection from the validated `elevation`
        // dimension and record it on the render descriptor. Shape A: recorded only —
        // the render itself does not yet apply the vertical slice (deferred Shape B).
        var verticalSelection = ResolveWmtsLayerVerticalSelection(layer, query);
        var cachePlan = ShouldDisableWmtsCaching(context)
            ? null
            : await BuildWmtsTileCachePlanAsync(
                context,
                new WmtsTileCachePlanInput(
                    service,
                    serviceId,
                    layer,
                    serviceSrid,
                    styleValue!,
                    formatValue!,
                    tileMatrixSet!,
                    tileMatrix,
                    tileCol,
                    tileRow,
                    tileTemporalFilter,
                    verticalSelection),
                tileTemporalCancellationToken).ConfigureAwait(false);

        if (cachePlan is { } activeCache)
        {
            var cachedTile = await WmtsTileCache.TryReadAsync(
                activeCache.Storage,
                activeCache.KeyRequest.StorageOptions,
                activeCache.ObjectKey,
                tileTemporalCancellationToken).ConfigureAwait(false);
            if (cachedTile is { } hit)
            {
                return Results.Bytes(hit.Data, hit.ContentType);
            }
        }

        var renderDescriptor = BuildRenderDescriptor(layer, verticalSelection) with
        {
            Source = new MetadataV2ServiceLayerTriple(service, layer.Publication, layer.Resource)
            {
                StorageLayerId = layer.StorageLayerId,
                Snapshot = layer.Snapshot
            }
        };
        if (cachePlan is { } maskPlan)
        {
            renderDescriptor = renderDescriptor with { EnforcedMaskedFields = maskPlan.EnforcedMaskedFields };
        }

        var renderDescriptors = new RenderLayerDescriptor[] { renderDescriptor };

        var renderResult = isBuiltInGrid
            ? await RenderRasterTileForGridAsync(
                context,
                serviceSrid,
                renderDescriptors,
                tileMatrix,
                tileRow,
                tileCol,
                MaxFeaturesPerLayer,
                tileGrid,
                tileTemporalCancellationToken,
                tileTemporalFilter is null ? null : [tileTemporalFilter]).ConfigureAwait(false)
            : await RenderRasterTileForGridAsync(
                context,
                serviceSrid,
                renderDescriptors,
                tileMatrix,
                tileRow,
                tileCol,
                MaxFeaturesPerLayer,
                customGridGeometry!,
                tileTemporalCancellationToken,
                tileTemporalFilter is null ? null : [tileTemporalFilter]).ConfigureAwait(false);

        if (!renderResult.IsSuccess)
        {
            return renderResult.Error!;
        }

        if (cachePlan is { } writePlan)
        {
            await WmtsTileCache.TryWriteAsync(
                writePlan.Storage,
                writePlan.KeyRequest,
                renderResult.ImageBytes,
                tileTemporalCancellationToken).ConfigureAwait(false);
        }

        return Results.Bytes(renderResult.ImageBytes, PngMimeType);
    }

    private sealed record WmtsTileCachePlanInput(
        MetadataV2Service Service,
        string ServiceId,
        WmtsLayer Layer,
        int ServiceSrid,
        string Style,
        string Format,
        string TileMatrixSet,
        int TileMatrix,
        int TileCol,
        int TileRow,
        TemporalFilter? TemporalFilter,
        VerticalSelection? VerticalSelection);

    private sealed record WmtsTileCachePlan(
        ICloudFileStorage Storage,
        WmtsTileCacheKeyRequest KeyRequest,
        string ObjectKey,
        System.Collections.Immutable.ImmutableArray<string> EnforcedMaskedFields);

    private static async Task<WmtsTileCachePlan?> BuildWmtsTileCachePlanAsync(
        HttpContext context,
        WmtsTileCachePlanInput input,
        CancellationToken cancellationToken)
    {
        var storage = context.RequestServices.GetService<ICloudFileStorage>();
        var storageOptions = context.RequestServices.GetService<IOptions<CloudStorageOptions>>()?.Value;
        if (storage is null || storageOptions?.Enabled == false)
        {
            return null;
        }

        var targets = new TileCacheLayerPolicyTarget[] { new(input.Layer.StorageLayerId, input.Layer.Resource) };
        var rlsFingerprint = await CloudTileCache.BuildRlsFingerprintAsync(
            context.RequestServices.GetService<IRowLevelSecurityFilterSource>(), targets, cancellationToken)
            .ConfigureAwait(false);
        var maskSnapshot = await CloudTileCache.ResolveFieldMaskSnapshotAsync(
            context.RequestServices.GetService<IFieldMaskSource>(), targets, cancellationToken)
            .ConfigureAwait(false);
        var (tenantId, activeSchema) = CloudTileGenerationCache.ResolveScope(context);
        var scopeKey = CloudTileCache.FormatScopeKey(tenantId, activeSchema);
        var generation = await CloudTileGenerationCache.ResolveAsync(
            new TileGenerationRequest(storage, storageOptions, context.RequestServices.GetService<IChangeTracker>())
            {
                ScopeKey = scopeKey
            },
            cancellationToken).ConfigureAwait(false);

        var keyRequest = new WmtsTileCacheKeyRequest
        {
            StorageOptions = storageOptions,
            Generation = generation,
            SnapshotEtag = input.Layer.Snapshot?.Etag ?? string.Empty,
            ServiceId = input.ServiceId,
            ServiceMetadataId = input.Service.Metadata.Id,
            PublicationId = input.Layer.Publication.Metadata.Id,
            ResourceId = input.Layer.Resource.Metadata.Id,
            StorageLayerId = input.Layer.StorageLayerId,
            ServiceSrid = input.ServiceSrid,
            MaxFeatures = MaxFeaturesPerLayer,
            Style = input.Style,
            Format = input.Format,
            TileMatrixSet = input.TileMatrixSet,
            TileMatrix = input.TileMatrix,
            TileCol = input.TileCol,
            TileRow = input.TileRow,
            RlsFingerprint = rlsFingerprint,
            FieldMaskFingerprint = maskSnapshot.Fingerprint,
            ScopeKey = scopeKey,
            TemporalFilter = input.TemporalFilter,
            VerticalSelection = input.VerticalSelection
        };

        return new WmtsTileCachePlan(
            storage,
            keyRequest,
            WmtsTileCache.BuildObjectKey(keyRequest),
            maskSnapshot.MaskedFields[0]);
    }

    private static async Task<IResult> HandleWmtsGetFeatureInfo(
        HttpContext context,
        MetadataV2Service service,
        IReadOnlyList<WmtsLayer> accessibleLayers,
        string serviceId,
        ILogger logger,
        int wmtsMaxZoom)
    {
        SharedCacheResponse.UseClass(context, ResponseCacheClass.FeatureQuery);
        OgcClassicLog.WmtsRequested(logger, serviceId, "GetFeatureInfo");
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.FeatureIdentify, ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OgcTiles);
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "wmts-getfeatureinfo");

        var query = context.Request.Query;
        var (layer, layerError) = ValidateWmtsVersionAndLayer(context, service, accessibleLayers);
        if (layerError is not null)
        {
            return layerError;
        }

        if (!TryGetRequiredQueryValue(query, "STYLE", out var styleValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "style", "STYLE parameter is required.");
        }

        if (!string.Equals(styleValue, "default", StringComparison.OrdinalIgnoreCase))
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "style", "Only STYLE=default is supported.");
        }

        if (!TryGetRequiredQueryValue(query, "FORMAT", out var formatValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "format", "FORMAT parameter is required.");
        }

        if (!string.Equals(formatValue, "image/png", StringComparison.OrdinalIgnoreCase))
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "format", "Only FORMAT=image/png is supported.");
        }

        if (!IsWmtsLayerQueryable(layer))
        {
            return CreateWmtsExceptionReport(context,
                "OperationNotSupported",
                "GetFeatureInfo",
                "GetFeatureInfo is not supported for this layer.",
                StatusCodes.Status501NotImplemented);
        }

        if (!TryValidateWmtsDimensionParameters(context, query, layer.Resource, out var dimensionError))
        {
            return dimensionError;
        }

        var fallbackFeatureReader = context.RequestServices.GetService<IFeatureReader>();
        var temporalFeatureReader = fallbackFeatureReader is null
            ? null
            : await ResolveLayerReaderAsync(
                context,
                new WmtsLayerReaderTarget(service, layer, fallbackFeatureReader),
                cancellationToken).ConfigureAwait(false);
        var (featureInfoTemporalFilter, featureInfoTemporalFilterError) = await TryBuildWmtsLayerTemporalFilterAsync(
            context,
            query,
            layer,
            temporalFeatureReader,
            cancellationToken).ConfigureAwait(false);
        if (featureInfoTemporalFilterError is not null)
        {
            return featureInfoTemporalFilterError;
        }

        if (!TryGetRequiredQueryValue(query, "TILEMATRIXSET", out var tileMatrixSet))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "TileMatrixSet", "TILEMATRIXSET parameter is required.");
        }

        // Resolve the requested gridset to a protocol-neutral GridGeometry so the pixel->world
        // math is driven by the registry rather than hardcoded WebMercator constants.
        // Built-in WebMercatorQuad geometry is seeded from the same extent/formulas as the
        // legacy inline math, so WebMercatorQuad behaviour stays byte-identical (the CITE guard);
        // WorldCRS84Quad and operator-defined custom gridsets are now resolved end-to-end too.
        var tileMatrixSetRegistry = context.RequestServices.GetService<ITileMatrixSetRegistry>();
        var isBuiltInGrid = TryResolveWmtsTileGrid(tileMatrixSet, out _);
        if (tileMatrixSetRegistry is null ||
            !tileMatrixSetRegistry.TryGet(tileMatrixSet!, out var gridEntry) ||
            !tileMatrixSetRegistry.TryGetGeometry(gridEntry.Id, wmtsMaxZoom, out var gridGeometry))
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileMatrixSet", "Supported TILEMATRIXSET values are WebMercatorQuad, WorldCRS84Quad, and any operator-defined gridset.");
        }

        if (!TryGetRequiredQueryValue(query, "TILEMATRIX", out var tileMatrixValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "TileMatrix", "TILEMATRIX parameter is required.");
        }

        if (!int.TryParse(tileMatrixValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tileMatrix) ||
            tileMatrix < 0 ||
            (isBuiltInGrid && tileMatrix > wmtsMaxZoom))
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileMatrix", "Invalid TILEMATRIX parameter.");
        }

        if (gridGeometry.FindLevel(tileMatrix) is not { } gridLevel)
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileMatrix", "Invalid TILEMATRIX parameter.");
        }

        if (!TryGetRequiredQueryValue(query, "TILEROW", out var tileRowValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "TileRow", "TILEROW parameter is required.");
        }

        if (!int.TryParse(tileRowValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tileRow) || tileRow < 0)
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileRow", "Invalid TILEROW parameter.");
        }

        if (!TryGetRequiredQueryValue(query, "TILECOL", out var tileColValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "TileCol", "TILECOL parameter is required.");
        }

        if (!int.TryParse(tileColValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tileCol) || tileCol < 0)
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileCol", "Invalid TILECOL parameter.");
        }

        // The gridset's own matrix dimensions bound the valid TILEROW/TILECOL ranges. For the
        // built-in WebMercatorQuad pyramid this is the same 2^z square as before; WorldCRS84Quad
        // (2*2^z cols x 2^z rows) and custom grids use their configured matrix dimensions.
        var maxTileRowIndex = (int)(gridLevel.MatrixHeight - 1);
        var maxTileColIndex = (int)(gridLevel.MatrixWidth - 1);
        if (tileRow > maxTileRowIndex)
        {
            return CreateWmtsExceptionReport(context, "TileOutOfRange", "TileRow", "TILEROW is outside the valid range for TILEMATRIX.");
        }

        if (tileCol > maxTileColIndex)
        {
            return CreateWmtsExceptionReport(context, "TileOutOfRange", "TileCol", "TILECOL is outside the valid range for TILEMATRIX.");
        }

        if (!TryGetRequiredQueryValue(query, "I", out var iValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "I", "I parameter is required.");
        }

        if (!int.TryParse(iValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pixelI) || pixelI < 0)
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "I", "I must be a non-negative integer.");
        }

        if (pixelI >= gridGeometry.TileWidth)
        {
            return CreateWmtsExceptionReport(context, "PointIJOutOfRange", "I", $"I must be less than {gridGeometry.TileWidth}.");
        }

        if (!TryGetRequiredQueryValue(query, "J", out var jValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "J", "J parameter is required.");
        }

        if (!int.TryParse(jValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pixelJ) || pixelJ < 0)
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "J", "J must be a non-negative integer.");
        }

        if (pixelJ >= gridGeometry.TileHeight)
        {
            return CreateWmtsExceptionReport(context, "PointIJOutOfRange", "J", $"J must be less than {gridGeometry.TileHeight}.");
        }

        if (!TryGetRequiredQueryValue(query, "INFOFORMAT", out var infoFormatValue))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "InfoFormat", "INFOFORMAT parameter is required.");
        }

        if (!TryNormalizeFeatureInfoFormat(infoFormatValue, out var infoFormat) ||
            (!string.Equals(infoFormat, PlainTextMimeType, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(infoFormat, JsonMimeType, StringComparison.OrdinalIgnoreCase)))
        {
            return CreateWmtsExceptionReport(context,
                "InvalidParameterValue",
                "InfoFormat",
                $"Unsupported INFOFORMAT. Supported values are {PlainTextMimeType} and {JsonMimeType}.");
        }

        var featureCount = DefaultFeatureInfoCount;
        if (query.ContainsKey("FEATURE_COUNT"))
        {
            var featureCountRaw = GetQueryValue(query, "FEATURE_COUNT");
            if (string.IsNullOrWhiteSpace(featureCountRaw) ||
                !int.TryParse(featureCountRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out featureCount) ||
                featureCount <= 0)
            {
                return CreateWmtsExceptionReport(context, "InvalidParameterValue", "FEATURE_COUNT", "FEATURE_COUNT must be a positive integer.");
            }
        }

        // Tile bounds in the gridset CRS, derived from the registry geometry (origin, cell size,
        // tile pixel dimensions). For WebMercatorQuad this is identical to the previous inline
        // computation; for other gridsets it uses the grid's own origin and per-level cell size.
        if (gridGeometry.GetTileBounds(tileCol, tileRow, tileMatrix) is not { } tileBounds)
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "TileMatrix", "Invalid TILEMATRIX parameter.");
        }

        var tileSpanX = tileBounds.XMax - tileBounds.XMin;
        var tileSpanY = tileBounds.YMax - tileBounds.YMin;
        var mapX = tileBounds.XMin + (((pixelI + 0.5) / gridGeometry.TileWidth) * tileSpanX);
        var mapY = tileBounds.YMax - (((pixelJ + 0.5) / gridGeometry.TileHeight) * tileSpanY);
        var toleranceX = Math.Max((tileSpanX / gridGeometry.TileWidth) * DefaultFeatureInfoTolerancePixels, 0.000001);
        var toleranceY = Math.Max((tileSpanY / gridGeometry.TileHeight) * DefaultFeatureInfoTolerancePixels, 0.000001);
        var clickExtent = new SkiaMapRenderer.RenderExtent(
            mapX - toleranceX,
            mapY - toleranceY,
            mapX + toleranceX,
            mapY + toleranceY);

        var gridSrid = gridGeometry.Srid;
        var serviceSrid = ResolveServiceSrid(service, layer.Resource);
        if (serviceSrid != gridSrid)
        {
            var clickExtentTransform = await TryTransformExtentAsync(
                context,
                clickExtent,
                gridSrid,
                serviceSrid,
                cancellationToken);
            if (!clickExtentTransform.IsSuccess)
            {
                return CreateWmtsExceptionReport(context,
                    "InvalidParameterValue",
                    "TileMatrixSet",
                    clickExtentTransform.Error ?? "Invalid spatial reference.");
            }

            clickExtent = clickExtentTransform.Extent;
        }

        var defaultFeatureReader = fallbackFeatureReader ?? context.RequestServices.GetRequiredService<IFeatureReader>();
        var featureReader = temporalFeatureReader
            ?? await ResolveLayerReaderAsync(
                context,
                new WmtsLayerReaderTarget(service, layer, defaultFeatureReader),
                cancellationToken).ConfigureAwait(false);
        var spatialFilter = CreateBboxSpatialFilter(clickExtent, serviceSrid);
        var remaining = Math.Min(featureCount, 1000);
        var (featureQuery, queryError) = BuildWmtsFeatureInfoQuery(
            context,
            layer,
            new WmtsFeatureInfoQueryInput
            {
                SpatialFilter = spatialFilter,
                ServiceSrid = serviceSrid,
                Limit = remaining,
                TemporalFilter = featureInfoTemporalFilter
            });
        if (queryError is not null)
        {
            return queryError;
        }

        var queryResult = await featureReader.QueryAsync(layer.StorageLayerId, featureQuery, cancellationToken);
        return FormatWmtsFeatureInfoResponse(
            queryResult.Items,
            new WmtsFeatureInfoFormatOptions
            {
                LayerName = layer.Identifier,
                HiddenFields = layer.Resource.HiddenSchemaFieldNames(),
                InfoFormat = infoFormat,
                Limit = remaining
            });
    }

    private static WmtsLayer[] ResolveWmtsLayers(MetadataV2GraphSnapshot snapshot, MetadataV2Service service, HttpContext context)
    {
        var byIdentifier = new Dictionary<string, WmtsLayer>(StringComparer.Ordinal);
        var layerNames = OgcLayerName.ForService(snapshot, service);
        foreach (var publication in snapshot.Index.PublicationsByService[service.Metadata.Id])
        {
            var resource = snapshot.ResolveResource(publication);
            if (!snapshot.IsRoutable(publication)
                || !TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service))
            {
                continue;
            }
            var routableResource = resource!;

            var storageLayerId = snapshot.ResolveStorageLayerId(publication, routableResource);
            if (!storageLayerId.HasValue)
            {
                continue;
            }

            var identifier = layerNames[publication.Metadata.Id].Qualified;
            var candidate = new WmtsLayer(routableResource, publication, storageLayerId.Value, identifier)
            {
                Snapshot = snapshot
            };
            if (!byIdentifier.TryGetValue(identifier, out var existing) ||
                (publication.IsPrimary && !existing.Publication.IsPrimary))
            {
                byIdentifier[identifier] = candidate;
            }
        }

        return byIdentifier.Values
            .OrderBy(static l => l.StorageLayerId)
            .ToArray();
    }

    private static int ResolveServiceSrid(MetadataV2Service service, MetadataV2Object resource)
        => service.SpatialReference?.ResolveSrid()
            ?? resource.ReadSrid()
            ?? 4326;

    private static async Task<(TemporalFilter? Filter, IResult? Error)> TryResolveWmtsTileTemporalFilterAsync(
        HttpContext context,
        (IQueryCollection Query, WmtsLayer Layer) target,
        CancellationToken cancellationToken)
    {
        if (OgcClassicRasterSupport.IsRasterResource(target.Layer.Resource))
        {
            return (null, null);
        }

        var fallbackReader = context.RequestServices.GetService<IFeatureReader>();
        IFeatureReader? reader = fallbackReader;
        if (fallbackReader is not null &&
            target.Layer.Snapshot is { } snapshot &&
            snapshot.Index.ServicesById.TryGetValue(target.Layer.Publication.ServiceId, out var service))
        {
            reader = await ResolveLayerReaderAsync(
                context,
                new WmtsLayerReaderTarget(service, target.Layer, fallbackReader),
                cancellationToken).ConfigureAwait(false);
        }

        return await TryBuildWmtsLayerTemporalFilterAsync(
            context,
            target.Query,
            target.Layer,
            reader,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> RenderWmtsRasterTileResultAsync(
        HttpContext context,
        (WmtsLayer Layer, int TileMatrix, int TileRow, int TileCol, TileGridKind? BuiltInGrid, GridGeometry? CustomGrid) tile,
        CancellationToken cancellationToken)
    {
        var request = new OgcClassicRasterSupport.RasterTileRequest
        {
            StorageLayerId = tile.Layer.StorageLayerId,
            PublicationId = tile.Layer.Publication.Metadata.Id,
            Snapshot = tile.Layer.Snapshot,
            TileMatrix = tile.TileMatrix,
            TileRow = tile.TileRow,
            TileCol = tile.TileCol,
            BuiltInGrid = tile.BuiltInGrid,
            CustomGrid = tile.CustomGrid
        };
        var rasterTileResult = await OgcClassicRasterSupport.RenderRasterTileAsync(
            context, request, cancellationToken).ConfigureAwait(false);
        return rasterTileResult.IsSuccess
            ? Results.Bytes(rasterTileResult.ImageBytes, PngMimeType)
            : rasterTileResult.Error!;
    }

    private static RenderLayerDescriptor BuildRenderDescriptor(
        WmtsLayer layer,
        VerticalSelection? verticalSelection = null)
    {
        // When the resource's Spatial slot is empty (common in test fixtures that only set
        // a schema-level geometry field), still mark the layer renderable so the renderer
        // picks a default symbol set.
        var v2GeometryType = layer.Resource.ReadGeometryType();
        var hasGeometry = v2GeometryType != MetadataV2GeometryType.None
            || layer.Resource.FindPrimaryGeometryField() is not null;
        return CreateRenderLayerDescriptorFromV2(layer.StorageLayerId, hasGeometry, v2GeometryType, verticalSelection)
            with
        { Resource = layer.Resource };
    }

    private static bool TryResolveWmtsLayer(IReadOnlyList<WmtsLayer> layers, string layerName, out WmtsLayer layer)
    {
        layer = default;
        if (string.IsNullOrWhiteSpace(layerName))
        {
            return false;
        }

        // Restrict matching to renderable layers (geometry or raster); non-spatial publications
        // cannot produce a tile and must not be addressable through WMTS.
        layer = layers.FirstOrDefault(l =>
            OgcClassicRasterSupport.IsRenderableResource(l.Resource) &&
            string.Equals(l.Identifier, layerName, StringComparison.Ordinal));
        if (layer.Resource is not null)
        {
            return true;
        }

        return false;
    }

    private static bool TryParseWmtsSections(string? rawSections, out WmtsCapabilitiesSections sections, out string? error)
    {
        sections = WmtsCapabilitiesSections.All;
        error = null;
        if (string.IsNullOrWhiteSpace(rawSections))
        {
            return true;
        }

        sections = WmtsCapabilitiesSections.None;
        var tokens = rawSections
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var token in tokens)
        {
            if (string.Equals(token, "All", StringComparison.OrdinalIgnoreCase))
            {
                sections = WmtsCapabilitiesSections.All;
                return true;
            }

            if (string.Equals(token, "ServiceIdentification", StringComparison.OrdinalIgnoreCase))
            {
                sections |= WmtsCapabilitiesSections.ServiceIdentification;
                continue;
            }

            if (string.Equals(token, "ServiceProvider", StringComparison.OrdinalIgnoreCase))
            {
                sections |= WmtsCapabilitiesSections.ServiceProvider;
                continue;
            }

            if (string.Equals(token, "OperationsMetadata", StringComparison.OrdinalIgnoreCase))
            {
                sections |= WmtsCapabilitiesSections.OperationsMetadata;
                continue;
            }

            if (string.Equals(token, "Contents", StringComparison.OrdinalIgnoreCase))
            {
                sections |= WmtsCapabilitiesSections.Contents;
                continue;
            }

            if (string.Equals(token, "Themes", StringComparison.OrdinalIgnoreCase))
            {
                sections |= WmtsCapabilitiesSections.Themes;
                continue;
            }

            error = $"Unsupported section '{token}'.";
            return false;
        }

        if (sections == WmtsCapabilitiesSections.None)
        {
            error = "SECTIONS must specify at least one section.";
            return false;
        }

        return true;
    }

    private static IResult CreateWmtsExceptionReport(
        HttpContext? context,
        string code,
        string? locator,
        string message,
        int statusCode = StatusCodes.Status400BadRequest)
    {
        if (context is not null)
        {
            context.RequestServices.GetService<RecentErrorBuffer>()?.Record(
                context,
                statusCode,
                code,
                message,
                includeClientErrors: true);
        }

        var xml = BuildWmtsExceptionReport(code, locator, message);
        return Results.Content(xml, WmtsMimeType, Encoding.UTF8, statusCode);
    }

    private static string BuildWmtsExceptionReport(string code, string? locator, string message)
    {
        var sb = new StringBuilder(512);
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.Append("<ows:ExceptionReport xmlns:ows=\"http://www.opengis.net/ows/1.1\" ")
            .Append("xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" ")
            .Append("version=\"1.0.0\" ")
            .Append("xsi:schemaLocation=\"")
            .Append(WmtsExceptionSchemaLocation)
            .AppendLine("\">");
        sb.Append("  <ows:Exception exceptionCode=\"")
            .Append(EscapeXml(code))
            .Append('"');
        if (!string.IsNullOrWhiteSpace(locator))
        {
            sb.Append(" locator=\"")
                .Append(EscapeXml(locator))
                .Append('"');
        }

        sb.AppendLine(">");
        sb.Append("    <ows:ExceptionText>")
            .Append(EscapeXml(message))
            .AppendLine("</ows:ExceptionText>");
        sb.AppendLine("  </ows:Exception>");
        sb.AppendLine("</ows:ExceptionReport>");
        return sb.ToString();
    }

    private static async Task BuildWmtsCapabilitiesAsync(
        StringBuilder sb,
        HttpRequest request,
        MetadataV2Service service,
        IReadOnlyList<WmtsLayer> visibleLayers,
        MetadataV2Graph graph,
        WmtsCapabilitiesSections sections,
        int wmtsMaxZoom,
        IFeatureReader? featureReader,
        ITileMatrixSetRegistry? tileMatrixSetRegistry,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var authoredService = service;
        service = service with { Metadata = PublishedMetadataProjection.ForCapabilities(graph, service) };
        var includeServiceIdentification = sections.HasFlag(WmtsCapabilitiesSections.ServiceIdentification);
        var includeServiceProvider = sections.HasFlag(WmtsCapabilitiesSections.ServiceProvider);
        var includeOperationsMetadata = sections.HasFlag(WmtsCapabilitiesSections.OperationsMetadata);
        var includeContents = sections.HasFlag(WmtsCapabilitiesSections.Contents);
        var includeThemes = sections.HasFlag(WmtsCapabilitiesSections.Themes);
        var includeServiceMetadataUrl = sections == WmtsCapabilitiesSections.All;

        var normalizedBaseUrl = BaseUrlResolver.GetBaseUrl(request.HttpContext).TrimEnd('/');
        var wmtsEndpoint = GeoServicesServiceUrls.RequestedProtocol(request.HttpContext, "WMTS");
        var wmtsRestEndpoint = GeoServicesServicePath.FromRequest(request.HttpContext) is not null
            ? wmtsEndpoint
            : $"{normalizedBaseUrl}{GeoServicesServiceUrls.CanonicalPath(graph, service)}/MapServer/WMTS";
        var credentialedWmtsEndpoint = BaseUrlResolver.PreserveToken(request, wmtsEndpoint);
        var wmtsKvpUrlPrefix = $"{credentialedWmtsEndpoint}{(credentialedWmtsEndpoint.Contains('?') ? '&' : '?')}";
        var wmtsRestUrlPrefix = BaseUrlResolver.PreserveToken(request, $"{wmtsRestEndpoint}/");
        var serviceMetadataUrl = BaseUrlResolver.PreserveToken(request, $"{wmtsRestEndpoint}/{WmtsVersion}/WMTSCapabilities.xml");
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<Capabilities xmlns=\"http://www.opengis.net/wmts/1.0\"");
        sb.AppendLine("  xmlns:ows=\"http://www.opengis.net/ows/1.1\"");
        sb.AppendLine("  xmlns:xlink=\"http://www.w3.org/1999/xlink\"");
        sb.AppendLine("  xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"");
        sb.Append("  version=\"").Append(WmtsVersion).Append("\" ")
            .Append("updateSequence=\"").Append(WmtsUpdateSequence).Append("\" ")
            .Append("xsi:schemaLocation=\"")
            .Append(WmtsCapabilitiesSchemaLocation)
            .AppendLine("\">");

        if (includeServiceIdentification)
        {
            sb.AppendLine("  <ows:ServiceIdentification>");
            var serviceTitle = service.Metadata.Title ?? service.EffectivePublicName;
            sb.Append("    <ows:Title>").Append(EscapeXml(serviceTitle)).AppendLine("</ows:Title>");
            if (!string.IsNullOrWhiteSpace(service.Metadata.Description))
            {
                sb.Append("    <ows:Abstract>").Append(EscapeXml(service.Metadata.Description)).AppendLine("</ows:Abstract>");
            }

            foreach (var keywords in CatalogCapabilitiesXml.Keywords(service.Metadata, "http://www.opengis.net/ows/1.1"))
                sb.AppendLine(keywords.ToString());
            sb.AppendLine("    <ows:ServiceType>OGC WMTS</ows:ServiceType>");
            sb.AppendLine("    <ows:ServiceTypeVersion>1.0.0</ows:ServiceTypeVersion>");
            sb.Append("    <ows:Fees>").Append(EscapeXml(service.Metadata.Fees ?? string.Empty)).AppendLine("</ows:Fees>");
            sb.Append("    <ows:AccessConstraints>").Append(EscapeXml(service.Metadata.AccessConstraints ?? string.Empty)).AppendLine("</ows:AccessConstraints>");
            sb.AppendLine("  </ows:ServiceIdentification>");
        }

        if (includeServiceProvider)
        {
            sb.AppendLine(CatalogCapabilitiesXml.Provider(service.Metadata, "http://www.opengis.net/ows/1.1").ToString());
        }

        if (includeOperationsMetadata)
        {
            sb.AppendLine("  <ows:OperationsMetadata>");
            sb.AppendLine("    <ows:Operation name=\"GetCapabilities\">");
            sb.AppendLine("      <ows:DCP>");
            sb.AppendLine("        <ows:HTTP>");
            sb.Append("          <ows:Get xlink:href=\"").Append(EscapeXml(wmtsKvpUrlPrefix)).AppendLine("\">");
            sb.AppendLine("            <ows:Constraint name=\"GetEncoding\">");
            sb.AppendLine("              <ows:AllowedValues><ows:Value>KVP</ows:Value></ows:AllowedValues>");
            sb.AppendLine("            </ows:Constraint>");
            sb.AppendLine("          </ows:Get>");
            sb.Append("          <ows:Get xlink:href=\"").Append(EscapeXml(wmtsRestUrlPrefix)).AppendLine("\">");
            sb.AppendLine("            <ows:Constraint name=\"GetEncoding\">");
            sb.AppendLine("              <ows:AllowedValues><ows:Value>RESTful</ows:Value></ows:AllowedValues>");
            sb.AppendLine("            </ows:Constraint>");
            sb.AppendLine("          </ows:Get>");
            sb.AppendLine("        </ows:HTTP>");
            sb.AppendLine("      </ows:DCP>");
            sb.AppendLine("      <ows:Parameter name=\"AcceptVersions\">");
            sb.AppendLine("        <ows:AllowedValues><ows:Value>1.0.0</ows:Value></ows:AllowedValues>");
            sb.AppendLine("      </ows:Parameter>");
            sb.AppendLine("      <ows:Parameter name=\"Sections\">");
            sb.AppendLine("        <ows:AllowedValues>");
            sb.AppendLine("          <ows:Value>All</ows:Value>");
            sb.AppendLine("          <ows:Value>ServiceIdentification</ows:Value>");
            sb.AppendLine("          <ows:Value>ServiceProvider</ows:Value>");
            sb.AppendLine("          <ows:Value>OperationsMetadata</ows:Value>");
            sb.AppendLine("          <ows:Value>Contents</ows:Value>");
            sb.AppendLine("          <ows:Value>Themes</ows:Value>");
            sb.AppendLine("        </ows:AllowedValues>");
            sb.AppendLine("      </ows:Parameter>");
            sb.AppendLine("      <ows:Parameter name=\"AcceptFormats\">");
            sb.AppendLine("        <ows:AllowedValues>");
            sb.AppendLine("          <ows:Value>application/xml</ows:Value>");
            sb.AppendLine("          <ows:Value>text/xml</ows:Value>");
            sb.AppendLine("        </ows:AllowedValues>");
            sb.AppendLine("      </ows:Parameter>");
            sb.AppendLine("      <ows:Parameter name=\"UpdateSequence\">");
            sb.AppendLine("        <ows:AnyValue/>");
            sb.AppendLine("      </ows:Parameter>");
            sb.AppendLine("    </ows:Operation>");
            sb.AppendLine("    <ows:Operation name=\"GetTile\">");
            sb.AppendLine("      <ows:DCP>");
            sb.AppendLine("        <ows:HTTP>");
            sb.Append("          <ows:Get xlink:href=\"").Append(EscapeXml(wmtsKvpUrlPrefix)).AppendLine("\">");
            sb.AppendLine("            <ows:Constraint name=\"GetEncoding\">");
            sb.AppendLine("              <ows:AllowedValues><ows:Value>KVP</ows:Value></ows:AllowedValues>");
            sb.AppendLine("            </ows:Constraint>");
            sb.AppendLine("          </ows:Get>");
            sb.Append("          <ows:Get xlink:href=\"").Append(EscapeXml(wmtsRestUrlPrefix)).AppendLine("\">");
            sb.AppendLine("            <ows:Constraint name=\"GetEncoding\">");
            sb.AppendLine("              <ows:AllowedValues><ows:Value>RESTful</ows:Value></ows:AllowedValues>");
            sb.AppendLine("            </ows:Constraint>");
            sb.AppendLine("          </ows:Get>");
            sb.AppendLine("        </ows:HTTP>");
            sb.AppendLine("      </ows:DCP>");
            sb.AppendLine("    </ows:Operation>");
            sb.AppendLine("    <ows:Operation name=\"GetFeatureInfo\">");
            sb.AppendLine("      <ows:DCP>");
            sb.AppendLine("        <ows:HTTP>");
            sb.Append("          <ows:Get xlink:href=\"").Append(EscapeXml(wmtsKvpUrlPrefix)).AppendLine("\">");
            sb.AppendLine("            <ows:Constraint name=\"GetEncoding\">");
            sb.AppendLine("              <ows:AllowedValues><ows:Value>KVP</ows:Value></ows:AllowedValues>");
            sb.AppendLine("            </ows:Constraint>");
            sb.AppendLine("          </ows:Get>");
            sb.Append("          <ows:Get xlink:href=\"").Append(EscapeXml(wmtsRestUrlPrefix)).AppendLine("\">");
            sb.AppendLine("            <ows:Constraint name=\"GetEncoding\">");
            sb.AppendLine("              <ows:AllowedValues><ows:Value>RESTful</ows:Value></ows:AllowedValues>");
            sb.AppendLine("            </ows:Constraint>");
            sb.AppendLine("          </ows:Get>");
            sb.AppendLine("        </ows:HTTP>");
            sb.AppendLine("      </ows:DCP>");
            sb.AppendLine("    </ows:Operation>");
            sb.AppendLine("  </ows:OperationsMetadata>");
        }

        if (includeContents)
        {
            sb.AppendLine("  <Contents>");

            // Pre-fetch temporal extent ranges for all time-aware layers concurrently so
            // the capabilities layer loop does not issue a sequential DB round-trip per layer.
            WmtsLayerReaderTarget[] temporalTargets = featureReader is null
                ? []
                : [.. visibleLayers.Select(layer => new WmtsLayerReaderTarget(service, layer, featureReader))];
            var wmtsTemporalRanges = await PrefetchWmtsTemporalRangesAsync(
                request.HttpContext, temporalTargets, logger, cancellationToken).ConfigureAwait(false);

            var legendLayers = new HashSet<int>();
            var styleCatalog = request.HttpContext.RequestServices.GetService<ILayerStyleCatalog>();
            if (IsProtocolEnabled(service, "Wms") && styleCatalog is not null)
            {
                var styleSources = new RasterStyleSources(
                    styleCatalog, request.HttpContext.RequestServices.GetService<IGeoServicesStyleConverter>());
                var supportedLegends = await RequestFanOut.SelectAsync(
                    visibleLayers,
                    (layer, layerCancellation) => ResolveWmtsLegendSupportAsync(styleSources, layer, logger, layerCancellation),
                    cancellationToken).ConfigureAwait(false);
                for (var index = 0; index < visibleLayers.Count; index++)
                {
                    if (supportedLegends[index])
                    {
                        legendLayers.Add(visibleLayers[index].StorageLayerId);
                    }
                }
            }

            foreach (var layer in visibleLayers)
            {
                var layerId = layer.Identifier;
                var layerPath = Uri.EscapeDataString(layerId);
                var isQueryable = IsWmtsLayerQueryable(layer);
                MetadataV2TemporalRange? layerTemporalRange = wmtsTemporalRanges.TryGetValue(layer.StorageLayerId, out var fetchedRange)
                    ? fetchedRange
                    : null;
                var dimensions = GetWmtsDimensionDefinitionsFromRange(layer, layerTemporalRange);
                var dimensionTemplateSuffix = BuildWmtsDimensionTemplateSuffix(
                    dimensions,
                    parameterSeparator: ";",
                    escapeAmpersandsForXmlEmbedding: true);
                var legendDimensionSuffix = BuildWmtsLegendDimensionQuerySuffix(dimensions);
                // ResourceURL template variables are spelled {Style}, matching the
                // WMTS 1.0.0 variable names every other Honua WMTS surface emits
                // (see ImageServerWmtsHandler) and the spelling REST clients
                // substitute. The lowercase {style} form is not substituted by
                // OWSLib's buildTileResource or by Cesium's
                // WebMapTileServiceImageryProvider, so the advertised template was
                // unusable even though the route itself is positional and
                // case-insensitive. Only the advertised name changes here.
                var tileTemplate = BaseUrlResolver.PreserveToken(request, $"{wmtsRestEndpoint}/{layerPath}/{{Style}}/{{TileMatrixSet}}/{{TileMatrix}}/{{TileRow}}/{{TileCol}}.png{dimensionTemplateSuffix}");
                var featureInfoTextTemplate = BaseUrlResolver.PreserveToken(request, $"{wmtsRestEndpoint}/{layerPath}/{{Style}}/{{TileMatrixSet}}/{{TileMatrix}}/{{TileRow}}/{{TileCol}}/{{J}}/{{I}}.txt{dimensionTemplateSuffix}");
                var featureInfoJsonTemplate = BaseUrlResolver.PreserveToken(request, $"{wmtsRestEndpoint}/{layerPath}/{{Style}}/{{TileMatrixSet}}/{{TileMatrix}}/{{TileRow}}/{{TileCol}}/{{J}}/{{I}}.json{dimensionTemplateSuffix}");
                var legendHref = BaseUrlResolver.PreserveToken(request, $"{wmtsEndpoint[..^"WMTS".Length]}WMS?SERVICE=WMS&REQUEST=GetLegendGraphic&VERSION=1.3.0&LAYER={layerPath}&STYLE=default&FORMAT=image/png{legendDimensionSuffix}");

                sb.AppendLine("    <Layer>");
                var descriptive = DescriptiveMetadataResolver.ForDataset(graph, new(layer.Resource, authoredService, layer.Publication));
                var layerTitle = string.IsNullOrWhiteSpace(descriptive.Title) ? layerId : descriptive.Title;
                sb.Append("      <ows:Title>").Append(EscapeXml(layerTitle)).AppendLine("</ows:Title>");
                if (!string.IsNullOrWhiteSpace(descriptive.Description))
                {
                    sb.Append("      <ows:Abstract>").Append(EscapeXml(descriptive.Description)).AppendLine("</ows:Abstract>");
                }

                foreach (var keywords in CatalogCapabilitiesXml.PrefixedKeywords(descriptive.Keywords, "http://www.opengis.net/ows/1.1"))
                    sb.AppendLine(keywords.ToString());
                sb.Append("      <ows:Identifier>").Append(EscapeXml(layerId)).AppendLine("</ows:Identifier>");
                await AppendWmtsWgs84BoundingBoxAsync(sb, layer, request.HttpContext, cancellationToken)
                    .ConfigureAwait(false);
                sb.AppendLine("      <Style isDefault=\"true\">");
                sb.AppendLine("        <ows:Identifier>default</ows:Identifier>");
                // A legend is a swatch and label, never a world map tile. Reuse the
                // service's legend surface only when WMS can paint this style's swatches.
                if (legendLayers.Contains(layer.StorageLayerId))
                {
                    sb.Append("        <LegendURL format=\"image/png\" xlink:href=\"")
                        .Append(EscapeXml(legendHref))
                        .AppendLine("\" />");
                }
                sb.AppendLine("      </Style>");
                sb.AppendLine("      <Format>image/png</Format>");
                if (isQueryable)
                {
                    sb.AppendLine("      <InfoFormat>text/plain</InfoFormat>");
                    sb.AppendLine("      <InfoFormat>application/json</InfoFormat>");
                }

                AppendWmtsDimensionElements(sb, dimensions);
                AppendWmtsTileMatrixSetLink(sb, TileGridKind.WebMercatorQuad, wmtsMaxZoom);
                AppendWmtsTileMatrixSetLink(sb, TileGridKind.WorldCrs84Quad, wmtsMaxZoom);
                AppendWmtsCustomTileMatrixSetLinks(sb, tileMatrixSetRegistry, wmtsMaxZoom);
                sb.Append("      <ResourceURL format=\"image/png\" resourceType=\"tile\" template=\"")
                    .Append(EscapeXml(tileTemplate))
                    .AppendLine("\" />");
                if (isQueryable)
                {
                    sb.Append("      <ResourceURL format=\"text/plain\" resourceType=\"FeatureInfo\" template=\"")
                        .Append(EscapeXml(featureInfoTextTemplate))
                        .AppendLine("\" />");
                    sb.Append("      <ResourceURL format=\"application/json\" resourceType=\"FeatureInfo\" template=\"")
                        .Append(EscapeXml(featureInfoJsonTemplate))
                        .AppendLine("\" />");
                }

                sb.AppendLine("    </Layer>");
            }

            AppendWmtsWebMercatorTileMatrixSet(sb, wmtsMaxZoom);
            AppendWmtsWorldCrs84QuadTileMatrixSet(sb, wmtsMaxZoom);
            AppendWmtsCustomTileMatrixSets(sb, tileMatrixSetRegistry, wmtsMaxZoom);
            sb.AppendLine("  </Contents>");
        }

        if (includeThemes)
        {
            sb.AppendLine("  <Themes>");
            sb.AppendLine("    <Theme>");
            sb.AppendLine("      <ows:Identifier>default</ows:Identifier>");
            foreach (var layer in visibleLayers)
            {
                sb.Append("      <LayerRef>").Append(EscapeXml(layer.Identifier)).AppendLine("</LayerRef>");
            }

            sb.AppendLine("    </Theme>");
            sb.AppendLine("  </Themes>");
        }

        if (includeServiceMetadataUrl)
        {
            sb.Append("  <ServiceMetadataURL xlink:href=\"").Append(EscapeXml(serviceMetadataUrl)).AppendLine("\" />");
        }

        sb.AppendLine("</Capabilities>");
    }

    private static bool IsWmtsLayerQueryable(WmtsLayer layer)
        => !OgcClassicRasterSupport.IsRasterResource(layer.Resource)
            && OgcClassicDeclaredDimensions.IsWmtsQueryable(layer.Resource);

    private static WmtsDimensionDefinition[] GetDeclaredWmtsDimensionDefinitions(MetadataV2Object resource)
        => [.. OgcClassicDeclaredDimensions.ReadWmtsDimensions(resource).Select(declared => new WmtsDimensionDefinition(
            Identifier: declared.Identifier,
            Values: declared.Values,
            DefaultValue: declared.DefaultValue,
            SupportsCurrent: declared.SupportsCurrent,
            CurrentValue: declared.CurrentValue))];

    private static WmtsDimensionDefinition[] GetWmtsDimensionDefinitions(WmtsLayer layer)
    {
        // Dimensions declared in resource metadata take the place of the
        // data-derived time dimension below.
        var declared = GetDeclaredWmtsDimensionDefinitions(layer.Resource);
        if (declared.Length > 0)
        {
            return declared;
        }

        // Time-aware feature layers advertise a continuous "time" dimension so
        // tile/GetFeatureInfo validation accepts a TIME parameter. The default
        // and extent values are computed asynchronously from the layer's
        // temporal range in GetWmtsDimensionDefinitionsFromRange. Only emit the
        // dimension when the resource's temporal extension actually resolves to
        // a Date/DateTime schema field — otherwise capabilities would advertise
        // a dimension that the request path cannot fulfill.
        if (TemporalExtentHelpers.HasOptInTemporalFields(layer.Resource))
        {
            return
            [
                new WmtsDimensionDefinition(
                    Identifier: "time",
                    Values: [],
                    DefaultValue: null,
                    SupportsCurrent: true,
                    CurrentValue: null)
            ];
        }

        return [];
    }

    // Only the data-derived time stub has no values; a declared dimension always lists at least
    // one, and a layer with declared dimensions never gains a data-derived time dimension.
    private static bool IsDataDerivedTimeStub(WmtsDimensionDefinition[] dimensions)
        => dimensions is [{ Values.Length: 0 }];

    // Continuous resolution is "0". "PT0S" is a zero-length duration, and desktop GSR clients reject a dimension declared that way.
    private const string ContinuousTemporalResolution = "0";

    private static WmtsDimensionDefinition[] GetWmtsDimensionDefinitionsFromRange(
        WmtsLayer layer,
        MetadataV2TemporalRange? temporalRange)
    {
        var staticDimensions = GetWmtsDimensionDefinitions(layer);
        if (!IsDataDerivedTimeStub(staticDimensions))
        {
            return staticDimensions;
        }

        if (temporalRange is not { } range || !range.HasExtent || range.Min is null || range.Max is null)
        {
            return staticDimensions;
        }

        var min = TemporalExtentHelpers.FormatOgcTemporalValue(range.Min.Value);
        var max = TemporalExtentHelpers.FormatOgcTemporalValue(range.Max.Value);
        var populated = new WmtsDimensionDefinition(
            Identifier: "time",
            Values: [$"{min}/{max}/{ContinuousTemporalResolution}"],
            DefaultValue: max,
            SupportsCurrent: true,
            CurrentValue: max);

        return [populated];
    }

    private static async Task<bool> ResolveWmtsLegendSupportAsync(
        RasterStyleSources styleSources,
        WmtsLayer layer,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (OgcClassicRasterSupport.IsRasterResource(layer.Resource))
        {
            return false;
        }

        try
        {
            var plan = await GetRasterStylePlanAsync(styleSources, layer.Resource, layer.StorageLayerId, cancellationToken)
                .ConfigureAwait(false);
            return LegendImageComposer.SupportsStylePlan(plan);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Legend metadata is optional; an unavailable style must not remove the
            // layer or prevent clients from discovering otherwise usable map tiles.
            OgcClassicLog.LegendSkipped(logger, layer.StorageLayerId, layer.Identifier, ex);
            CapabilitiesBuildDegradation.Mark();
            return false;
        }
    }

    private static async Task<Dictionary<int, MetadataV2TemporalRange>> PrefetchWmtsTemporalRangesAsync(
        HttpContext context,
        IReadOnlyList<WmtsLayerReaderTarget> targets,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var temporalTargets = targets
            .Where(target =>
                !OgcClassicRasterSupport.IsRasterResource(target.Layer.Resource) &&
                TemporalExtentHelpers.HasOptInTemporalFields(target.Layer.Resource))
            .ToArray();

        if (temporalTargets.Length == 0)
        {
            return [];
        }

        // A single layer whose temporal column cannot be aggregated must not 500 the
        // whole GetCapabilities document — skip its TIME dimension and keep the rest.
        var results = await RequestFanOut.SelectAsync(
            temporalTargets,
            (target, layerCancellation) => ResolveWmtsTemporalRangeSafeAsync(context, target, logger, layerCancellation),
            cancellationToken).ConfigureAwait(false);

        var temporalLayers = temporalTargets.Select(static target => target.Layer).ToArray();
        var dict = new Dictionary<int, MetadataV2TemporalRange>(temporalLayers.Length);
        for (var i = 0; i < temporalLayers.Length; i++)
        {
            if (results[i] is { } range)
            {
                dict[temporalLayers[i].StorageLayerId] = range;
            }
        }

        return dict;
    }

    private static async Task<MetadataV2TemporalRange?> ResolveWmtsTemporalRangeSafeAsync(
        HttpContext context,
        WmtsLayerReaderTarget target,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var layer = target.Layer;
        try
        {
            var layerReader = await ResolveLayerReaderAsync(context, target, cancellationToken).ConfigureAwait(false);
            return await TemporalExtentHelpers.TryResolveTemporalRangeV2Async(
                layer.Resource,
                layer.StorageLayerId,
                layerReader,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentionally generic: a per-layer temporal resolution failure must degrade to no
            // TIME dimension rather than fail the whole capabilities document (see doc comment above).
            OgcClassicLog.TemporalExtentSkipped(logger, layer.StorageLayerId, layer.Identifier, ex);
            CapabilitiesBuildDegradation.Mark();
            return null;
        }
    }

    private static string BuildWmtsDimensionTemplateSuffix(
        IReadOnlyList<WmtsDimensionDefinition> dimensions,
        string parameterSeparator = "&",
        bool escapeAmpersandsForXmlEmbedding = false)
    {
        if (dimensions.Count == 0)
        {
            return string.Empty;
        }

        var separator = parameterSeparator;
        if (escapeAmpersandsForXmlEmbedding && string.Equals(parameterSeparator, "&", StringComparison.Ordinal))
        {
            separator = "&amp;";
        }

        var suffix = new StringBuilder("?");
        for (var i = 0; i < dimensions.Count; i++)
        {
            if (i > 0)
            {
                suffix.Append(separator);
            }

            var identifier = dimensions[i].Identifier;
            suffix.Append(Uri.EscapeDataString(identifier))
                .Append("={")
                .Append(identifier)
                .Append('}');
        }

        return suffix.ToString();
    }

    private static string BuildWmtsLegendDimensionQuerySuffix(
        IReadOnlyList<WmtsDimensionDefinition> dimensions,
        bool hasExistingQueryParameters = true)
    {
        if (dimensions.Count == 0)
        {
            return string.Empty;
        }

        var suffix = new StringBuilder();
        var appendedCount = 0;
        var firstSeparator = hasExistingQueryParameters ? '&' : '?';
        foreach (var dimension in dimensions)
        {
            var value = dimension.DefaultValue;
            if (string.IsNullOrWhiteSpace(value))
            {
                value = dimension.Values.FirstOrDefault();
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (appendedCount > 0)
            {
                suffix.Append('&');
            }
            else
            {
                suffix.Append(firstSeparator);
            }

            suffix.Append(Uri.EscapeDataString(dimension.Identifier))
                .Append('=')
                .Append(Uri.EscapeDataString(value));
            appendedCount++;
        }

        return appendedCount == 0 ? string.Empty : suffix.ToString();
    }

    private static IEnumerable<KeyValuePair<string, string?>> ParseWmtsRestfulAdditionalQueryParameters(string? rawQueryString)
    {
        if (string.IsNullOrWhiteSpace(rawQueryString))
        {
            yield break;
        }

        var query = rawQueryString[0] == '?' ? rawQueryString[1..] : rawQueryString;
        if (query.Length == 0)
        {
            yield break;
        }

        var queryPairs = query.Split(_wmtsAdditionalQuerySeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var pair in queryPairs)
        {
            var separatorIndex = pair.IndexOf('=');
            if (separatorIndex <= 0)
            {
                continue;
            }

            if (!TryUnescapeWmtsValue(pair[..separatorIndex], out var key))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (!TryUnescapeWmtsValue(pair[(separatorIndex + 1)..], out var value))
            {
                continue;
            }

            yield return new KeyValuePair<string, string?>(key, value);
        }
    }

    private static void AppendWmtsDimensionElements(StringBuilder sb, IReadOnlyList<WmtsDimensionDefinition> dimensions)
    {
        foreach (var dimension in dimensions)
        {
            sb.AppendLine("      <Dimension>");
            sb.Append("        <ows:Identifier>").Append(EscapeXml(dimension.Identifier)).AppendLine("</ows:Identifier>");

            if (!string.IsNullOrWhiteSpace(dimension.DefaultValue))
            {
                sb.Append("        <Default>").Append(EscapeXml(dimension.DefaultValue!)).AppendLine("</Default>");
            }

            if (dimension.SupportsCurrent)
            {
                sb.AppendLine("        <Current>true</Current>");
            }

            foreach (var value in dimension.Values)
            {
                sb.Append("        <Value>").Append(EscapeXml(value)).AppendLine("</Value>");
            }

            sb.AppendLine("      </Dimension>");
        }
    }

    private static bool TryValidateWmtsDimensionParameters(
        HttpContext context,
        IQueryCollection query,
        MetadataV2Object resource,
        out IResult errorResult)
    {
        errorResult = Results.Empty;

        // Treat all WmtsLayer wrappers identically here: dimension validation only consults
        // the resource (name + temporal extension), not the publication or storage handle.
        var dummyLayer = new WmtsLayer(resource, new MetadataV2Layer(), 0, string.Empty);
        var dimensions = GetWmtsDimensionDefinitions(dummyLayer);

        // WMTS 1.0 sections 7.2.2.2 and 7.3.2.2 require unknown KVP keys,
        // including unadvertised dimensions, to be ignored. Validate only
        // dimensions advertised for this layer; known operation parameters
        // are validated by the request handlers.
        foreach (var dimension in dimensions)
        {
            if (!query.ContainsKey(dimension.Identifier))
            {
                // The continuous time dimension is optional on tile requests;
                // omitting it returns the layer's full extent as if no temporal
                // filter were applied. Discrete dimensions still require a value.
                if (string.IsNullOrWhiteSpace(dimension.DefaultValue) &&
                    !string.Equals(dimension.Identifier, "time", StringComparison.OrdinalIgnoreCase))
                {
                    errorResult = CreateWmtsExceptionReport(context,
                        "MissingParameterValue",
                        dimension.Identifier,
                        $"{dimension.Identifier} parameter is required.");
                    return false;
                }

                continue;
            }

            var rawValue = GetQueryValue(query, dimension.Identifier);
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                errorResult = CreateWmtsExceptionReport(context,
                    "MissingParameterValue",
                    dimension.Identifier,
                    $"{dimension.Identifier} parameter value is required.");
                return false;
            }

            if (!TryResolveWmtsDimensionValue(dimension, rawValue, out _))
            {
                errorResult = CreateWmtsExceptionReport(context,
                    "InvalidParameterValue",
                    dimension.Identifier,
                    $"Invalid value for {dimension.Identifier} parameter.");
                return false;
            }
        }

        return true;
    }

    private static bool TryResolveWmtsDimensionValue(
        WmtsDimensionDefinition dimension,
        string rawValue,
        out string resolvedValue)
    {
        resolvedValue = string.Empty;
        var normalized = rawValue.Trim();

        // The continuous time dimension is dynamically populated in
        // GetCapabilities (default/current = max timestamp) but the sync
        // validator stub leaves DefaultValue/CurrentValue null. Accept the
        // "default" and "current" tokens here so they pass validation; the
        // request handler resolves them to the actual timestamp via the async
        // TemporalExtentHelpers in TryBuildWmtsLayerTemporalFilterAsync.
        if (string.Equals(dimension.Identifier, "time", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(normalized, "default", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, "current", StringComparison.OrdinalIgnoreCase))
            {
                resolvedValue = normalized;
                return true;
            }

            // The continuous time dimension does not enumerate discrete values;
            // accept any RFC 3339 instant or interval and let downstream
            // rendering ignore values that do not intersect data (empty tile).
            if (OgcTemporalFilterParser.TryParseRange(normalized, out var start, out var end, out _) &&
                (start is not null || end is not null))
            {
                resolvedValue = normalized;
                return true;
            }

            return false;
        }

        if (string.Equals(normalized, "default", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(dimension.DefaultValue))
            {
                return false;
            }

            resolvedValue = dimension.DefaultValue!;
            return true;
        }

        if (string.Equals(normalized, "current", StringComparison.OrdinalIgnoreCase))
        {
            if (!dimension.SupportsCurrent)
            {
                return false;
            }

            resolvedValue = dimension.CurrentValue ??
                dimension.DefaultValue ??
                dimension.Values.FirstOrDefault() ??
                string.Empty;
            return resolvedValue.Length > 0;
        }

        var matching = dimension.Values.FirstOrDefault(value =>
            string.Equals(value, normalized, StringComparison.OrdinalIgnoreCase));
        if (matching is null)
        {
            return false;
        }

        resolvedValue = matching;
        return true;
    }

    private static async Task<(TemporalFilter? Filter, IResult? Error)> TryBuildWmtsLayerTemporalFilterAsync(
        HttpContext context,
        IQueryCollection query,
        WmtsLayer layer,
        IFeatureReader? featureReader,
        CancellationToken cancellationToken)
    {
        if (!query.ContainsKey("time"))
        {
            return (null, null);
        }

        var rawValue = GetQueryValue(query, "time");
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return (null, null);
        }

        // TIME is not resolved against feature data for a layer that declares its own dimensions.
        if (OgcClassicDeclaredDimensions.ReadWmtsDimensions(layer.Resource).Length > 0)
        {
            return (null, null);
        }

        if (!TemporalExtentHelpers.TryResolveOptInTemporalFieldsV2(layer.Resource, out _))
        {
            return (null, null);
        }

        var normalized = rawValue.Trim();
        var parseInput = normalized;

        // GetCapabilities advertises <Default> and <Current> as the layer's
        // max timestamp; resolve "default"/"current" to that same value here so
        // request handling is consistent with the advertised contract.
        if (string.Equals(normalized, "default", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "current", StringComparison.OrdinalIgnoreCase))
        {
            if (featureReader is null)
            {
                return (null, null);
            }

            var range = await TemporalExtentHelpers.TryResolveTemporalRangeV2Async(
                layer.Resource, layer.StorageLayerId, featureReader, cancellationToken).ConfigureAwait(false);
            if (range is null || !range.Value.HasExtent || range.Value.Max is null)
            {
                // Capabilities only advertises default/current when an extent
                // exists, so an empty layer here means apply no filter (full
                // extent) rather than reject — preserves the optional-dimension
                // contract documented in temporal-animation-api.md.
                return (null, null);
            }

            parseInput = TemporalExtentHelpers.FormatOgcTemporalValue(range.Value.Max.Value);
        }

        if (!OgcTemporalFilterParser.TryParse(parseInput, layer.Resource, out var parsed, out var parseError))
        {
            return (null, CreateWmtsExceptionReport(context,
                "InvalidParameterValue",
                "time",
                parseError ?? "Invalid value for time parameter."));
        }

        return (parsed, null);
    }

    private static VerticalSelection? ResolveWmtsLayerVerticalSelection(WmtsLayer layer, IQueryCollection query)
    {
        WmtsDimensionDefinition? elevationDimension = GetWmtsDimensionDefinitions(layer)
            .Where(dimension => string.Equals(dimension.Identifier, "elevation", StringComparison.OrdinalIgnoreCase))
            .Select(dimension => (WmtsDimensionDefinition?)dimension)
            .FirstOrDefault();

        if (elevationDimension is not { } elevation)
        {
            return null;
        }

        // Resolve the validated token (or the advertised default when omitted) to the concrete
        // advertised elevation value, then parse it into a numeric VerticalSelection.
        string resolvedValue;
        if (query.ContainsKey("elevation"))
        {
            var rawValue = GetQueryValue(query, "elevation");
            if (string.IsNullOrWhiteSpace(rawValue) ||
                !TryResolveWmtsDimensionValue(elevation, rawValue, out resolvedValue))
            {
                // The validator already guarantees a valid value reaches here; treat any
                // residual mismatch as "no recorded selection" rather than fabricating one.
                return null;
            }
        }
        else if (!string.IsNullOrWhiteSpace(elevation.DefaultValue))
        {
            resolvedValue = elevation.DefaultValue!;
        }
        else
        {
            return null;
        }

        return OgcVerticalSelectionParser.TryParseWmtsElevationValue(resolvedValue, out var selection)
            ? selection
            : null;
    }

    private static string BuildWmtsMinimalCapabilities()
    {
        var sb = new StringBuilder(256);
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<Capabilities xmlns=\"http://www.opengis.net/wmts/1.0\"");
        sb.AppendLine("  xmlns:ows=\"http://www.opengis.net/ows/1.1\"");
        sb.AppendLine("  xmlns:xlink=\"http://www.w3.org/1999/xlink\"");
        sb.AppendLine("  xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"");
        sb.Append("  version=\"").Append(WmtsVersion).Append("\" ")
            .Append("updateSequence=\"").Append(WmtsUpdateSequence).Append("\" ")
            .Append("xsi:schemaLocation=\"")
            .Append(WmtsCapabilitiesSchemaLocation)
            .AppendLine("\">");
        sb.AppendLine("</Capabilities>");
        return sb.ToString();
    }

    private static string ResolveWmtsCapabilitiesMimeType(string acceptFormats)
    {
        var tokens = acceptFormats
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            if (string.Equals(token, WmtsMimeType, StringComparison.OrdinalIgnoreCase))
            {
                return WmtsMimeType;
            }

            if (string.Equals(token, WmtsTextXmlMimeType, StringComparison.OrdinalIgnoreCase))
            {
                return WmtsTextXmlMimeType;
            }
        }

        return WmtsMimeType;
    }

    private static double GetWmtsScaleDenominator(int zoom)
    {
        return WmtsGoogleMapsCompatibleScaleDenominator0 / (1L << zoom);
    }

    private static string FormatWmtsScaleDenominator(double value)
    {
        return value.ToString("0.################", CultureInfo.InvariantCulture);
    }

    private static bool TryResolveWmtsTileGrid(string? tileMatrixSet, out TileGridKind grid)
    {
        if (string.Equals(tileMatrixSet, "WebMercatorQuad", StringComparison.OrdinalIgnoreCase))
        {
            grid = TileGridKind.WebMercatorQuad;
            return true;
        }

        if (string.Equals(tileMatrixSet, "WorldCRS84Quad", StringComparison.OrdinalIgnoreCase))
        {
            grid = TileGridKind.WorldCrs84Quad;
            return true;
        }

        grid = TileGridKind.WebMercatorQuad;
        return false;
    }

    private static int GetWmtsMaxTileRowIndex(int tileMatrix)
        => tileMatrix < 0 ? 0 : (int)((1L << tileMatrix) - 1);

    private static int GetWmtsMaxTileColIndex(TileGridKind grid, int tileMatrix)
    {
        if (tileMatrix < 0)
        {
            return 0;
        }

        var columns = grid == TileGridKind.WorldCrs84Quad
            ? 2L << tileMatrix
            : 1L << tileMatrix;
        return (int)(columns - 1);
    }

    private static void AppendWmtsTileMatrixSetLink(StringBuilder sb, TileGridKind grid, int wmtsMaxZoom)
    {
        var identifier = grid == TileGridKind.WorldCrs84Quad ? "WorldCRS84Quad" : "WebMercatorQuad";
        sb.AppendLine("      <TileMatrixSetLink>");
        sb.Append("        <TileMatrixSet>").Append(identifier).AppendLine("</TileMatrixSet>");
        sb.AppendLine("        <TileMatrixSetLimits>");
        for (var z = 0; z <= wmtsMaxZoom; z++)
        {
            var maxRow = GetWmtsMaxTileRowIndex(z);
            var maxCol = GetWmtsMaxTileColIndex(grid, z);
            sb.AppendLine("          <TileMatrixLimits>");
            sb.Append("            <TileMatrix>").Append(z.ToString(CultureInfo.InvariantCulture)).AppendLine("</TileMatrix>");
            sb.AppendLine("            <MinTileRow>0</MinTileRow>");
            sb.Append("            <MaxTileRow>").Append(maxRow.ToString(CultureInfo.InvariantCulture)).AppendLine("</MaxTileRow>");
            sb.AppendLine("            <MinTileCol>0</MinTileCol>");
            sb.Append("            <MaxTileCol>").Append(maxCol.ToString(CultureInfo.InvariantCulture)).AppendLine("</MaxTileCol>");
            sb.AppendLine("          </TileMatrixLimits>");
        }

        sb.AppendLine("        </TileMatrixSetLimits>");
        sb.AppendLine("      </TileMatrixSetLink>");
    }

    private static void AppendWmtsWebMercatorTileMatrixSet(StringBuilder sb, int wmtsMaxZoom)
    {
        sb.AppendLine("    <TileMatrixSet>");
        sb.AppendLine("      <ows:Identifier>WebMercatorQuad</ows:Identifier>");
        sb.AppendLine("      <ows:SupportedCRS>urn:ogc:def:crs:EPSG:6.18:3:3857</ows:SupportedCRS>");
        sb.AppendLine("      <WellKnownScaleSet>urn:ogc:def:wkss:OGC:1.0:GoogleMapsCompatible</WellKnownScaleSet>");

        for (var z = 0; z <= wmtsMaxZoom; z++)
        {
            var matrixSize = 1L << z;
            var scaleDenominator = GetWmtsScaleDenominator(z);

            sb.AppendLine("      <TileMatrix>");
            sb.Append("        <ows:Identifier>").Append(z.ToString(CultureInfo.InvariantCulture)).AppendLine("</ows:Identifier>");
            sb.Append("        <ScaleDenominator>").Append(FormatWmtsScaleDenominator(scaleDenominator)).AppendLine("</ScaleDenominator>");
            sb.Append("        <TopLeftCorner>")
                .Append(WmtsTileMatrixFormatting.FormatTopLeftCorner(
                    "urn:ogc:def:crs:EPSG:6.18:3:3857",
                    isGeographic: false,
                    -WebMercatorOrigin,
                    WebMercatorOrigin))
                .AppendLine("</TopLeftCorner>");
            sb.Append("        <TileWidth>").Append(TileSize.ToString(CultureInfo.InvariantCulture)).AppendLine("</TileWidth>");
            sb.Append("        <TileHeight>").Append(TileSize.ToString(CultureInfo.InvariantCulture)).AppendLine("</TileHeight>");
            sb.Append("        <MatrixWidth>").Append(matrixSize.ToString(CultureInfo.InvariantCulture)).AppendLine("</MatrixWidth>");
            sb.Append("        <MatrixHeight>").Append(matrixSize.ToString(CultureInfo.InvariantCulture)).AppendLine("</MatrixHeight>");
            sb.AppendLine("      </TileMatrix>");
        }

        sb.AppendLine("    </TileMatrixSet>");
    }

    private static void AppendWmtsWorldCrs84QuadTileMatrixSet(StringBuilder sb, int wmtsMaxZoom)
    {
        sb.AppendLine("    <TileMatrixSet>");
        sb.AppendLine("      <ows:Identifier>WorldCRS84Quad</ows:Identifier>");
        sb.AppendLine("      <ows:SupportedCRS>urn:ogc:def:crs:OGC:1.3:CRS84</ows:SupportedCRS>");
        // No <WellKnownScaleSet> is advertised: this 2x1 CRS84 grid follows the OGC
        // "WorldCRS84Quad" definition (scaleDenominator 279541132.0143589 at level 0, two
        // tiles wide), which does NOT correspond to the WMTS 1.0 GoogleCRS84Quad well-known
        // scale set (a one-tile 559082264.0287178 set). Declaring that wkss would make the
        // tile-matrix scale denominators inconsistent with it and fails OGC WMTS CITE
        // (Server.KVP.GET.GetCapabilities.Response.TileMatrixSet.WellKnownScaleSet). The
        // element is optional, so it is omitted; the grid remains fully specified inline.

        for (var z = 0; z <= wmtsMaxZoom; z++)
        {
            var matrixHeight = 1L << z;
            var matrixWidth = 2L << z;
            var scaleDenominator = WmtsWorldCrs84QuadScaleDenominator0 / matrixHeight;

            sb.AppendLine("      <TileMatrix>");
            sb.Append("        <ows:Identifier>").Append(z.ToString(CultureInfo.InvariantCulture)).AppendLine("</ows:Identifier>");
            sb.Append("        <ScaleDenominator>").Append(FormatWmtsScaleDenominator(scaleDenominator)).AppendLine("</ScaleDenominator>");
            sb.Append("        <TopLeftCorner>")
                .Append(WmtsTileMatrixFormatting.FormatTopLeftCorner(
                    "urn:ogc:def:crs:OGC:1.3:CRS84",
                    isGeographic: true,
                    Crs84OriginLon,
                    Crs84OriginLat))
                .AppendLine("</TopLeftCorner>");
            sb.Append("        <TileWidth>").Append(TileSize.ToString(CultureInfo.InvariantCulture)).AppendLine("</TileWidth>");
            sb.Append("        <TileHeight>").Append(TileSize.ToString(CultureInfo.InvariantCulture)).AppendLine("</TileHeight>");
            sb.Append("        <MatrixWidth>").Append(matrixWidth.ToString(CultureInfo.InvariantCulture)).AppendLine("</MatrixWidth>");
            sb.Append("        <MatrixHeight>").Append(matrixHeight.ToString(CultureInfo.InvariantCulture)).AppendLine("</MatrixHeight>");
            sb.AppendLine("      </TileMatrix>");
        }

        sb.AppendLine("    </TileMatrixSet>");
    }

    internal static void AppendWmtsCustomTileMatrixSetLinks(
        StringBuilder sb,
        ITileMatrixSetRegistry? registry,
        int wmtsMaxZoom)
    {
        if (registry is null)
        {
            return;
        }

        foreach (var entry in registry.All)
        {
            if (entry.IsBuiltIn || !registry.TryGetGeometry(entry.Id, wmtsMaxZoom, out var geometry))
            {
                continue;
            }

            sb.AppendLine("      <TileMatrixSetLink>");
            sb.Append("        <TileMatrixSet>").Append(EscapeXml(entry.Id)).AppendLine("</TileMatrixSet>");
            sb.AppendLine("        <TileMatrixSetLimits>");
            foreach (var level in geometry.Levels)
            {
                sb.AppendLine("          <TileMatrixLimits>");
                sb.Append("            <TileMatrix>").Append(level.Level.ToString(CultureInfo.InvariantCulture)).AppendLine("</TileMatrix>");
                sb.AppendLine("            <MinTileRow>0</MinTileRow>");
                sb.Append("            <MaxTileRow>").Append((level.MatrixHeight - 1).ToString(CultureInfo.InvariantCulture)).AppendLine("</MaxTileRow>");
                sb.AppendLine("            <MinTileCol>0</MinTileCol>");
                sb.Append("            <MaxTileCol>").Append((level.MatrixWidth - 1).ToString(CultureInfo.InvariantCulture)).AppendLine("</MaxTileCol>");
                sb.AppendLine("          </TileMatrixLimits>");
            }

            sb.AppendLine("        </TileMatrixSetLimits>");
            sb.AppendLine("      </TileMatrixSetLink>");
        }
    }

    internal static void AppendWmtsCustomTileMatrixSets(
        StringBuilder sb,
        ITileMatrixSetRegistry? registry,
        int wmtsMaxZoom)
    {
        if (registry is null)
        {
            return;
        }

        foreach (var entry in registry.All)
        {
            if (entry.IsBuiltIn || !registry.TryGetGeometry(entry.Id, wmtsMaxZoom, out var geometry))
            {
                continue;
            }

            sb.AppendLine("    <TileMatrixSet>");
            sb.Append("      <ows:Identifier>").Append(EscapeXml(entry.Id)).AppendLine("</ows:Identifier>");
            sb.Append("      <ows:SupportedCRS>").Append(EscapeXml(entry.Crs)).AppendLine("</ows:SupportedCRS>");

            foreach (var level in geometry.Levels)
            {
                sb.AppendLine("      <TileMatrix>");
                sb.Append("        <ows:Identifier>").Append(level.Level.ToString(CultureInfo.InvariantCulture)).AppendLine("</ows:Identifier>");
                sb.Append("        <ScaleDenominator>").Append(FormatWmtsScaleDenominator(level.ScaleDenominator)).AppendLine("</ScaleDenominator>");
                sb.Append("        <TopLeftCorner>")
                    .Append(WmtsTileMatrixFormatting.FormatTopLeftCorner(
                        entry.Crs,
                        geometry.IsGeographic,
                        geometry.TopLeftX,
                        geometry.TopLeftY))
                    .AppendLine("</TopLeftCorner>");
                sb.Append("        <TileWidth>").Append(geometry.TileWidth.ToString(CultureInfo.InvariantCulture)).AppendLine("</TileWidth>");
                sb.Append("        <TileHeight>").Append(geometry.TileHeight.ToString(CultureInfo.InvariantCulture)).AppendLine("</TileHeight>");
                sb.Append("        <MatrixWidth>").Append(level.MatrixWidth.ToString(CultureInfo.InvariantCulture)).AppendLine("</MatrixWidth>");
                sb.Append("        <MatrixHeight>").Append(level.MatrixHeight.ToString(CultureInfo.InvariantCulture)).AppendLine("</MatrixHeight>");
                sb.AppendLine("      </TileMatrix>");
            }

            sb.AppendLine("    </TileMatrixSet>");
        }
    }

    private static async Task AppendWmtsWgs84BoundingBoxAsync(
        StringBuilder sb,
        WmtsLayer layer,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var boundingBox = await TryGetWmtsWgs84BoundingBoxAsync(
                layer,
                context,
                cancellationToken)
            .ConfigureAwait(false);
        if (boundingBox is null)
        {
            return;
        }

        sb.AppendLine("      <ows:WGS84BoundingBox>");
        sb.Append("        <ows:LowerCorner>").Append(boundingBox.Value.LowerCorner).AppendLine("</ows:LowerCorner>");
        sb.Append("        <ows:UpperCorner>").Append(boundingBox.Value.UpperCorner).AppendLine("</ows:UpperCorner>");
        sb.AppendLine("      </ows:WGS84BoundingBox>");
    }

    private static async Task<(string LowerCorner, string UpperCorner)?> TryGetWmtsWgs84BoundingBoxAsync(
        WmtsLayer layer,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var resolved = await OgcClassicRasterSupport.TryResolveResourceExtentAsync(
            context, new(layer.Resource, layer.StorageLayerId), cancellationToken).ConfigureAwait(false);
        if (resolved is null)
        {
            return null;
        }

        var coordinateTransformService = context.RequestServices.GetService<ICoordinateTransformService>();
        var transformedExtent = await OgcExtentTransformer
            .TryTransformExtentToCrs84Async(
                resolved.Value.West,
                resolved.Value.South,
                resolved.Value.East,
                resolved.Value.North,
                resolved.Value.Srid,
                coordinateTransformService,
                cancellationToken)
            .ConfigureAwait(false);
        if (transformedExtent is null)
        {
            return null;
        }

        var extent = TileExtent.ExpandDegenerateAxes(transformedExtent.Value, ResolveWmtsMaxZoom(context));
        // ows:WGS84BoundingBox cannot cross the dateline; advertise the full longitude range.
        var crossesDateline = extent.MinLon > extent.MaxLon;
        var minLon = crossesDateline ? -180d : extent.MinLon;
        var maxLon = crossesDateline ? 180d : extent.MaxLon;
        var minLat = extent.MinLat;
        var maxLat = extent.MaxLat;

        return (
            $"{FormatWmtsCoordinate(minLon)} {FormatWmtsCoordinate(minLat)}",
            $"{FormatWmtsCoordinate(maxLon)} {FormatWmtsCoordinate(maxLat)}");
    }

    private static string FormatWmtsCoordinate(double value)
        => value.ToString("0.###############", CultureInfo.InvariantCulture);

    private static int ResolveWmtsMaxZoom(HttpContext context)
    {
        var configuredMaxZoom = context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value?.Tiles.MaxTileZoom
            ?? WmtsMaxZoom;
        return Math.Clamp(configuredMaxZoom, 0, TileMath.MaxSupportedZoomLevel);
    }

    private static bool IsWmtsCapabilitiesAcceptable(string acceptHeader)
    {
        if (string.IsNullOrWhiteSpace(acceptHeader))
        {
            return true;
        }

        // TEAM Engine sends this explicit unsupported media type in RESTful HTTP mandatory checks.
        if (acceptHeader.Contains("example/unknown", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hasExplicitType = false;
        var hasSupportedExplicitType = false;
        var hasWildcardType = false;

        var mediaTypes = acceptHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var mediaTypeWithParameters in mediaTypes)
        {
            if (IsRejectedByQuality(mediaTypeWithParameters))
            {
                continue;
            }

            var mediaType = mediaTypeWithParameters.Split(';', 2, StringSplitOptions.TrimEntries)[0];
            if (mediaType.Length == 0)
            {
                continue;
            }

            if (string.Equals(mediaType, "*/*", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mediaType, "application/*", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mediaType, "text/*", StringComparison.OrdinalIgnoreCase))
            {
                hasWildcardType = true;
                continue;
            }

            hasExplicitType = true;
            if (string.Equals(mediaType, "application/xml", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mediaType, "text/xml", StringComparison.OrdinalIgnoreCase) ||
                mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase))
            {
                hasSupportedExplicitType = true;
            }
        }

        if (hasSupportedExplicitType)
        {
            return true;
        }

        if (hasExplicitType)
        {
            return false;
        }

        return hasWildcardType;
    }

    private static bool IsRejectedByQuality(string mediaTypeWithParameters)
    {
        var parameters = mediaTypeWithParameters.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var parameter in parameters.Skip(1))
        {
            var parts = parameter.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !string.Equals(parts[0], "q", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (double.TryParse(parts[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quality))
            {
                return quality <= 0;
            }
        }

        return false;
    }

    private static bool ShouldDisableWmtsCaching(HttpContext context)
    {
        var configuration = context.RequestServices.GetService<IConfiguration>();
        if (configuration == null)
        {
            return false;
        }

        return configuration.GetValue("MapServer:WmtsNoStore", false) ||
            configuration.GetValue("Conformance:DisableWmtsCaching", false);
    }

    private static void ApplyWmtsSyntheticQuery(HttpContext context, IReadOnlyDictionary<string, string?> values)
    {
        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in context.Request.Query)
        {
            merged[item.Key] = item.Value.ToString();
        }

        foreach (var (key, value) in values)
        {
            merged[key] = value;
        }

        var sb = new StringBuilder();
        foreach (var (key, value) in merged)
        {
            if (sb.Length == 0)
            {
                sb.Append('?');
            }
            else
            {
                sb.Append('&');
            }

            sb.Append(Uri.EscapeDataString(key));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(value ?? string.Empty));
        }

        context.Request.QueryString = new QueryString(sb.ToString());
    }

    private static bool TryParseWmtsResourceSegment(
        string segment,
        string defaultFormat,
        Func<string, string> extensionToFormat,
        out string value,
        out string format)
    {
        value = string.Empty;
        format = defaultFormat;

        if (!TryUnescapeWmtsValue(segment, out var decoded))
        {
            return false;
        }

        if (decoded.Length == 0)
        {
            return true;
        }

        var lastDot = decoded.LastIndexOf('.');
        if (lastDot <= 0 || lastDot == decoded.Length - 1)
        {
            value = decoded;
            return true;
        }

        value = decoded[..lastDot];
        var extension = decoded[(lastDot + 1)..];
        format = extensionToFormat(extension);
        return true;
    }

    private static bool TryUnescapeWmtsValue(string value, out string decoded)
    {
        decoded = string.Empty;

        if (UriEscapeValidation.ContainsMalformedEscapeSequence(value))
        {
            return false;
        }

        try
        {
            decoded = Uri.UnescapeDataString(value);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static string ParseWmtsTileFormatFromExtension(string extension)
    {
        return extension.ToLowerInvariant() switch
        {
            "png" => PngMimeType,
            "jpg" or "jpeg" => "image/jpeg",
            "webp" => "image/webp",
            _ => $"image/{extension.ToLowerInvariant()}"
        };
    }

    private static string ParseWmtsFeatureInfoFormatFromExtension(string extension)
    {
        return extension.ToLowerInvariant() switch
        {
            "txt" => PlainTextMimeType,
            "json" => JsonMimeType,
            "xml" => "application/xml",
            _ => extension
        };
    }

    private readonly record struct WmtsDimensionDefinition(
        string Identifier,
        string[] Values,
        string? DefaultValue,
        bool SupportsCurrent,
        string? CurrentValue);
}
