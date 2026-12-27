// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    private const string WmsGmlFeatureInfoSchema = """
        <?xml version="1.0" encoding="UTF-8"?>
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" elementFormDefault="unqualified">
          <xs:element name="msGMLOutput">
            <xs:complexType>
              <xs:sequence>
                <xs:any namespace="##any" processContents="lax" minOccurs="0" maxOccurs="unbounded" />
              </xs:sequence>
            </xs:complexType>
          </xs:element>
        </xs:schema>
        """;

    private static IResult? FindNonQueryableWmsLayerError(HttpContext context, WmsLayer[] queryLayers)
    {
        foreach (var queryLayer in queryLayers)
        {
            if (OgcClassicRasterSupport.IsRasterResource(queryLayer.Resource))
            {
                return CreateWmsServiceException(
                    context,
                    "LayerNotQueryable",
                    $"Layer '{GetWmsLayerDisplayName(queryLayer)}' is not queryable.");
            }
        }

        return null;
    }

    // Identify answers only for what GetMap draws at the same scale: a layer whose style is out of
    // zoom range at this BBOX and size returns no features.
    private readonly record struct WmsRequestScale(HttpContext Context, RenderZoom Zoom);

    private static async Task<bool> IsWmsLayerDrawnAtScaleAsync(
        WmsRequestScale scale,
        WmsLayer layer,
        CancellationToken cancellationToken)
    {
        var services = scale.Context.RequestServices;
        var styleSources = new RasterStyleSources(
            services.GetRequiredService<ILayerStyleCatalog>(),
            services.GetService<IGeoServicesStyleConverter>());
        var stylePlan = await GetRasterStylePlanAsync(
            styleSources,
            layer.Resource,
            layer.StorageLayerId,
            cancellationToken).ConfigureAwait(false);
        return StyleTranslator.IsAnyLayerInZoomRange(stylePlan.StyleLayers, scale.Zoom);
    }

    private static async Task<IResult> HandleWmsGetFeatureInfo(
        HttpContext context,
        MetadataV2Service service,
        WmsLayer[] accessibleLayers,
        string serviceId,
        ILogger logger)
    {
        SharedCacheResponse.UseClass(context, ResponseCacheClass.FeatureQuery);
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        OgcClassicLog.WmsRequested(logger, serviceId, "GetFeatureInfo");
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.FeatureIdentify, ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OgcMaps);
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "wms-getfeatureinfo");

        var query = context.Request.Query;

        if (!TryGetRequiredQueryValue(query, "LAYERS", out var layersParam) ||
            !TryParseCsvTokens(layersParam, allowEmptyTokens: false, out var mapLayerTokens))
        {
            return CreateWmsServiceException(context, "MissingParameterValue", "LAYERS parameter is required.");
        }

        if (!TryGetRequiredQueryValue(query, "QUERY_LAYERS", out var queryLayersParam) ||
            !TryParseCsvTokens(queryLayersParam, allowEmptyTokens: false, out var queryLayerTokens))
        {
            return CreateWmsServiceException(context, "MissingParameterValue", "QUERY_LAYERS parameter is required.");
        }

        var maxLayers = GetWmsMaxLayersPerRequest(context);
        var layerCountError = ValidateWmsLayerTokenCount(context, "LAYERS", mapLayerTokens.Length, maxLayers)
            ?? ValidateWmsLayerTokenCount(context, "QUERY_LAYERS", queryLayerTokens.Length, maxLayers);
        if (layerCountError != null)
        {
            return layerCountError;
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

        var crsValue = GetQueryValue(query, "CRS");
        if (string.IsNullOrWhiteSpace(crsValue))
        {
            crsValue = GetQueryValue(query, "SRS");
        }

        if (!TryParseWmsCrs(crsValue, out var requestSrid, out var normalizedCrs))
        {
            return CreateWmsServiceException(context, "InvalidCRS", "Invalid or missing CRS/SRS parameter.");
        }

        if (!TryParseWmsBbox(bboxValue, normalizedCrs, versionValue, out var requestedExtent))
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", "Invalid BBOX parameter. Expected format: xmin,ymin,xmax,ymax.");
        }

        // BH6-010: Use the same lenient intersection check GetMap uses rather than the
        // strict containment check. A BBOX that extends outside CRS bounds but still
        // intersects it renders fine in GetMap; GetFeatureInfo must not reject it with 400
        // when GetMap would succeed. Any out-of-bounds click geometry is clamped during
        // feature query rather than rejected at the validation gate.
        if (!DoesExtentIntersectCrsBounds(requestedExtent, normalizedCrs))
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", "BBOX is outside the valid range for the requested CRS.");
        }

        if (!TryGetRequiredQueryValue(query, "WIDTH", out var widthValue))
        {
            return CreateWmsServiceException(context, "MissingParameterValue", "WIDTH parameter is required.");
        }

        if (!int.TryParse(widthValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var imageWidth) ||
            imageWidth <= 0 || imageWidth > WmsMaxImageDimension)
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", $"WIDTH must be an integer between 1 and {WmsMaxImageDimension.ToString(CultureInfo.InvariantCulture)}.");
        }

        if (!TryGetRequiredQueryValue(query, "HEIGHT", out var heightValue))
        {
            return CreateWmsServiceException(context, "MissingParameterValue", "HEIGHT parameter is required.");
        }

        if (!int.TryParse(heightValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var imageHeight) ||
            imageHeight <= 0 || imageHeight > WmsMaxImageDimension)
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", $"HEIGHT must be an integer between 1 and {WmsMaxImageDimension.ToString(CultureInfo.InvariantCulture)}.");
        }

        var exceptionsValue = GetQueryValue(query, "EXCEPTIONS");
        if (!IsSupportedWmsXmlExceptionFormat(exceptionsValue))
        {
            return CreateWmsServiceException(context, "InvalidFormat", "Unsupported EXCEPTIONS format. GetFeatureInfo supports only XML exception formats.");
        }

        var isWms111 = IsWms111Version(versionValue);
        var pointParameters = isWms111 ? "X/Y" : "I/J";
        var xRaw = GetQueryValue(query, isWms111 ? "X" : "I");
        var yRaw = GetQueryValue(query, isWms111 ? "Y" : "J");
        if (string.IsNullOrWhiteSpace(xRaw) || string.IsNullOrWhiteSpace(yRaw))
        {
            var altX = GetQueryValue(query, isWms111 ? "I" : "X");
            var altY = GetQueryValue(query, isWms111 ? "J" : "Y");
            if (!string.IsNullOrWhiteSpace(altX) || !string.IsNullOrWhiteSpace(altY))
            {
                return CreateWmsServiceException(context, "InvalidPoint", $"{pointParameters} must be within the request image dimensions.");
            }

            return CreateWmsServiceException(context, "MissingParameterValue", $"{pointParameters} parameters are required.");
        }

        if (!int.TryParse(xRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pixelX) ||
            !int.TryParse(yRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pixelY))
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", $"{pointParameters} must be integers.");
        }

        if (pixelX < 0 || pixelX >= imageWidth || pixelY < 0 || pixelY >= imageHeight)
        {
            return CreateWmsServiceException(context, "InvalidPoint", $"{pointParameters} must be within the request image dimensions.");
        }

        if (!TryResolveWmsRequestedLayers(accessibleLayers, mapLayerTokens, out var mapLayers, out var unresolvedMapLayer))
        {
            var layerLabel = string.IsNullOrWhiteSpace(unresolvedMapLayer) ? "requested layer" : unresolvedMapLayer;
            return CreateWmsServiceException(context, "LayerNotDefined", $"Layer '{layerLabel}' is not defined.");
        }

        if (!TryResolveWmsRequestedLayers(accessibleLayers, queryLayerTokens, out var queryLayers, out var unresolvedQueryLayer))
        {
            var layerLabel = string.IsNullOrWhiteSpace(unresolvedQueryLayer) ? "requested layer" : unresolvedQueryLayer;
            return CreateWmsServiceException(context, "LayerNotDefined", $"Layer '{layerLabel}' is not defined.");
        }

        // Query each published layer once: repeated QUERY_LAYERS tokens would otherwise repeat
        // the temporal resolution and the identify scan per token. Layers that publish the same
        // dataset stay apart, because each has its own name and filter.
        queryLayers = [.. queryLayers.DistinctBy(layer => layer.Publication.Metadata.Id)];
        if (queryLayers.Length == 1)
        {
            SharedCacheResponse.UsePublication(context, service, queryLayers[0].Publication);
        }

        var mapPublicationIds = mapLayers.Select(layer => layer.Publication.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        if (queryLayers.Any(layer => !mapPublicationIds.Contains(layer.Publication.Metadata.Id)))
        {
            return CreateWmsServiceException(context, "LayerNotDefined", "QUERY_LAYERS must be a subset of LAYERS.");
        }

        if (FindNonQueryableWmsLayerError(context, queryLayers) is { } nonQueryableError)
        {
            return nonQueryableError;
        }

        if (NormalizeWmsFeatureInfoFormat(GetQueryValue(query, "INFO_FORMAT")) is not { } infoFormat)
        {
            return CreateWmsServiceException(context, "InvalidFormat", "Unsupported INFO_FORMAT. Supported values are text/plain, text/html, application/vnd.ogc.gml, and application/json.");
        }

        var filterResult = TryParseWmsLayerFilters(context, query, mapLayers);
        if (filterResult.Error != null)
        {
            return filterResult.Error;
        }
        // LAYERS may repeat a layer; the first occurrence supplies its filter.
        var filtersByPublicationId = filterResult.Filters is null
            ? null
            : mapLayers
                .Select((layer, index) => (PublicationId: layer.Publication.Metadata.Id, Filter: filterResult.Filters[index]))
                .Where(item => item.Filter is not null)
                .GroupBy(item => item.PublicationId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Filter, StringComparer.Ordinal);

        // Apply the TIME dimension to identify, mirroring GetMap. Ignoring TIME here would
        // make identify on a time-enabled layer return features across all times while GetMap
        // shows the selected instant (and would silently accept an invalid TIME instead of
        // raising InvalidDimensionValue). Parsed against queryLayers so each queried layer
        // gets its own temporal filter slot.
        var featureReader = context.RequestServices.GetRequiredService<IFeatureReader>();
        var temporalResult = await TryResolveWmsLayerTemporalFiltersAsync(
            context,
            query,
            queryLayers,
            featureReader,
            logger,
            cancellationToken).ConfigureAwait(false);
        if (temporalResult.Error != null)
        {
            return temporalResult.Error;
        }
        AppendWmsWarnings(context, temporalResult.Warnings);

        var temporalFiltersByPublicationId = temporalResult.Filters is null
            ? null
            : queryLayers
                .Select((layer, index) => (PublicationId: layer.Publication.Metadata.Id, Filter: temporalResult.Filters[index]))
                .Where(item => item.Filter is not null)
                .GroupBy(item => item.PublicationId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Filter, StringComparer.Ordinal);

        var (sqlQueryParametersByPublicationId, sqlQueryParamError) = TryResolveWmsFeatureInfoSqlQueryParameters(
            context, query, queryLayers);
        if (sqlQueryParamError is not null)
        {
            return sqlQueryParamError;
        }

        var featureCount = DefaultFeatureInfoCount;
        var featureCountRaw = GetQueryValue(query, "FEATURE_COUNT");
        if (!string.IsNullOrWhiteSpace(featureCountRaw) &&
            (!int.TryParse(featureCountRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out featureCount) || featureCount <= 0))
        {
            if (isWms111)
            {
                return CreateWmsServiceException(context, "InvalidParameterValue", "FEATURE_COUNT must be a positive integer.");
            }

            featureCount = DefaultFeatureInfoCount;
        }

        // Use the wrap-aware effective width so a dateline-crossing geographic BBOX (minX > maxX,
        // which GetMap supports via BuildTransform/GetEffectiveWidth) maps pixels to coordinates
        // correctly instead of producing a negative width, a mirrored click point, and a negative
        // tolerance. The inverse of GetMap's NormalizeLongitude can land past the +limit
        // edge, so fold it back into the canonical world range.
        var mapWidth = CoordinateTransformer.GetEffectiveWidth(requestedExtent);
        var mapHeight = requestedExtent.MaxY - requestedExtent.MinY;
        var mapX = ComputeGetFeatureInfoMapX(requestedExtent, pixelX, imageWidth);
        var mapY = requestedExtent.MaxY - (((pixelY + 0.5) / imageHeight) * mapHeight);

        var click = new WmsClick((mapX, mapY), (mapWidth / imageWidth, mapHeight / imageHeight));

        // FEATURE_COUNT counts features per layer in WMS 1.3.0 and per response in 1.1.1.
        var remaining = isWms111 ? Math.Min(featureCount, WmsMaxFeatureInfoFeatures) : WmsMaxFeatureInfoFeatures;
        var unansweredLayers = queryLayers.Length;
        var scale = new WmsRequestScale(context, await DeriveRenderZoomAsync(
            context, requestedExtent, requestSrid, imageWidth, imageHeight, cancellationToken).ConfigureAwait(false));

        var plainText = new StringBuilder();
        var jsonFeatures = new List<OgcClassicFeatureInfoFeature>();
        var gmlFeatures = new List<OgcClassicFeatureInfoFeature>();
        var htmlFeatures = new List<WmsPopupHtmlFormatter.FeatureEntry>();

        foreach (var layer in queryLayers)
        {
            if (remaining <= 0)
            {
                break;
            }

            var layerLimit = isWms111
                ? remaining
                : Math.Min(featureCount, Math.Max(1, remaining / unansweredLayers));
            unansweredLayers--;

            if (!await IsWmsLayerDrawnAtScaleAsync(scale, layer, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }
            // Per-layer source SRID — see MetadataV2SpatialExtensions.ResolveSrid for the resolution order.
            var serviceSrid = service.ResolveSrid(layer.Resource);
            var hiddenFields = layer.Resource.HiddenSchemaFieldNames();

            var featureQuery = new FeatureQuery
            {
                SqlFilter = filtersByPublicationId != null && filtersByPublicationId.TryGetValue(layer.Publication.Metadata.Id, out var sqlFilter)
                    ? sqlFilter
                    : null,
                TemporalFilter = temporalFiltersByPublicationId != null
                    && temporalFiltersByPublicationId.TryGetValue(layer.Publication.Metadata.Id, out var temporalFilter)
                    ? temporalFilter
                    : null,
                SqlQueryParameters = FindSqlQueryParameters(sqlQueryParametersByPublicationId, layer.Publication.Metadata.Id),
                SpatialReferenceSrid = serviceSrid,
                OutputSrid = requestSrid
            };

            // IFeatureReader.QueryAsync is keyed by the int storage layer handle. V2
            // resolves that off the publication; passing publication.LayerIndex here
            // would address the wrong table when the protocol-facing index differs
            // from the storage handle (the common case once a graph has migrated its
            // bindings). Matches the resolution order the WMTS V2 port uses.
            var layerReader = await ResolveLayerReaderAsync(
                context,
                layer,
                featureReader,
                cancellationToken).ConfigureAwait(false);
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
            var (nearest, clickExtentError) = await QueryNearestFeaturesAsync(
                context,
                new WmsFeatureInfoTarget
                {
                    Reader = layerReader,
                    StorageLayerId = layer.StorageLayerId,
                    Query = featureQuery,
                    Limit = layerLimit,
                    Click = click,
                    RequestSrid = requestSrid,
                },
                cancellationToken).ConfigureAwait(false);
            if (clickExtentError is not null)
            {
                return CreateWmsServiceException(context, "InvalidCRS", clickExtentError);
            }

            remaining -= nearest.Count;
            foreach (var item in nearest)
            {
                var layerName = GetWmsLayerDisplayName(layer);
                var attributes = BuildVisibleFeatureInfoAttributes(item, hiddenFields);

                if (string.Equals(infoFormat, JsonMimeType, StringComparison.OrdinalIgnoreCase))
                {
                    jsonFeatures.Add(new OgcClassicFeatureInfoFeature
                    {
                        Layer = layerName,
                        Attributes = attributes
                    });
                    continue;
                }

                if (string.Equals(infoFormat, GmlFeatureInfoMimeType, StringComparison.OrdinalIgnoreCase))
                {
                    gmlFeatures.Add(new OgcClassicFeatureInfoFeature
                    {
                        Layer = layerName,
                        Attributes = attributes
                    });
                    continue;
                }

                if (string.Equals(infoFormat, HtmlMimeType, StringComparison.OrdinalIgnoreCase))
                {
                    htmlFeatures.Add(new WmsPopupHtmlFormatter.FeatureEntry(layerName, layer.Resource, attributes));
                    continue;
                }

                plainText.Append("Layer=").Append(layerName).AppendLine();
                foreach (var attribute in attributes.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                {
                    plainText.Append(attribute.Key)
                        .Append('=')
                        .Append(FormatFeatureInfoValue(attribute.Value))
                        .AppendLine();
                }

                plainText.AppendLine();
            }
        }

        if (string.Equals(infoFormat, JsonMimeType, StringComparison.OrdinalIgnoreCase))
        {
            var payload = new OgcClassicFeatureInfoResponse
            {
                Features = [.. jsonFeatures]
            };

            return Results.Json(payload, OgcClassicJsonContext.Default.OgcClassicFeatureInfoResponse, contentType: JsonMimeType);
        }

        if (string.Equals(infoFormat, GmlFeatureInfoMimeType, StringComparison.OrdinalIgnoreCase))
        {
            // The schema location names the endpoint and WMS version that answered this request.
            // This handler serves both the MapServer mount and the OGC mount,
            // and a fixed MapServer/1.1.1 location sent a 1.3.0 response from the OGC mount to a
            // different endpoint and protocol version, one that is unreachable when only WMS is
            // enabled. BaseUrlResolver already includes PathBase, so only the matched route path is
            // appended; the version is the canonical constant for the version already validated.
            var baseUrl = BaseUrlResolver.GetBaseUrl(context).TrimEnd('/');
            var schemaVersion = IsWms111Version(versionValue) ? Wms111Version : Wms13Version;
            var schemaUrl =
                $"{baseUrl}{context.Request.Path.ToUriComponent()}"
                + $"?SERVICE=WMS&VERSION={schemaVersion}&REQUEST={WmsGmlFeatureInfoSchemaRequest}";
            var gml = BuildWmsGmlFeatureInfo(gmlFeatures, schemaUrl);
            return Results.Content(gml, GmlFeatureInfoMimeType, Encoding.UTF8, StatusCodes.Status200OK);
        }

        var body = plainText.Length > 0
            ? plainText.ToString().TrimEnd()
            : "No features found.";
        return string.Equals(infoFormat, HtmlMimeType, StringComparison.OrdinalIgnoreCase)
            ? Results.Content(WmsPopupHtmlFormatter.BuildHtml(htmlFeatures), HtmlMimeType, Encoding.UTF8, StatusCodes.Status200OK)
            : Results.Content(body, PlainTextMimeType, Encoding.UTF8, StatusCodes.Status200OK);
    }

    internal static double ComputeGetFeatureInfoMapX(SkiaMapRenderer.RenderExtent extent, double pixelX, int imageWidth)
    {
        var effectiveWidth = CoordinateTransformer.GetEffectiveWidth(extent);
        var normalizedMapX = extent.MinX + (((pixelX + 0.5) / imageWidth) * effectiveWidth);
        return FoldWrappedLongitude(normalizedMapX, extent);
    }

    private static double FoldWrappedLongitude(double value, SkiaMapRenderer.RenderExtent extent)
    {
        if (CoordinateTransformer.TryGetWrappedWorldWidth(extent, out var worldWidth))
        {
            var halfWidth = worldWidth / 2.0;
            if (value > halfWidth)
            {
                value -= worldWidth;
            }
        }

        return value;
    }

    private static string BuildWmsGmlFeatureInfo(
        IReadOnlyList<OgcClassicFeatureInfoFeature> features,
        string schemaUrl)
    {
        var sb = new StringBuilder(512);
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.Append("<msGMLOutput xmlns:gml=\"http://www.opengis.net/gml\" ")
            .Append("xmlns:xlink=\"http://www.w3.org/1999/xlink\" ")
            .Append("xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" ")
            .Append("xsi:noNamespaceSchemaLocation=\"")
            .Append(EscapeXml(schemaUrl))
            .AppendLine("\">");

        foreach (var feature in features)
        {
            var layerElement = ToGmlElementName(feature.Layer);
            sb.Append("  <").Append(layerElement).Append("_layer>").AppendLine();
            sb.Append("    <").Append(layerElement).Append("_feature>").AppendLine();
            sb.Append("      <gml:name>")
                .Append(EscapeXml(feature.Layer))
                .AppendLine("</gml:name>");

            foreach (var attribute in feature.Attributes.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                var element = ToGmlElementName(attribute.Key);
                sb.Append("      <")
                    .Append(element)
                    .Append('>')
                    .Append(EscapeXml(FormatFeatureInfoValue(attribute.Value)))
                    .Append("</")
                    .Append(element)
                    .AppendLine(">");
            }

            sb.Append("    </").Append(layerElement).Append("_feature>").AppendLine();
            sb.Append("  </").Append(layerElement).Append("_layer>").AppendLine();
        }

        sb.AppendLine("</msGMLOutput>");
        return sb.ToString();
    }

    private static string BuildWmsGmlFeatureInfoSchema() => WmsGmlFeatureInfoSchema;

    private static string ToGmlElementName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "field";
        }

        var colon = name.LastIndexOf(':');
        var local = colon >= 0 && colon < name.Length - 1 ? name[(colon + 1)..] : name;

        var sb = new StringBuilder(local.Length);
        foreach (var ch in local)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.' ? ch : '_');
        }

        var candidate = sb.ToString().Trim('_');
        if (candidate.Length == 0)
        {
            return "field";
        }

        if (!char.IsLetter(candidate[0]) && candidate[0] != '_')
        {
            candidate = "_" + candidate;
        }

        return candidate;
    }
}
