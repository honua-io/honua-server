// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Helpers;
using MetadataV2TemporalRange = Honua.Infrastructure.Helpers.TemporalExtentHelpers.MetadataV2TemporalRange;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Classic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    private static void AppendWmsDeclaredDimensions(StringBuilder sb, WmsLayer layer, string indent)
    {
        foreach (var definition in OgcClassicDeclaredDimensions.ReadWmsDimensions(layer.Resource))
        {
            AppendWmsDeclaredDimension(sb, definition, indent);
        }
    }

    // The WMS 1.1.1 DTD orders a layer's Dimension elements before its Extent elements.
    private static void AppendWms111DeclaredDimensions(StringBuilder sb, WmsLayer layer, string indent)
    {
        var definitions = OgcClassicDeclaredDimensions.ReadWmsDimensions(layer.Resource);
        foreach (var definition in definitions)
        {
            AppendWms111DeclaredDimension(sb, definition, indent);
        }
    }

    private static void AppendWms111DeclaredExtents(StringBuilder sb, WmsLayer layer, string indent)
    {
        foreach (var definition in OgcClassicDeclaredDimensions.ReadWmsDimensions(layer.Resource))
        {
            AppendWms111DeclaredExtent(sb, definition, indent);
        }
    }

    private static void AppendWmsDeclaredDimension(StringBuilder sb, DeclaredWmsDimension definition, string indent)
    {
        sb.Append(indent)
            .Append("<Dimension name=\"")
            .Append(EscapeXml(definition.Name))
            .Append("\" units=\"")
            .Append(EscapeXml(definition.Units))
            .Append('"');

        if (!string.IsNullOrWhiteSpace(definition.UnitSymbol))
        {
            sb.Append(" unitSymbol=\"")
                .Append(EscapeXml(definition.UnitSymbol!))
                .Append('"');
        }

        sb.Append(" multipleValues=\"")
            .Append(definition.MultipleValues ? "true" : "false")
            .Append("\" nearestValue=\"")
            .Append(definition.NearestValue ? "true" : "false")
            .Append('"');

        if (!string.IsNullOrWhiteSpace(definition.Default))
        {
            sb.Append(" default=\"")
                .Append(EscapeXml(definition.Default!))
                .Append('"');
        }

        if (!string.IsNullOrWhiteSpace(definition.Current))
        {
            sb.Append(" current=\"")
                .Append(EscapeXml(definition.Current!))
                .Append('"');
        }

        sb.Append('>')
            .Append(EscapeXml(definition.Extent))
            .AppendLine("</Dimension>");
    }

    private static void AppendWms111DeclaredDimension(StringBuilder sb, DeclaredWmsDimension definition, string indent)
    {
        sb.Append(indent)
            .Append("<Dimension name=\"")
            .Append(EscapeXml(definition.Name))
            .Append("\" units=\"")
            .Append(EscapeXml(
                string.Equals(definition.Name, "elevation", StringComparison.OrdinalIgnoreCase)
                    ? "EPSG:5703"
                    : definition.Units))
            .Append('"');

        if (!string.IsNullOrWhiteSpace(definition.UnitSymbol))
        {
            sb.Append(" unitSymbol=\"")
                .Append(EscapeXml(definition.UnitSymbol!))
                .Append('"');
        }

        sb.AppendLine(" />");
    }

    private static void AppendWms111DeclaredExtent(StringBuilder sb, DeclaredWmsDimension definition, string indent)
    {
        sb.Append(indent)
            .Append("<Extent name=\"")
            .Append(EscapeXml(definition.Name))
            .Append('"');

        if (!string.IsNullOrWhiteSpace(definition.Default))
        {
            sb.Append(" default=\"")
                .Append(EscapeXml(definition.Default!))
                .Append('"');
        }

        sb.Append(" nearestValue=\"")
            .Append(definition.NearestValue ? "1" : "0")
            .Append("\">")
            .Append(EscapeXml(definition.Extent))
            .AppendLine("</Extent>");
    }

    private static async Task<Dictionary<int, MetadataV2TemporalRange>> PrefetchTemporalRangesAsync(
        HttpContext context,
        IReadOnlyList<WmsLayer> layers,
        CancellationToken cancellationToken)
    {
        var featureReader = context.RequestServices.GetService<IFeatureReader>();
        if (featureReader is null)
        {
            return [];
        }

        // Identify time-aware layers (gate matches the GetMap/capabilities emission path).
        var temporalLayers = layers
            .Where(layer =>
                !OgcClassicRasterSupport.IsRasterResource(layer.Resource) &&
                !HasDeclaredTimeDimension(layer) &&
                TemporalExtentHelpers.TryResolveOptInTemporalFieldsV2(layer.Resource, out _))
            .ToArray();

        if (temporalLayers.Length == 0)
        {
            return [];
        }

        var logger = context.RequestServices
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger(LoggerCategory);

        // Fan out DB aggregate queries, a bounded number at a time; each is a MIN/MAX scan on one table.
        // Resolve each layer defensively: a single layer whose temporal column cannot be
        // aggregated (e.g. data stored in an encoding the cast cannot parse) must not 500
        // the whole GetCapabilities document — skip its TIME dimension and keep the rest.
        var results = await RequestFanOut.SelectAsync(
            temporalLayers,
            (layer, layerCancellation) =>
                ResolveTemporalRangeSafeAsync(context, layer, featureReader, logger, layerCancellation),
            cancellationToken).ConfigureAwait(false);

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

    private static async Task<Dictionary<int, (int Width, int Height)>> PrefetchLegendDimensionsAsync(
        HttpContext context,
        IReadOnlyList<WmsLayer> layers,
        CancellationToken cancellationToken)
    {
        var styleCatalog = context.RequestServices.GetService<ILayerStyleCatalog>();
        if (styleCatalog is null || layers.Count == 0)
        {
            return [];
        }

        // Fan out like the temporal prefetch above: each style lookup opens its own
        // connection, so the per-layer capabilities loop does not pay a sequential
        // round-trip per layer.
        var candidates = layers
            .Where(static layer => !OgcClassicRasterSupport.IsRasterResource(layer.Resource) && OgcClassicRasterSupport.ResourceHasGeometry(layer.Resource))
            .ToArray();
        if (candidates.Length == 0)
        {
            return [];
        }

        var styleSources = new RasterStyleSources(
            styleCatalog, context.RequestServices.GetService<IGeoServicesStyleConverter>());
        var plans = await RequestFanOut.SelectAsync(
            candidates,
            (layer, layerCancellation) =>
                GetRasterStylePlanAsync(styleSources, layer.Resource, layer.StorageLayerId, layerCancellation),
            cancellationToken).ConfigureAwait(false);

        var dimensions = new Dictionary<int, (int Width, int Height)>();
        for (var i = 0; i < candidates.Length; i++)
        {
            if (!SupportsLegend(plans[i]))
            {
                continue;
            }

            var layer = candidates[i];
            var (entries, _) = BuildLegendEntries(
                plans[i],
                GetWmsLayerDisplayName(layer),
                RenderZoom.NotDerivable("the GetLegendGraphic request supplied no SCALE"));
            dimensions[layer.StorageLayerId] = LegendImageComposer.Measure(
                entries,
                DefaultLegendSwatchWidth,
                DefaultLegendSwatchHeight);
        }

        return dimensions;
    }

    private static async Task<MetadataV2TemporalRange?> ResolveTemporalRangeSafeAsync(
        HttpContext context,
        WmsLayer layer,
        IFeatureReader featureReader,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var layerReader = await ResolveLayerReaderAsync(context, layer, featureReader, cancellationToken)
                .ConfigureAwait(false);
            using var layerScope = LayerDefinitionFilterScope.Push(layer.Publication);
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
            OgcClassicLog.TemporalExtentSkipped(
                logger,
                layer.StorageLayerId,
                GetWmsLayerDisplayName(layer),
                ex);
            CapabilitiesBuildDegradation.Mark();
            return null;
        }
    }

    private const string ContinuousTemporalResolution = "0";

    private static void AppendWmsTemporalDimension(
        StringBuilder sb,
        WmsLayer layer,
        string indent,
        bool isWms111,
        Dictionary<int, MetadataV2TemporalRange> temporalRanges)
    {
        // A declared "time" dimension is already emitted by
        // AppendWmsDeclaredDimensions; do not duplicate.
        if (HasDeclaredTimeDimension(layer))
        {
            return;
        }

        if (!temporalRanges.TryGetValue(layer.StorageLayerId, out var range) ||
            !range.HasExtent || range.Min is null || range.Max is null)
        {
            return;
        }

        var min = FormatWmsTemporalInstant(range.Min.Value);
        var max = FormatWmsTemporalInstant(range.Max.Value);
        // WMS 1.3.0 Annex C spells a continuous interval "min/max/0": the third element
        // is a resolution, and the literal 0 is what declares that every instant in the
        // interval is available. "PT0S" looks like the same statement in ISO 8601 but is
        // a zero-length duration, which is not a valid resolution. Desktop GSR clients reject
        // the dimension outright and report the layer as not time-enabled, while QGIS
        // tolerates it - so the spelling alone decided whether a client saw the time
        // dimension at all.
        var extent = $"{min}/{max}/{ContinuousTemporalResolution}";

        if (isWms111)
        {
            sb.Append(indent)
                .Append("<Dimension name=\"time\" units=\"ISO8601\" />")
                .AppendLine();
            sb.Append(indent)
                .Append("<Extent name=\"time\" default=\"")
                .Append(EscapeXml(max))
                .Append("\" nearestValue=\"1\">")
                .Append(EscapeXml(extent))
                .AppendLine("</Extent>");
            return;
        }

        sb.Append(indent)
            .Append("<Dimension name=\"time\" units=\"ISO8601\" multipleValues=\"false\" nearestValue=\"true\" default=\"")
            .Append(EscapeXml(max))
            .Append("\">")
            .Append(EscapeXml(extent))
            .AppendLine("</Dimension>");
    }

    private static string FormatWmsTemporalInstant(DateTimeOffset value)
        => TemporalExtentHelpers.FormatOgcTemporalValue(value);

    private static void AppendWmsOnlineResource(StringBuilder sb, string indent, string href, bool isWms111)
    {
        sb.Append(indent).Append("<OnlineResource ");
        if (isWms111)
        {
            sb.Append("xmlns:xlink=\"http://www.w3.org/1999/xlink\" xlink:type=\"simple\" ");
        }

        sb.Append("xlink:href=\"")
            .Append(EscapeXml(href))
            .AppendLine("\" />");
    }

    private static async Task BuildWmsCapabilities(
        StringBuilder sb,
        HttpContext context,
        MetadataV2Service service,
        WmsCapabilitiesLayers layers,
        string version)
    {
        var accessibleLayers = layers.Accessible;
        var isWms111 = IsWms111Version(version);
        var crsElementName = isWms111 ? "SRS" : "CRS";
        var wmsEndpoint = BaseUrlResolver.PreserveToken(
            context.Request,
            GeoServicesServiceUrls.RequestedProtocol(context, "WMS"));
        var wmsUrlPrefix = $"{wmsEndpoint}{(wmsEndpoint.Contains('?') ? '&' : '?')}";

        var serviceTitle = service.Metadata.Title ?? service.EffectivePublicName;
        // Abstract is optional in WMS 1.1.1 and 1.3.0: emit only catalog metadata, never a placeholder.
        var serviceAbstract = string.IsNullOrWhiteSpace(service.Metadata.Description) ? null : service.Metadata.Description;
        var preparedLayers = await PrepareWmsCapabilitiesLayersAsync(context, accessibleLayers, service.Metadata.Id)
            .ConfigureAwait(false);

        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        if (isWms111)
        {
            sb.Append("<!DOCTYPE WMT_MS_Capabilities SYSTEM \"")
                .Append(Wms111CapabilitiesDtd)
                .AppendLine("\">");
            sb.Append("<WMT_MS_Capabilities ")
                .Append("version=\"1.1.1\"")
                .AppendLine(">");
        }
        else
        {
            sb.Append("<WMS_Capabilities ")
                .Append("xmlns=\"http://www.opengis.net/wms\" ")
                .Append("xmlns:xlink=\"http://www.w3.org/1999/xlink\" ")
                .Append("xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" ")
                .Append("version=\"1.3.0\" xsi:schemaLocation=\"")
                .Append(WmsCapabilitiesSchemaLocation)
                .AppendLine("\">");
        }

        sb.AppendLine("  <Service>");
        sb.Append("    <Name>")
            .Append(isWms111 ? "OGC:WMS" : "WMS")
            .AppendLine("</Name>");
        sb.Append("    <Title>").Append(EscapeXml(serviceTitle)).AppendLine("</Title>");
        if (serviceAbstract is not null)
            sb.Append("    <Abstract>").Append(EscapeXml(serviceAbstract)).AppendLine("</Abstract>");
        AppendWmsKeywords(sb, service.Metadata.Keywords
            .Prepend(service.EffectivePublicName).Prepend("OGC").Prepend("WMS"), "    ");
        AppendWmsOnlineResource(sb, "    ", wmsEndpoint, isWms111);
        var contact = CatalogCapabilitiesXml.WmsContact(service.Metadata);
        if (contact is not null)
            sb.Append("    ").AppendLine(contact.ToString());
        AppendWmsUsageTerms(sb, service.Metadata.Fees, service.Metadata.AccessConstraints);
        if (!isWms111)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"    <LayerLimit>{GetWmsMaxLayersPerRequest(context)}</LayerLimit>");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    <MaxWidth>{WmsMaxImageDimension}</MaxWidth>");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    <MaxHeight>{WmsMaxImageDimension}</MaxHeight>");
        }

        sb.AppendLine("  </Service>");

        sb.AppendLine("  <Capability>");
        sb.AppendLine("    <Request>");

        sb.AppendLine("      <GetCapabilities>");
        sb.Append("        <Format>")
            .Append(isWms111 ? Wms111CapabilitiesMimeType : WmsCapabilitiesMimeType)
            .AppendLine("</Format>");
        sb.AppendLine("        <DCPType>");
        sb.AppendLine("          <HTTP>");
        sb.AppendLine("            <Get>");
        AppendWmsOnlineResource(sb, "              ", wmsUrlPrefix, isWms111);
        sb.AppendLine("            </Get>");
        sb.AppendLine("          </HTTP>");
        sb.AppendLine("        </DCPType>");
        sb.AppendLine("      </GetCapabilities>");

        sb.AppendLine("      <GetMap>");
        sb.AppendLine("        <Format>image/png</Format>");
        sb.AppendLine("        <Format>image/png8</Format>");
        sb.AppendLine("        <Format>image/jpeg</Format>");
        sb.AppendLine("        <Format>image/webp</Format>");
        sb.AppendLine("        <DCPType>");
        sb.AppendLine("          <HTTP>");
        sb.AppendLine("            <Get>");
        AppendWmsOnlineResource(sb, "              ", wmsUrlPrefix, isWms111);
        sb.AppendLine("            </Get>");
        sb.AppendLine("          </HTTP>");
        sb.AppendLine("        </DCPType>");
        sb.AppendLine("      </GetMap>");

        sb.AppendLine("      <GetFeatureInfo>");
        sb.AppendLine("        <Format>text/plain</Format>");
        sb.AppendLine("        <Format>text/html</Format>");
        sb.AppendLine("        <Format>application/vnd.ogc.gml</Format>");
        sb.AppendLine("        <Format>application/json</Format>");
        sb.AppendLine("        <DCPType>");
        sb.AppendLine("          <HTTP>");
        sb.AppendLine("            <Get>");
        AppendWmsOnlineResource(sb, "              ", wmsUrlPrefix, isWms111);
        sb.AppendLine("            </Get>");
        sb.AppendLine("          </HTTP>");
        sb.AppendLine("        </DCPType>");
        sb.AppendLine("      </GetFeatureInfo>");

        sb.AppendLine("    </Request>");
        sb.AppendLine("    <Exception>");
        if (isWms111)
        {
            sb.Append("      <Format>")
                .Append(WmsSeXmlExceptionMimeType)
                .AppendLine("</Format>");
        }
        else
        {
            sb.AppendLine("      <Format>XML</Format>");
        }
        sb.AppendLine("    </Exception>");

        sb.AppendLine("    <Layer>");
        sb.Append("      <Title>").Append(EscapeXml(serviceTitle)).AppendLine("</Title>");
        if (serviceAbstract is not null)
            sb.Append("      <Abstract>").Append(EscapeXml(serviceAbstract)).AppendLine("</Abstract>");
        var layerCrs = preparedLayers.Select(prepared => GetWmsCapabilitiesCrs(prepared.Layer.Resource.Spatial?.SupportedCrs, version)).ToArray();
        var commonCrs = layerCrs.Length == 0
            ? GetWmsCapabilitiesCrs(null, version)
            : layerCrs.Skip(1).Aggregate(layerCrs[0], (common, next) => common.Intersect(next, StringComparer.Ordinal).ToArray());
        foreach (var crs in commonCrs)
            sb.Append("      <").Append(crsElementName).Append('>').Append(EscapeXml(crs))
                .Append("</").Append(crsElementName).AppendLine(">");
        // An empty SRS denotes no common inherited CRS in WMS 1.1.1.
        if (isWms111 && commonCrs.Length == 0)
            sb.AppendLine("      <SRS />");
        var rootExtent = ComputeRootWgs84Extent(preparedLayers) ?? WorldWgs84Extent;
        await AppendWmsGeographicBoundsAsync(sb, new(rootExtent, "      ") { IsWms111 = isWms111 }, context).ConfigureAwait(false);

        foreach (var prepared in preparedLayers)
        {
            var layer = prepared.Layer;
            var layerName = GetWmsLayerDisplayName(layer);
            // The authored service, not its capabilities projection, is the governance parent.
            var authoredService = layer.Snapshot.Index.ServicesById.GetValueOrDefault(service.Metadata.Id) ?? service;
            var descriptive = DescriptiveMetadataResolver.ForDataset(
                layer.Snapshot.Graph, new(layer.Resource, authoredService, layer.Publication));
            var resourceTitle = string.IsNullOrWhiteSpace(descriptive.Title) ? layerName : descriptive.Title;
            var layerAbstract = string.IsNullOrWhiteSpace(descriptive.Description) ? null : descriptive.Description;

            var queryable = OgcClassicRasterSupport.IsRasterResource(layer.Resource) ? "0" : "1";
            sb.Append("      <Layer queryable=\"").Append(queryable).AppendLine("\">");
            sb.Append("        <Name>").Append(EscapeXml(layerName)).AppendLine("</Name>");
            sb.Append("        <Title>").Append(EscapeXml(resourceTitle)).AppendLine("</Title>");
            if (layerAbstract is not null)
                sb.Append("        <Abstract>").Append(EscapeXml(layerAbstract)).AppendLine("</Abstract>");
            AppendWmsKeywords(sb, descriptive.Keywords.Prepend(layerName), "        ");
            var crsNames = GetWmsCapabilitiesCrs(layer.Resource.Spatial?.SupportedCrs, version);
            foreach (var crs in crsNames.Distinct(StringComparer.OrdinalIgnoreCase))
                sb.Append("        <").Append(crsElementName).Append('>').Append(EscapeXml(crs))
                    .Append("</").Append(crsElementName).AppendLine(">");

            var layerExtent = prepared.Extent ?? rootExtent;
            await AppendWmsGeographicBoundsAsync(sb, new(layerExtent, "        ") { IsWms111 = isWms111, DeclaredCrs = crsNames }, context).ConfigureAwait(false);

            if (isWms111)
                AppendWms111DeclaredDimensions(sb, layer, "        ");
            else
                AppendWmsDeclaredDimensions(sb, layer, "        ");
            AppendWmsTemporalDimension(sb, layer, "        ", isWms111, prepared.TemporalRanges);
            if (isWms111)
                AppendWms111DeclaredExtents(sb, layer, "        ");

            var governance = DescriptiveMetadataResolver.GovernanceFor(layer.Snapshot.Graph, layer.Resource, authoredService);
            var metadataLink = governance.Links.FirstOrDefault(link =>
                string.Equals(link.Rel, "describedby", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(link.Href));
            if (metadataLink is not null)
            {
                sb.AppendLine("        <MetadataURL type=\"TC211\">");
                sb.Append("          <Format>").Append(EscapeXml(metadataLink.Type ?? "application/xml")).AppendLine("</Format>");
                AppendWmsOnlineResource(sb, "          ", metadataLink.Href, isWms111);
                sb.AppendLine("        </MetadataURL>");
            }
            sb.AppendLine("        <Style>");
            sb.AppendLine("          <Name>default</Name>");
            sb.AppendLine("          <Title>Default style</Title>");
            if (prepared.LegendDimensions.TryGetValue(layer.StorageLayerId, out var legendSize))
            {
                var legendHref =
                    $"{wmsUrlPrefix}SERVICE=WMS&VERSION={(isWms111 ? Wms111Version : Wms13Version)}"
                    + $"&REQUEST=GetLegendGraphic&LAYER={Uri.EscapeDataString(layerName)}"
                    + "&STYLE=default&FORMAT=image/png";
                if (isWms111)
                {
                    sb.Append("          <LegendURL width=\"")
                        .Append(legendSize.Width.ToString(CultureInfo.InvariantCulture))
                        .Append("\" height=\"")
                        .Append(legendSize.Height.ToString(CultureInfo.InvariantCulture))
                        .AppendLine("\">");
                }
                else
                {
                    sb.AppendLine("          <LegendURL>");
                }
                sb.AppendLine("            <Format>image/png</Format>");
                AppendWmsOnlineResource(sb, "            ", legendHref, isWms111);
                sb.AppendLine("          </LegendURL>");
            }

            sb.AppendLine("        </Style>");
            sb.AppendLine("      </Layer>");
        }

        AppendWmsChallengeLayers(sb, layers.Challenge, version);
        sb.AppendLine("    </Layer>");
        sb.AppendLine("  </Capability>");
        sb.Append(isWms111 ? "</WMT_MS_Capabilities>" : "</WMS_Capabilities>").AppendLine();
    }

    private static string[] GetWmsCapabilitiesCrs(IReadOnlyList<MetadataV2SpatialReference>? supportedCrs, string version)
    {
        var crsNames = Wms130CapabilitiesCrs(supportedCrs);
        return IsWms111Version(version)
            ? crsNames.Select(crs => crs == "CRS:84" ? "EPSG:4326" : crs).Distinct(StringComparer.Ordinal).ToArray()
            : crsNames;
    }

    private static string[] Wms130CapabilitiesCrs(IReadOnlyList<MetadataV2SpatialReference>? supportedCrs)
    {
        string[] defaults = ["EPSG:4326", "EPSG:3857", "CRS:84"];
        if (supportedCrs is null || supportedCrs.Count == 0)
            return defaults;

        var declared = supportedCrs.Select(reference =>
        {
            var crs = reference.Crs;
            if (string.Equals(crs, "http://www.opengis.net/def/crs/OGC/1.3/CRS84", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(crs, "urn:ogc:def:crs:OGC:1.3:CRS84", StringComparison.OrdinalIgnoreCase))
                crs = "CRS:84";
            if (string.IsNullOrWhiteSpace(crs) && reference.ResolveSrid() is { } srid)
                crs = $"EPSG:{srid.ToString(CultureInfo.InvariantCulture)}";
            return TryParseWmsCrs(crs, out _, out var normalized) ? normalized : null;
        }).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return declared.Length == 0 ? defaults : declared;
    }

    private static async Task<Wgs84Extent?> TryGetLayerWgs84ExtentAsync(
        HttpContext context,
        WmsLayer layer,
        CancellationToken cancellationToken)
    {
        var resolved = await OgcClassicRasterSupport.TryResolveResourceExtentAsync(
            context, new(layer.Resource, layer.StorageLayerId), cancellationToken).ConfigureAwait(false);
        if (resolved is null)
        {
            return null;
        }

        var coordinateTransformService = context.RequestServices.GetService<ICoordinateTransformService>();
        var transformed = await OgcExtentTransformer
            .TryTransformExtentToCrs84Async(
                resolved.Value.West,
                resolved.Value.South,
                resolved.Value.East,
                resolved.Value.North,
                resolved.Value.Srid,
                coordinateTransformService,
                cancellationToken)
            .ConfigureAwait(false);
        if (transformed is null)
        {
            return null;
        }

        return new Wgs84Extent(
            Math.Min(transformed.Value.MinLon, transformed.Value.MaxLon),
            Math.Min(transformed.Value.MinLat, transformed.Value.MaxLat),
            Math.Max(transformed.Value.MinLon, transformed.Value.MaxLon),
            Math.Max(transformed.Value.MinLat, transformed.Value.MaxLat));
    }

    private sealed record PreparedWmsCapabilitiesLayer(
        WmsLayer Layer,
        Wgs84Extent? Extent,
        Dictionary<int, MetadataV2TemporalRange> TemporalRanges,
        Dictionary<int, (int Width, int Height)> LegendDimensions);

    private static async Task<PreparedWmsCapabilitiesLayer> PrepareWmsCapabilitiesLayerAsync(
        HttpContext context, WmsLayer layer)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var extent = await TryGetLayerWgs84ExtentAsync(context, layer, cancellationToken).ConfigureAwait(false);
        var temporalRanges = await PrefetchTemporalRangesAsync(context, [layer], cancellationToken).ConfigureAwait(false);
        var legendDimensions = await PrefetchLegendDimensionsAsync(context, [layer], cancellationToken).ConfigureAwait(false);
        return new(layer, extent, temporalRanges, legendDimensions);
    }

    private static Wgs84Extent? ComputeRootWgs84Extent(IEnumerable<PreparedWmsCapabilitiesLayer> layers)
    {
        Wgs84Extent? aggregate = null;
        foreach (var layer in layers)
        {
            var extent = layer.Extent;
            if (extent is null)
            {
                continue;
            }

            aggregate = aggregate is null
                ? extent
                : new Wgs84Extent(
                    Math.Min(aggregate.Value.MinLon, extent.Value.MinLon),
                    Math.Min(aggregate.Value.MinLat, extent.Value.MinLat),
                    Math.Max(aggregate.Value.MaxLon, extent.Value.MaxLon),
                    Math.Max(aggregate.Value.MaxLat, extent.Value.MaxLat));
        }

        return aggregate;
    }

    private readonly record struct WmsGeographicBounds(Wgs84Extent Extent, string Indent)
    {
        public bool IsWms111 { get; init; }

        public IReadOnlyList<string> DeclaredCrs { get; init; } = [];
    }

    private static async Task AppendWmsGeographicBoundsAsync(
        StringBuilder builder, WmsGeographicBounds bounds, HttpContext context)
    {
        var extent = bounds.Extent;
        if (bounds.IsWms111)
            AppendWms111LatLonBoundingBox(builder, extent.MinLon, extent.MinLat, extent.MaxLon, extent.MaxLat, bounds.Indent);
        else
            AppendWmsGeographicBoundingBox(builder, extent.MinLon, extent.MinLat, extent.MaxLon, extent.MaxLat, bounds.Indent);

        var geographicExtent = new SkiaMapRenderer.RenderExtent(extent.MinLon, extent.MinLat, extent.MaxLon, extent.MaxLat);
        foreach (var crs in bounds.DeclaredCrs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!TryParseWmsCrs(crs, out var srid, out _))
                continue;
            var transformed = await TryTransformExtentAsync(context, geographicExtent, 4326, srid,
                TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context)).ConfigureAwait(false);
            if (!transformed.IsSuccess)
                continue;
            var projected = transformed.Extent;
            AppendWmsBoundingBox(builder, crs, projected.MinX, projected.MinY, projected.MaxX, projected.MaxY,
                bounds.Indent, bounds.IsWms111);
        }
    }

    // Left out when not configured: an empty element says nothing, and "none" would claim that there are none.
    private static void AppendWmsUsageTerms(StringBuilder builder, string? fees, string? accessConstraints)
    {
        if (!string.IsNullOrWhiteSpace(fees))
        {
            builder.Append("    <Fees>").Append(EscapeXml(fees)).AppendLine("</Fees>");
        }

        if (!string.IsNullOrWhiteSpace(accessConstraints))
        {
            builder.Append("    <AccessConstraints>").Append(EscapeXml(accessConstraints)).AppendLine("</AccessConstraints>");
        }
    }

    private static void AppendWmsKeywords(StringBuilder builder, IEnumerable<string> keywords, string indent)
    {
        builder.Append(indent).AppendLine("<KeywordList>");
        foreach (var keyword in keywords.Where(keyword => !string.IsNullOrWhiteSpace(keyword)).Distinct(StringComparer.Ordinal))
        {
            builder.Append(indent).Append("  <Keyword>").Append(EscapeXml(keyword)).AppendLine("</Keyword>");
        }
        builder.Append(indent).AppendLine("</KeywordList>");
    }

    private static void AppendWmsGeographicBoundingBox(
        StringBuilder sb,
        double minX,
        double minY,
        double maxX,
        double maxY,
        string indent)
    {
        sb.Append(indent).AppendLine("<EX_GeographicBoundingBox>");
        sb.Append(indent).Append("  <westBoundLongitude>").Append(FormatLowerBound(minX)).AppendLine("</westBoundLongitude>");
        sb.Append(indent).Append("  <eastBoundLongitude>").Append(FormatUpperBound(maxX)).AppendLine("</eastBoundLongitude>");
        sb.Append(indent).Append("  <southBoundLatitude>").Append(FormatLowerBound(minY)).AppendLine("</southBoundLatitude>");
        sb.Append(indent).Append("  <northBoundLatitude>").Append(FormatUpperBound(maxY)).AppendLine("</northBoundLatitude>");
        sb.Append(indent).AppendLine("</EX_GeographicBoundingBox>");
    }

    // Bounds are written with six decimals. Half-away rounding can move an edge
    // inward past a feature that sits on it, so each edge rounds away from the box.
    // A value already on a 6-decimal boundary stays there.
    private static string FormatLowerBound(double value) => FormatOutwardBound(value, Math.Floor);

    private static string FormatUpperBound(double value) => FormatOutwardBound(value, Math.Ceiling);

    private static string FormatOutwardBound(double value, Func<double, double> outward)
    {
        var scaled = value * 1_000_000d;
        var nearest = Math.Round(scaled, MidpointRounding.AwayFromZero);
        var rounded = Math.Abs(scaled - nearest) <= 1e-4 ? nearest : outward(scaled);
        return (rounded / 1_000_000d).ToString("F6", CultureInfo.InvariantCulture);
    }

    private static void AppendWmsBoundingBox(
        StringBuilder sb,
        string crs,
        double minX,
        double minY,
        double maxX,
        double maxY,
        string indent,
        bool isWms111)
    {
        var outputMinX = minX;
        var outputMinY = minY;
        var outputMaxX = maxX;
        var outputMaxY = maxY;
        if (SpatialReferenceHelpers.TryParseCrsDefinition(crs, out var definition) &&
            ResolveWmsBboxAxisOrder(isWms111 ? Wms111Version : Wms13Version, definition.AxisOrder) == AxisOrder.NorthEast)
        {
            outputMinX = minY;
            outputMinY = minX;
            outputMaxX = maxY;
            outputMaxY = maxX;
        }

        sb.Append(indent)
            .Append("<BoundingBox ")
            .Append(isWms111 ? "SRS" : "CRS")
            .Append("=\"")
            .Append(EscapeXml(crs))
            .Append("\" minx=\"")
            .Append(FormatLowerBound(outputMinX))
            .Append("\" miny=\"")
            .Append(FormatLowerBound(outputMinY))
            .Append("\" maxx=\"")
            .Append(FormatUpperBound(outputMaxX))
            .Append("\" maxy=\"")
            .Append(FormatUpperBound(outputMaxY))
            .AppendLine("\" />");
    }

    private static void AppendWms111LatLonBoundingBox(
        StringBuilder sb,
        double minX,
        double minY,
        double maxX,
        double maxY,
        string indent)
    {
        sb.Append(indent)
            .Append("<LatLonBoundingBox minx=\"")
            .Append(FormatLowerBound(minX))
            .Append("\" miny=\"")
            .Append(FormatLowerBound(minY))
            .Append("\" maxx=\"")
            .Append(FormatUpperBound(maxX))
            .Append("\" maxy=\"")
            .Append(FormatUpperBound(maxY))
            .AppendLine("\" />");
    }

    private static async Task<PreparedWmsCapabilitiesLayer[]> PrepareWmsCapabilitiesLayersAsync(
        HttpContext context,
        IReadOnlyList<WmsLayer> accessibleLayers,
        string scope)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger(LoggerCategory);
        var omissionStore = context.RequestServices.GetService<ICapabilitiesOmissionStore>();
        var timeProvider = context.RequestServices.GetService<TimeProvider>();
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var prepared = await RequestFanOut.SelectAsync(
            accessibleLayers,
            (layer, _) => CapabilitiesLayerBuilder.TryBuildAsync(
                () => PrepareWmsCapabilitiesLayerAsync(context, layer),
                new CapabilitiesLayerOmissionContext
                {
                    PublicationId = layer.Publication.Metadata.Id,
                    ResourceId = layer.Resource.Metadata.Id,
                    Protocol = "wms",
                    Scope = scope,
                    Logger = logger,
                    Store = omissionStore,
                    TimeProvider = timeProvider,
                    CancellationToken = cancellationToken,
                }),
            cancellationToken).ConfigureAwait(false);
        return prepared.OfType<PreparedWmsCapabilitiesLayer>().ToArray();
    }

    private readonly record struct Wgs84Extent(double MinLon, double MinLat, double MaxLon, double MaxLat);

    private static readonly Wgs84Extent WorldWgs84Extent = new(-180d, -90d, 180d, 90d);
}
