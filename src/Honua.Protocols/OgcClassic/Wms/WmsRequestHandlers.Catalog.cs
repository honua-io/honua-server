// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    private readonly record struct CatalogWmsLayer(
        MetadataV2Service Service,
        WmsLayer Layer,
        string QualifiedName);

    private readonly record struct CatalogWmsHeaderInput(
        MetadataV2ObjectMetadata Metadata,
        string Endpoint,
        bool IsWms111);

    private readonly record struct CatalogWmsBodyInput(
        CatalogWmsRenderInput Render,
        IReadOnlyList<(CatalogWmsLayer Item, PreparedWmsCapabilitiesLayer Prepared)> Prepared,
        bool IsWms111);

    private readonly record struct CatalogWmsLayerEntry(
        CatalogWmsLayer Item,
        PreparedWmsCapabilitiesLayer Prepared,
        Wgs84Extent RootExtent,
        string Version);

    private readonly record struct CatalogWmsPrepareContext(
        HttpContext HttpContext,
        ILogger Logger,
        CancellationToken CancellationToken);

    private readonly record struct CatalogWmsRenderInput(
        MetadataV2ObjectMetadata Metadata,
        IReadOnlyList<CatalogWmsLayer> Layers,
        string Version);

    internal static async Task<IResult> HandleCatalogWms(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var validationError = ValidateCatalogWmsQuery(context, out var version);
        if (validationError is not null)
        {
            return validationError;
        }

        if (!TryNegotiateWmsCapabilitiesVersion(version, out var negotiatedVersion))
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", $"Invalid WMS VERSION '{version}'.");
        }

        if (!XmlContentNegotiation.IsXmlAccepted(
                context.Request.Headers.Accept.ToString(),
                GetWmsCapabilitiesMediaTypes(negotiatedVersion)))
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
        var layers = await CollectAccessibleCatalogWmsLayersAsync(context, snapshot, cancellationToken)
            .ConfigureAwait(false);
        var metadata = PublishedMetadataProjection.ForCapabilities(snapshot.Graph, service: null);
        return await RenderCatalogWmsCapabilitiesAsync(
            context, new CatalogWmsRenderInput(metadata, layers, negotiatedVersion), cancellationToken).ConfigureAwait(false);
    }

    private static IResult? ValidateCatalogWmsQuery(HttpContext context, out string? version)
    {
        var query = context.Request.Query;
        version = GetQueryValue(query, "VERSION");
        var service = GetQueryValue(query, "SERVICE");
        var requestType = NormalizeWmsRequestType(GetQueryValue(query, "REQUEST"));
        if (query.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(service) && !string.Equals(service, "WMS", StringComparison.OrdinalIgnoreCase))
        {
            return CreateWmsServiceException(context, "InvalidParameterValue", "SERVICE must be WMS.");
        }

        if (string.IsNullOrWhiteSpace(requestType))
        {
            return CreateWmsServiceException(context, "MissingParameterValue", "REQUEST parameter is required.");
        }

        if (!string.Equals(requestType, "GetCapabilities", StringComparison.OrdinalIgnoreCase))
        {
            return CreateWmsServiceException(
                context,
                "OperationNotSupported",
                "The catalog WMS endpoint serves GetCapabilities only; use the per-service WMS endpoint for map operations.");
        }

        return null;
    }

    private static async Task<IReadOnlyList<CatalogWmsLayer>> CollectAccessibleCatalogWmsLayersAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var services = snapshot.Index.ServicesById.Values
            .Where(static service => IsProtocolEnabled(service, "Wms"))
            .OrderBy(static service => service.EffectivePublicName, StringComparer.Ordinal)
            .ThenBy(static service => service.Metadata.Id, StringComparer.Ordinal)
            .ToArray();
        var prefixes = OgcLayerName.UniqueServicePrefixes(services);
        var result = new List<CatalogWmsLayer>();

        foreach (var service in services)
        {
            var prefix = prefixes[service.Metadata.Id];
            foreach (var layer in ResolveWmsLayers(snapshot, service, context))
            {
                if (await AccessPolicyHelpers.IsResourceAccessibleAsync(
                        context, layer.Resource, service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false)
                    && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                        context, layer.Resource, cancellationToken).ConfigureAwait(false) is { } visibleResource)
                {
                    var qualified = RequalifyOgcLayerName(prefix, layer.Identifier);
                    result.Add(new CatalogWmsLayer(service, layer with { Resource = visibleResource }, qualified));
                }
            }
        }

        return result.OrderBy(static item => item.QualifiedName, StringComparer.Ordinal).ToArray();
    }

    private static async Task<IResult> RenderCatalogWmsCapabilitiesAsync(
        HttpContext context,
        CatalogWmsRenderInput input,
        CancellationToken cancellationToken)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        var prepared = await PrepareCatalogWmsLayersAsync(
            input.Layers, new CatalogWmsPrepareContext(context, logger, cancellationToken)).ConfigureAwait(false);
        var sb = PooledTextBuilder.Rent();
        try
        {
            var isWms111 = IsWms111Version(input.Version);
            var endpoint = BaseUrlResolver.PreserveToken(context.Request, $"{BaseUrlResolver.GetBaseUrl(context).TrimEnd('/')}/ogc/wms");
            var prefix = $"{endpoint}{(endpoint.Contains('?') ? '&' : '?')}";
            AppendCatalogWmsHeader(sb, new CatalogWmsHeaderInput(input.Metadata, endpoint, isWms111));
            AppendCatalogWmsOperations(sb, prefix, isWms111);
            await AppendCatalogWmsRootAndLayersAsync(sb, context, new CatalogWmsBodyInput(input, prepared, isWms111)).ConfigureAwait(false);
            sb.AppendLine("    </Layer>");
            sb.AppendLine("  </Capability>");
            sb.AppendLine(isWms111 ? "</WMT_MS_Capabilities>" : "</WMS_Capabilities>");
            return PooledTextBuilder.ToUtf8Result(sb, GetWmsCapabilitiesUtf8ContentType(input.Version));
        }
        finally
        {
            PooledTextBuilder.Return(sb);
        }
    }

    private static async Task<List<(CatalogWmsLayer Item, PreparedWmsCapabilitiesLayer Prepared)>> PrepareCatalogWmsLayersAsync(
        IReadOnlyList<CatalogWmsLayer> layers,
        CatalogWmsPrepareContext context)
    {
        var preparedList = new List<(CatalogWmsLayer, PreparedWmsCapabilitiesLayer)>(layers.Count);
        foreach (var item in layers)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var built = await CapabilitiesLayerBuilder.TryBuildAsync(
                () => PrepareWmsCapabilitiesLayerAsync(context.HttpContext, item.Layer),
                item.Layer.Publication.Metadata.Id,
                context.Logger).ConfigureAwait(false);
            if (built is not null)
            {
                preparedList.Add((item, built));
            }
        }

        return preparedList;
    }

    private static void AppendCatalogWmsHeader(StringBuilder sb, CatalogWmsHeaderInput input)
    {
        var (metadata, endpoint, isWms111) = input;
        var title = string.IsNullOrWhiteSpace(metadata.Title) ? "Honua WMS Catalog" : metadata.Title!;
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine(isWms111
            ? $"<!DOCTYPE WMT_MS_Capabilities SYSTEM \"{Wms111CapabilitiesDtd}\">\n<WMT_MS_Capabilities version=\"1.1.1\">"
            : $"<WMS_Capabilities xmlns=\"http://www.opengis.net/wms\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" version=\"1.3.0\" xsi:schemaLocation=\"{WmsCapabilitiesSchemaLocation}\">");
        sb.AppendLine("  <Service>");
        sb.Append("    <Name>").Append(isWms111 ? "OGC:WMS" : "WMS").AppendLine("</Name>");
        sb.Append("    <Title>").Append(EscapeXml(title)).AppendLine("</Title>");
        if (!string.IsNullOrWhiteSpace(metadata.Description))
            sb.Append("    <Abstract>").Append(EscapeXml(metadata.Description)).AppendLine("</Abstract>");
        AppendWmsKeywords(sb, metadata.Keywords.Prepend("OGC").Prepend("WMS"), "    ");
        AppendWmsOnlineResource(sb, "    ", endpoint, isWms111);
        var contact = CatalogCapabilitiesXml.WmsContact(metadata);
        if (contact is not null)
            sb.Append("    ").AppendLine(contact.ToString());
        sb.Append("    <Fees>").Append(EscapeXml(metadata.Fees ?? string.Empty)).AppendLine("</Fees>");
        sb.Append("    <AccessConstraints>").Append(EscapeXml(metadata.AccessConstraints ?? string.Empty)).AppendLine("</AccessConstraints>");
        sb.AppendLine("  </Service>");
    }

    private static void AppendCatalogWmsOperations(StringBuilder sb, string urlPrefix, bool isWms111)
    {
        var format = isWms111 ? Wms111CapabilitiesMimeType : WmsCapabilitiesMimeType;
        var exceptionFormat = isWms111 ? WmsSeXmlExceptionMimeType : "XML";
        sb.AppendLine("  <Capability>");
        sb.AppendLine("    <Request>");
        sb.AppendLine("      <GetCapabilities>");
        sb.Append("        <Format>").Append(format).AppendLine("</Format>");
        sb.AppendLine("        <DCPType><HTTP><Get>");
        AppendWmsOnlineResource(sb, "          ", urlPrefix, isWms111);
        sb.AppendLine("        </Get></HTTP></DCPType>");
        sb.AppendLine("      </GetCapabilities>");
        sb.AppendLine("    </Request>");
        sb.Append("    <Exception><Format>").Append(exceptionFormat).AppendLine("</Format></Exception>");
    }

    private static async Task AppendCatalogWmsRootAndLayersAsync(
        StringBuilder sb,
        HttpContext context,
        CatalogWmsBodyInput input)
    {
        var title = string.IsNullOrWhiteSpace(input.Render.Metadata.Title) ? "Honua WMS Catalog" : input.Render.Metadata.Title!;
        var crsElement = input.IsWms111 ? "SRS" : "CRS";
        sb.AppendLine("    <Layer>");
        sb.Append("      <Title>").Append(EscapeXml(title)).AppendLine("</Title>");
        var rootCrs = GetWmsCapabilitiesCrs(null, input.Render.Version);
        foreach (var crs in rootCrs)
            sb.Append("      <").Append(crsElement).Append('>').Append(EscapeXml(crs)).Append("</").Append(crsElement).AppendLine(">");
        var rootExtent = ComputeRootWgs84Extent(input.Prepared.Select(static p => p.Prepared)) ?? WorldWgs84Extent;
        await AppendWmsGeographicBoundsAsync(sb, new(rootExtent, "      ") { IsWms111 = input.IsWms111 }, context).ConfigureAwait(false);

        foreach (var (item, layerPrepared) in input.Prepared)
        {
            await AppendCatalogWmsLayerAsync(sb, context, new CatalogWmsLayerEntry(item, layerPrepared, rootExtent, input.Render.Version)).ConfigureAwait(false);
        }
    }

    private static async Task AppendCatalogWmsLayerAsync(
        StringBuilder sb,
        HttpContext context,
        CatalogWmsLayerEntry entry)
    {
        var isWms111 = IsWms111Version(entry.Version);
        var crsElement = isWms111 ? "SRS" : "CRS";
        var layer = entry.Item.Layer;
        var service = entry.Item.Service;
        var name = entry.Item.QualifiedName;
        var descriptive = DescriptiveMetadataResolver.ForDataset(
            layer.Snapshot.Graph, new(layer.Resource, service, layer.Publication));
        var title = string.IsNullOrWhiteSpace(descriptive.Title) ? name : descriptive.Title;
        var queryable = OgcClassicRasterSupport.IsRasterResource(layer.Resource) ? "0" : "1";

        sb.Append("      <Layer queryable=\"").Append(queryable).AppendLine("\">");
        sb.Append("        <Name>").Append(EscapeXml(name)).AppendLine("</Name>");
        sb.Append("        <Title>").Append(EscapeXml(title)).AppendLine("</Title>");
        if (!string.IsNullOrWhiteSpace(descriptive.Description))
            sb.Append("        <Abstract>").Append(EscapeXml(descriptive.Description)).AppendLine("</Abstract>");
        AppendWmsKeywords(sb, descriptive.Keywords.Prepend(name), "        ");
        var crsNames = GetWmsCapabilitiesCrs(layer.Resource.Spatial?.SupportedCrs, entry.Version);
        foreach (var crs in crsNames.Distinct(StringComparer.OrdinalIgnoreCase))
            sb.Append("        <").Append(crsElement).Append('>').Append(EscapeXml(crs)).Append("</").Append(crsElement).AppendLine(">");
        await AppendWmsGeographicBoundsAsync(
            sb, new(entry.Prepared.Extent ?? entry.RootExtent, "        ") { IsWms111 = isWms111, DeclaredCrs = crsNames }, context).ConfigureAwait(false);
        sb.AppendLine("        <Style><Name>default</Name><Title>Default style</Title></Style>");
        sb.AppendLine("      </Layer>");
    }

    internal static string RequalifyOgcLayerName(string uniquePrefix, string existingIdentifier)
    {
        var colon = existingIdentifier.IndexOf(':');
        var layerPart = colon >= 0 ? existingIdentifier[(colon + 1)..] : existingIdentifier;
        return $"{uniquePrefix}:{layerPart}";
    }
}
