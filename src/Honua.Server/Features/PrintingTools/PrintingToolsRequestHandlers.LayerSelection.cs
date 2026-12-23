// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Filtering;
using Honua.Protocols.GeoServices.MapServer;
using Honua.Server.Features.PrintingTools.Models;

namespace Honua.Server.Features.PrintingTools;

internal static partial class PrintingToolsRequestHandlers
{
    // A service-level layer prints the sublayers the web map turned on, or else the default-visible
    // ones, in the order MapServer export paints them.
    private static MetadataV2Layer[] ServiceSublayersBottomFirst(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        WebMapOperationalLayer opLayer,
        string? tenantId)
    {
        var shown = snapshot.LayersServedThrough(service, opLayer.ResolvedServiceType ?? ServiceProtocols.MapServer, tenantId)
            .Where(publication => opLayer.VisibleLayers is { } visibleLayers
                ? publication.LayerIndex is int layerIndex && visibleLayers.Contains(layerIndex)
                : ResolveResource(snapshot, publication)?.Display?.DefaultVisibility ?? true)
            .OrderBy(static publication => publication.LayerIndex)
            .ToArray();
        return MapServerPaintOrder.BottomFirst(shown);
    }

    // A layer URL filters by its own layerDefinition; a service URL by the matching entry in its layers list.
    private static string? DefinitionExpressionFor(WebMapOperationalLayer opLayer, MetadataV2Layer publication)
        => opLayer.ResolvedLayerId.HasValue
            ? opLayer.LayerDefinition?.DefinitionExpression
            : opLayer.Layers?.FirstOrDefault(sublayer => sublayer.Id is { } id && id == publication.LayerIndex)?.LayerDefinition?.DefinitionExpression;

    // Validated as MapServer export validates layerDefs: a field the caller may not see is refused like a missing one.
    private static async Task<SqlFragment?> TranslateDefinitionExpressionAsync(
        IServiceProvider services,
        (WebMapOperationalLayer OpLayer, MetadataV2Layer Publication, MetadataV2Object Resource) layer,
        CancellationToken cancellationToken)
    {
        var definitionExpression = DefinitionExpressionFor(layer.OpLayer, layer.Publication);
        if (string.IsNullOrWhiteSpace(definitionExpression))
        {
            return null;
        }

        var callerResource = services.GetService<IFieldMaskSource>() is { } masks
            ? layer.Resource.WithSchemaFieldsHidden(await masks.ResolveAsync(layer.Resource, cancellationToken).ConfigureAwait(false))
            : layer.Resource;
        var translation = GeoServicesWhereClause.Translate(
            services.GetRequiredService<IFilterExpressionService>(), callerResource, definitionExpression);
        return translation.IsSuccess
            ? translation.SqlFilter
            : throw new PrintLayerFilterRejectedException(
                layer.OpLayer.Title ?? layer.OpLayer.Id ?? layer.OpLayer.Url ?? string.Empty,
                translation.Error ?? "Invalid filter parameter.");
    }

    // Printing draws each layer's published style; a symbol override in the web map is reported, not silently dropped.
    private static IEnumerable<PrintJobMessage> CollectDrawingInfoOverrideWarnings(WebMapDefinition webMap)
        => (webMap.OperationalLayers ?? [])
            .Where(layer => layer.Visibility != false
                && (SetsDrawingInfo(layer.LayerDefinition)
                    || (layer.Layers ?? []).Any(sublayer => SetsDrawingInfo(sublayer.LayerDefinition))))
            .Select(layer => new PrintJobMessage
            {
                Type = "esriJobMessageTypeWarning",
                Description = $"Operational layer '{layer.Title ?? layer.Id ?? layer.Url}' sets layerDefinition.drawingInfo, which is not supported; the layer's published style was printed."
            });

    private static bool SetsDrawingInfo(WebMapLayerDefinition? layerDefinition)
        => layerDefinition?.DrawingInfo is { ValueKind: not JsonValueKind.Null };
}
