// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Services;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Protocols.Ogc.Classic.Wms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MetadataV2TemporalRange = Honua.Infrastructure.Helpers.TemporalExtentHelpers.MetadataV2TemporalRange;
using static Honua.Infrastructure.Helpers.DelimitedParameterHelpers;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wmts;

internal static partial class WmtsRequestHandlers
{
    private readonly record struct CatalogWmtsRenderInput(
        MetadataV2Graph Graph,
        IReadOnlyList<CatalogWmtsLayer> Layers,
        CancellationToken CancellationToken);

    private sealed record CatalogWmtsLayerEntry
    {
        public required CatalogWmtsLayer Item { get; init; }
        public required MetadataV2Graph Graph { get; init; }
        public required int MaxZoom { get; init; }
        public MetadataV2TemporalRange? TemporalRange { get; init; }
    }

    private readonly record struct CatalogWmtsLayer(
        MetadataV2Service Service,
        WmtsLayer Layer,
        string QualifiedName)
    {
        public WmtsBoundingBoxCorners? BoundingBox { get; init; }
    }

    internal static async Task<IResult> HandleCatalogWmts(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var validationError = ValidateCatalogWmtsQuery(context);
        if (validationError is not null)
        {
            return validationError;
        }

        if (!IsWmtsCapabilitiesAcceptable(context.Request.Headers.Accept.ToString()))
        {
            return Results.StatusCode(StatusCodes.Status406NotAcceptable);
        }

        var graphProvider = context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(
                context, ServiceResourceValidationHelpers.ServiceCatalogUnavailableMessage, retryable: true);
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var accessibleLayers = await CollectAccessibleCatalogWmtsLayersAsync(context, snapshot, cancellationToken)
            .ConfigureAwait(false);
        var layers = await PrepareCatalogWmtsCapabilitiesLayersAsync(context, accessibleLayers, cancellationToken)
            .ConfigureAwait(false);
        return await RenderCatalogWmtsCapabilitiesAsync(
            context, new CatalogWmtsRenderInput(snapshot.Graph, layers, cancellationToken)).ConfigureAwait(false);
    }

    private static IResult? ValidateWmtsCapabilitiesVersion(HttpContext context, IQueryCollection query)
    {
        var acceptVersions = GetQueryValue(query, "ACCEPTVERSIONS");
        if (!string.IsNullOrWhiteSpace(acceptVersions))
        {
            if (HasEmptyCommaSeparatedToken(acceptVersions))
            {
                return CreateWmtsExceptionReport(
                    context,
                    "InvalidParameterValue",
                    "acceptVersions",
                    "ACCEPTVERSIONS contains an empty version value.");
            }

            var versions = acceptVersions
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!versions.Contains(WmtsVersion, StringComparer.OrdinalIgnoreCase))
            {
                return CreateWmtsExceptionReport(
                    context,
                    "VersionNegotiationFailed",
                    null,
                    "Only WMTS version 1.0.0 is supported.");
            }
        }

        var version = GetQueryValue(query, "VERSION");
        if (!string.IsNullOrWhiteSpace(version) &&
            !string.Equals(version, WmtsVersion, StringComparison.OrdinalIgnoreCase))
        {
            return CreateWmtsExceptionReport(
                context,
                "InvalidParameterValue",
                "version",
                $"VERSION must be {WmtsVersion}.");
        }

