// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Authorization.Domain;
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
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wmts;

internal static partial class WmtsRequestHandlers
{
    private readonly record struct CatalogWmtsRenderInput(
        MetadataV2Graph Graph,
        IReadOnlyList<CatalogWmtsLayer> Layers,
        CancellationToken CancellationToken);

    private readonly record struct CatalogWmtsLayerEntry(
        CatalogWmtsLayer Item,
        MetadataV2Graph Graph,
        int MaxZoom,
        CancellationToken CancellationToken);

    private readonly record struct CatalogWmtsLayer(
        MetadataV2Service Service,
        WmtsLayer Layer,
        string QualifiedName);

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
        var layers = await CollectAccessibleCatalogWmtsLayersAsync(context, snapshot, cancellationToken)
            .ConfigureAwait(false);
        return await RenderCatalogWmtsCapabilitiesAsync(
            context, new CatalogWmtsRenderInput(snapshot.Graph, layers, cancellationToken)).ConfigureAwait(false);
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

        return null;
    }

    private static async Task<IReadOnlyList<CatalogWmtsLayer>> CollectAccessibleCatalogWmtsLayersAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var services = snapshot.Index.ServicesById.Values
            .Where(static service => IsProtocolEnabled(service, WmtsProtocolName))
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
        var registry = context.RequestServices.GetService<ITileMatrixSetRegistry>();
        var baseUrl = BaseUrlResolver.GetBaseUrl(context).TrimEnd('/');
        var kvpPrefix = BaseUrlResolver.PreserveToken(context.Request, $"{baseUrl}/ogc/wmts?");
        var mimeType = ResolveWmtsCapabilitiesMimeType(GetQueryValue(context.Request.Query, "ACCEPTFORMATS") ?? string.Empty);
        var sb = PooledTextBuilder.Rent();
        try
        {
            AppendCatalogWmtsHeader(sb, metadata, kvpPrefix);
            sb.AppendLine("  <Contents>");
            foreach (var item in input.Layers)
            {
                await AppendCatalogWmtsLayerAsync(
                    sb, context, new CatalogWmtsLayerEntry(item, input.Graph, maxZoom, input.CancellationToken)).ConfigureAwait(false);
            }

            AppendWmtsWebMercatorTileMatrixSet(sb, maxZoom);
            AppendWmtsWorldCrs84QuadTileMatrixSet(sb, maxZoom);
            AppendWmtsCustomTileMatrixSets(sb, registry, maxZoom);
            sb.AppendLine("  </Contents>");
            sb.AppendLine("</Capabilities>");
            return PooledTextBuilder.ToUtf8Result(sb, mimeType);
        }
        finally
        {
            PooledTextBuilder.Return(sb);
        }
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

    private static async Task AppendCatalogWmtsLayerAsync(
        StringBuilder sb,
        HttpContext context,
        CatalogWmtsLayerEntry entry)
    {
        var (item, graph, maxZoom, cancellationToken) = entry;
        var layer = item.Layer;
        var descriptive = DescriptiveMetadataResolver.ForDataset(graph, new(layer.Resource, item.Service, layer.Publication));
        var title = string.IsNullOrWhiteSpace(descriptive.Title) ? item.QualifiedName : descriptive.Title;
        var registry = context.RequestServices.GetService<ITileMatrixSetRegistry>();
        var baseUrl = BaseUrlResolver.GetBaseUrl(context).TrimEnd('/');
        var restEndpoint = $"{baseUrl}{GeoServicesServiceUrls.CanonicalPath(graph, item.Service)}/MapServer/WMTS";
        var layerPath = Uri.EscapeDataString(layer.Identifier);
        var tileTemplate = BaseUrlResolver.PreserveToken(
            context.Request,
            $"{restEndpoint}/{layerPath}/{{Style}}/{{TileMatrixSet}}/{{TileMatrix}}/{{TileRow}}/{{TileCol}}.png");

        sb.AppendLine("    <Layer>");
        sb.Append("      <ows:Title>").Append(EscapeXml(title)).AppendLine("</ows:Title>");
        if (!string.IsNullOrWhiteSpace(descriptive.Description))
            sb.Append("      <ows:Abstract>").Append(EscapeXml(descriptive.Description)).AppendLine("</ows:Abstract>");
        foreach (var keywords in CatalogCapabilitiesXml.PrefixedKeywords(descriptive.Keywords, "http://www.opengis.net/ows/1.1"))
            sb.AppendLine(keywords.ToString());
        sb.Append("      <ows:Identifier>").Append(EscapeXml(item.QualifiedName)).AppendLine("</ows:Identifier>");
        await AppendWmtsWgs84BoundingBoxAsync(sb, layer, context, cancellationToken).ConfigureAwait(false);
        sb.AppendLine("      <Style isDefault=\"true\"><ows:Identifier>default</ows:Identifier></Style>");
        sb.AppendLine("      <Format>image/png</Format>");
        if (IsWmtsLayerQueryable(layer))
        {
            sb.AppendLine("      <InfoFormat>text/plain</InfoFormat>");
            sb.AppendLine("      <InfoFormat>application/json</InfoFormat>");
        }

        AppendWmtsTileMatrixSetLink(sb, TileGridKind.WebMercatorQuad, maxZoom);
        AppendWmtsTileMatrixSetLink(sb, TileGridKind.WorldCrs84Quad, maxZoom);
        AppendWmtsCustomTileMatrixSetLinks(sb, registry, maxZoom);
        sb.Append("      <ResourceURL format=\"image/png\" resourceType=\"tile\" template=\"").Append(EscapeXml(tileTemplate)).AppendLine("\" />");
        sb.AppendLine("    </Layer>");
    }
}
