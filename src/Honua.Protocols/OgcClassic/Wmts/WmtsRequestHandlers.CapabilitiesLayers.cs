// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Tiles;
using Honua.Protocols.Ogc.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.Ogc.Classic.Wmts;

internal static partial class WmtsRequestHandlers
{
    private const string WmtsOmissionProtocol = "wmts";
    private const string WmtsLoggerCategory = "Honua.Protocols.Ogc.Classic.Wmts.WmtsRequestHandlers";

    private readonly record struct WmtsBoundingBoxCorners(string LowerCorner, string UpperCorner);

    private sealed record PreparedWmtsCapabilitiesLayer(WmtsLayer Layer, WmtsBoundingBoxCorners? BoundingBox);

    private readonly record struct WmtsCapabilitiesLayerTarget(WmtsLayer Layer, string Scope);

    private readonly record struct WmtsServiceLayers(IReadOnlyList<WmtsLayer> Layers, string ServiceId);

    // A layer whose extent cannot be computed is left out of the document (and recorded for the admin
    // omissions view) so one broken layer never fails the whole capabilities response.
    private static async Task<PreparedWmtsCapabilitiesLayer?[]> PrepareWmtsCapabilitiesLayersAsync(
        HttpContext context,
        IReadOnlyList<WmtsCapabilitiesLayerTarget> targets,
        CancellationToken cancellationToken)
    {
        var omissionTemplate = new CapabilitiesLayerOmissionContext
        {
            PublicationId = string.Empty,
            ResourceId = string.Empty,
            Protocol = WmtsOmissionProtocol,
            Scope = string.Empty,
            Logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(WmtsLoggerCategory),
            Store = context.RequestServices.GetService<ICapabilitiesOmissionStore>(),
            TimeProvider = context.RequestServices.GetService<TimeProvider>(),
            CancellationToken = cancellationToken,
        };
        return await RequestFanOut.SelectAsync(
            targets,
            (target, layerCancellation) => CapabilitiesLayerBuilder.TryBuildAsync(
                async () => new PreparedWmtsCapabilitiesLayer(
                    target.Layer,
                    await TryGetWmtsWgs84BoundingBoxAsync(target.Layer, context, layerCancellation).ConfigureAwait(false)),
                omissionTemplate with
                {
                    PublicationId = target.Layer.Publication.Metadata.Id,
                    ResourceId = target.Layer.Resource.Metadata.Id,
                    Scope = target.Scope,
                }),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<PreparedWmtsCapabilitiesLayer[]> PrepareServiceWmtsCapabilitiesLayersAsync(
        HttpContext context,
        WmtsServiceLayers serviceLayers,
        CancellationToken cancellationToken)
    {
        WmtsCapabilitiesLayerTarget[] targets =
        [
            .. serviceLayers.Layers.Select(layer => new WmtsCapabilitiesLayerTarget(layer, serviceLayers.ServiceId)),
        ];
        var prepared = await PrepareWmtsCapabilitiesLayersAsync(context, targets, cancellationToken).ConfigureAwait(false);
        return [.. prepared.OfType<PreparedWmtsCapabilitiesLayer>()];
    }

    private static async Task<CatalogWmtsLayer[]> PrepareCatalogWmtsCapabilitiesLayersAsync(
        HttpContext context,
        IReadOnlyList<CatalogWmtsLayer> layers,
        CancellationToken cancellationToken)
    {
        WmtsCapabilitiesLayerTarget[] targets =
        [
            .. layers.Select(item => new WmtsCapabilitiesLayerTarget(item.Layer, item.Service.Metadata.Id)),
        ];
        var prepared = await PrepareWmtsCapabilitiesLayersAsync(context, targets, cancellationToken).ConfigureAwait(false);
        return
        [
            .. layers.Zip(prepared)
                .Where(static pair => pair.Second is not null)
                .Select(static pair => pair.First with { BoundingBox = pair.Second!.BoundingBox }),
        ];
    }

    private static void AppendWmtsWgs84BoundingBox(StringBuilder sb, WmtsBoundingBoxCorners? boundingBox)
    {
        if (boundingBox is not { } corners)
        {
            return;
        }

        sb.AppendLine("      <ows:WGS84BoundingBox>");
        sb.Append("        <ows:LowerCorner>").Append(corners.LowerCorner).AppendLine("</ows:LowerCorner>");
        sb.Append("        <ows:UpperCorner>").Append(corners.UpperCorner).AppendLine("</ows:UpperCorner>");
        sb.AppendLine("      </ows:WGS84BoundingBox>");
    }

    private static async Task<WmtsBoundingBoxCorners?> TryGetWmtsWgs84BoundingBoxAsync(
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

        return new WmtsBoundingBoxCorners(
            $"{FormatWmtsCoordinate(minLon)} {FormatWmtsCoordinate(extent.MinLat)}",
            $"{FormatWmtsCoordinate(maxLon)} {FormatWmtsCoordinate(extent.MaxLat)}");
    }

    private static string FormatWmtsCoordinate(double value)
        => value.ToString("0.###############", CultureInfo.InvariantCulture);
}