        return null;
    }

    private static IResult? ValidateCatalogWmtsQuery(HttpContext context)
    {
        var query = context.Request.Query;
        if (query.Count == 0)
        {
            return null;
        }

        var service = GetQueryValue(query, "SERVICE");
        var requestType = GetQueryValue(query, "REQUEST");
        if (!string.IsNullOrWhiteSpace(service) && !string.Equals(service, "WMTS", StringComparison.OrdinalIgnoreCase))
        {
            return CreateWmtsExceptionReport(context, "InvalidParameterValue", "service", "SERVICE must be WMTS.");
        }

        if (string.IsNullOrWhiteSpace(requestType))
        {
            return CreateWmtsExceptionReport(context, "MissingParameterValue", "request", "REQUEST parameter is required.");
        }

        if (!string.Equals(requestType, "GetCapabilities", StringComparison.OrdinalIgnoreCase))
        {
            return CreateWmtsExceptionReport(
                context,
                "OperationNotSupported",
                "request",
                "The catalog WMTS endpoint serves GetCapabilities only; use the per-service WMTS endpoint for tile operations.");
        }

        return ValidateWmtsCapabilitiesVersion(context, query);
    }

    private static async Task<IReadOnlyList<CatalogWmtsLayer>> CollectAccessibleCatalogWmtsLayersAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var services = snapshot.Index.ServicesById.Values
            .Where(static service => ServiceProtocols.IsProtocolEnabled(service, WmtsProtocolName) && MetadataV2MapServerDrawing.UsesCachedDrawing(service))
            .OrderBy(static service => service.EffectivePublicName, StringComparer.Ordinal)
            .ThenBy(static service => service.Metadata.Id, StringComparer.Ordinal)
            .ToArray();
        var prefixes = OgcLayerName.UniqueServicePrefixes(services);
        var result = new List<CatalogWmtsLayer>();

        foreach (var service in services)
        {
            var prefix = prefixes[service.Metadata.Id];
            foreach (var layer in ResolveWmtsLayers(snapshot, service, context))
            {
                if (!layer.Publication.IsAdvertised() || !OgcClassicRasterSupport.IsRenderableResource(layer.Resource))
                {
                    continue;
                }

                if (await AccessPolicyHelpers.IsResourceAccessibleAsync(
                        context, layer.Resource, service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false)
                    && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                        context, layer.Resource, cancellationToken).ConfigureAwait(false) is { } visibleResource)
                {
                    var qualified = WmsRequestHandlers.RequalifyOgcLayerName(prefix, layer.Identifier);
                    result.Add(new CatalogWmtsLayer(service, layer with { Resource = visibleResource }, qualified));
                }
            }
        }

        return result.OrderBy(static item => item.QualifiedName, StringComparer.Ordinal).ToArray();
    }

    private static async Task<IResult> RenderCatalogWmtsCapabilitiesAsync(
        HttpContext context,
        CatalogWmtsRenderInput input)
    {
        var metadata = PublishedMetadataProjection.ForCapabilities(input.Graph, service: null);
        var maxZoom = ResolveWmtsMaxZoom(context);
        var temporalRanges = await PrefetchCatalogWmtsTemporalRangesAsync(context, input).ConfigureAwait(false);
        var baseUrl = BaseUrlResolver.GetBaseUrl(context).TrimEnd('/');
        var kvpPrefix = BaseUrlResolver.PreserveToken(context.Request, $"{baseUrl}/ogc/wmts?");
        var mimeType = ResolveWmtsCapabilitiesMimeType(GetQueryValue(context.Request.Query, "ACCEPTFORMATS") ?? string.Empty);
        var sb = PooledTextBuilder.Rent();
        try
        {
            AppendCatalogWmtsHeader(sb, metadata, kvpPrefix);
            var contents = new CatalogWmtsContentsInput(input, maxZoom, temporalRanges);
            AppendCatalogWmtsContents(sb, context, contents);
            sb.AppendLine("</Capabilities>");
            return PooledTextBuilder.ToUtf8Result(sb, mimeType);
        }
        finally
        {
            PooledTextBuilder.Return(sb);
        }
    }

    private readonly record struct CatalogWmtsContentsInput(
        CatalogWmtsRenderInput Render,
        int MaxZoom,
        Dictionary<string, MetadataV2TemporalRange> TemporalRanges);

    private static void AppendCatalogWmtsContents(
        StringBuilder sb,
        HttpContext context,
        CatalogWmtsContentsInput contents)
    {
        var registry = context.RequestServices.GetService<ITileMatrixSetRegistry>();
        sb.AppendLine("  <Contents>");
        foreach (var item in contents.Render.Layers)
        {
            contents.TemporalRanges.TryGetValue(item.Layer.Publication.Metadata.Id, out var layerTemporalRange);
            var entry = new CatalogWmtsLayerEntry
            {
                Item = item,
                Graph = contents.Render.Graph,
                MaxZoom = contents.MaxZoom,
                TemporalRange = layerTemporalRange,
            };
            AppendCatalogWmtsLayer(sb, context, entry);
        }

        AppendWmtsWebMercatorTileMatrixSet(sb, contents.MaxZoom);
        AppendWmtsWorldCrs84QuadTileMatrixSet(sb, contents.MaxZoom);
        AppendWmtsCustomTileMatrixSets(sb, registry, contents.MaxZoom);
        sb.AppendLine("  </Contents>");
    }

    private static async Task<Dictionary<string, MetadataV2TemporalRange>> PrefetchCatalogWmtsTemporalRangesAsync(
        HttpContext context,
        CatalogWmtsRenderInput input)
    {
        var featureReader = context.RequestServices.GetService<IFeatureReader>();
        if (featureReader is null || input.Layers.Count == 0)
        {
            return [];
        }

        var loggerFactory = context.RequestServices.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger(WmtsLoggerCategory);
        WmtsLayerReaderTarget[] targets =
        [
            .. input.Layers.Select(item => new WmtsLayerReaderTarget(item.Service, item.Layer, featureReader)),
        ];
        return await PrefetchWmtsTemporalRangesAsync(context, targets, logger, input.CancellationToken)
            .ConfigureAwait(false);
    }

    private static void AppendCatalogWmtsHeader(StringBuilder sb, MetadataV2ObjectMetadata metadata, string kvpPrefix)
    {
        var title = string.IsNullOrWhiteSpace(metadata.Title) ? "Honua WMTS Catalog" : metadata.Title!;
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine($"<Capabilities xmlns=\"http://www.opengis.net/wmts/1.0\" xmlns:ows=\"http://www.opengis.net/ows/1.1\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" version=\"{WmtsVersion}\" updateSequence=\"{WmtsUpdateSequence}\" xsi:schemaLocation=\"{WmtsCapabilitiesSchemaLocation}\">");
        sb.AppendLine("  <ows:ServiceIdentification>");
        sb.Append("    <ows:Title>").Append(EscapeXml(title)).AppendLine("</ows:Title>");
        if (!string.IsNullOrWhiteSpace(metadata.Description))
            sb.Append("    <ows:Abstract>").Append(EscapeXml(metadata.Description)).AppendLine("</ows:Abstract>");
        foreach (var keywords in CatalogCapabilitiesXml.Keywords(metadata, "http://www.opengis.net/ows/1.1"))
            sb.AppendLine(keywords.ToString());
        sb.AppendLine("    <ows:ServiceType>OGC WMTS</ows:ServiceType>");
        sb.AppendLine("    <ows:ServiceTypeVersion>1.0.0</ows:ServiceTypeVersion>");
        sb.Append("    <ows:Fees>").Append(EscapeXml(metadata.Fees ?? string.Empty)).AppendLine("</ows:Fees>");
        sb.Append("    <ows:AccessConstraints>").Append(EscapeXml(metadata.AccessConstraints ?? string.Empty)).AppendLine("</ows:AccessConstraints>");
        sb.AppendLine("  </ows:ServiceIdentification>");
        sb.AppendLine(CatalogCapabilitiesXml.Provider(metadata, "http://www.opengis.net/ows/1.1").ToString());
        sb.AppendLine("  <ows:OperationsMetadata>");
        sb.AppendLine("    <ows:Operation name=\"GetCapabilities\"><ows:DCP><ows:HTTP>");
        sb.Append("      <ows:Get xlink:href=\"").Append(EscapeXml(kvpPrefix)).AppendLine("\"><ows:Constraint name=\"GetEncoding\"><ows:AllowedValues><ows:Value>KVP</ows:Value></ows:AllowedValues></ows:Constraint></ows:Get>");
        sb.AppendLine("    </ows:HTTP></ows:DCP></ows:Operation>");
        sb.AppendLine("  </ows:OperationsMetadata>");
    }

    private static void AppendCatalogWmtsLayer(
        StringBuilder sb,
        HttpContext context,
        CatalogWmtsLayerEntry entry)
    {
        var item = entry.Item;
        var layer = item.Layer;
        var isQueryable = IsWmtsLayerQueryable(layer);
        var descriptive = DescriptiveMetadataResolver.ForDataset(entry.Graph, new(layer.Resource, item.Service, layer.Publication));
        var dimensions = GetWmtsDimensionDefinitionsFromRange(layer, entry.TemporalRange);
        var dimensionSuffix = BuildWmtsDimensionTemplateSuffix(
            dimensions,
            parameterSeparator: ";",
            escapeAmpersandsForXmlEmbedding: true);

        AppendCatalogWmtsLayerHeader(sb, item, descriptive);
        AppendWmtsWgs84BoundingBox(sb, item.BoundingBox);
        sb.AppendLine("      <Style isDefault=\"true\"><ows:Identifier>default</ows:Identifier></Style>");
        sb.AppendLine("      <Format>image/png</Format>");
        if (isQueryable)
        {
            AppendCatalogWmtsInfoFormats(sb);
        }

        AppendWmtsDimensionElements(sb, dimensions);
        var resourceSpec = new CatalogWmtsLayerResourceSpec
        {
            Entry = entry,
            DimensionSuffix = dimensionSuffix,
            IsQueryable = isQueryable,
        };
        AppendCatalogWmtsLayerResources(sb, context, resourceSpec);
        sb.AppendLine("    </Layer>");
    }

    private sealed record CatalogWmtsLayerResourceSpec
    {
        public required CatalogWmtsLayerEntry Entry { get; init; }
        public required string DimensionSuffix { get; init; }
        public required bool IsQueryable { get; init; }
    }

    private static void AppendCatalogWmtsLayerHeader(
        StringBuilder sb,
        CatalogWmtsLayer item,
        DescriptiveMetadata descriptive)
    {
        var title = string.IsNullOrWhiteSpace(descriptive.Title) ? item.QualifiedName : descriptive.Title;
        sb.AppendLine("    <Layer>");
        sb.Append("      <ows:Title>").Append(EscapeXml(title)).AppendLine("</ows:Title>");
        if (!string.IsNullOrWhiteSpace(descriptive.Description))
            sb.Append("      <ows:Abstract>").Append(EscapeXml(descriptive.Description)).AppendLine("</ows:Abstract>");
        foreach (var keywords in CatalogCapabilitiesXml.PrefixedKeywords(descriptive.Keywords, "http://www.opengis.net/ows/1.1"))
            sb.AppendLine(keywords.ToString());
        sb.Append("      <ows:Identifier>").Append(EscapeXml(item.QualifiedName)).AppendLine("</ows:Identifier>");
    }

    private static void AppendCatalogWmtsLayerResources(
        StringBuilder sb,
        HttpContext context,
        CatalogWmtsLayerResourceSpec spec)
    {
        var entry = spec.Entry;
        var item = entry.Item;
        var registry = context.RequestServices.GetService<ITileMatrixSetRegistry>();
        var baseUrl = BaseUrlResolver.GetBaseUrl(context).TrimEnd('/');
        var restEndpoint = $"{baseUrl}{GeoServicesServiceUrls.CanonicalPath(entry.Graph, item.Service)}/MapServer/WMTS";
        var layerPath = Uri.EscapeDataString(item.Layer.Identifier);
        var basePath = $"{layerPath}/{{Style}}/{{TileMatrixSet}}/{{TileMatrix}}/{{TileRow}}/{{TileCol}}";
        var tileTemplate = BaseUrlResolver.PreserveToken(context.Request, $"{restEndpoint}/{basePath}.png{spec.DimensionSuffix}");

        AppendWmtsTileMatrixSetLink(sb, TileGridKind.WebMercatorQuad, entry.MaxZoom);
        AppendWmtsTileMatrixSetLink(sb, TileGridKind.WorldCrs84Quad, entry.MaxZoom);
        AppendWmtsCustomTileMatrixSetLinks(sb, registry, entry.MaxZoom);
        sb.Append("      <ResourceURL format=\"image/png\" resourceType=\"tile\" template=\"").Append(EscapeXml(tileTemplate)).AppendLine("\" />");
        if (spec.IsQueryable)
        {
            var featureInfoPath = $"{basePath}/{{J}}/{{I}}";
            AppendCatalogWmtsFeatureInfoResources(sb, context.Request, new CatalogWmtsFeatureInfoTemplateInput(restEndpoint, featureInfoPath, spec.DimensionSuffix));
        }
    }

    private sealed record CatalogWmtsFeatureInfoTemplateInput(
        string RestEndpoint,
        string PathSuffix,
        string DimensionSuffix);

    private static void AppendCatalogWmtsInfoFormats(StringBuilder sb)
    {
        sb.AppendLine("      <InfoFormat>text/plain</InfoFormat>");
        sb.AppendLine("      <InfoFormat>application/json</InfoFormat>");
    }

    private static void AppendCatalogWmtsFeatureInfoResources(
        StringBuilder sb,
        HttpRequest request,
        CatalogWmtsFeatureInfoTemplateInput input)
    {
        var textTemplate = BaseUrlResolver.PreserveToken(request, $"{input.RestEndpoint}/{input.PathSuffix}.txt{input.DimensionSuffix}");
        var jsonTemplate = BaseUrlResolver.PreserveToken(request, $"{input.RestEndpoint}/{input.PathSuffix}.json{input.DimensionSuffix}");
        sb.Append("      <ResourceURL format=\"text/plain\" resourceType=\"FeatureInfo\" template=\"").Append(EscapeXml(textTemplate)).AppendLine("\" />");
        sb.Append("      <ResourceURL format=\"application/json\" resourceType=\"FeatureInfo\" template=\"").Append(EscapeXml(jsonTemplate)).AppendLine("\" />");
    }
}
