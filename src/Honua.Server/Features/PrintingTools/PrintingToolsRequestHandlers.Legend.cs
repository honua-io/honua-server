// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.PrintingTools.Layout;

namespace Honua.Server.Features.PrintingTools;

internal static partial class PrintingToolsRequestHandlers
{
    private static async Task<List<LegendSwatchEntry>> BuildLegendEntriesAsync(
        IReadOnlyList<ResolvedLayer> resolvedLayers,
        IServiceProvider? authorizationServices,
        CancellationToken cancellationToken)
    {
        var entries = new List<LegendSwatchEntry>();
        var masks = authorizationServices?.GetService<IFieldMaskSource>();

        foreach (var resolved in resolvedLayers)
        {
            var label = resolved.OperationalLayer.Title
                ?? resolved.Publication.TitleOverride
                ?? resolved.Resource.Metadata.Title
                ?? resolved.Resource.Metadata.Name;
            var withheld = new HashSet<string>(resolved.Resource.HiddenSchemaFieldNames(), StringComparer.OrdinalIgnoreCase);
            if (masks is not null)
            {
                withheld.UnionWith(await masks.ResolveAsync(resolved.Resource, cancellationToken).ConfigureAwait(false));
            }

            entries.AddRange(LegendEntriesForLayer(resolved.StyleLayers, new LegendLayer(label, resolved.GeometryType), withheld));
        }

        return entries;
    }

    // One entry per legend class, as MapServer and WMS legends draw them; class values keyed on a
    // hidden or caller-masked field collapse to the layer's single entry.
    internal static List<LegendSwatchEntry> LegendEntriesForLayer(
        MapLibreStyleLayer[] styleLayers,
        LegendLayer layer,
        IReadOnlySet<string> withheldFields)
    {
        var drawable = styleLayers.Where(sl => sl.Type is not (null or "background")).ToArray();
        if (drawable.Length == 0)
        {
            return [SingleLegendEntry(new MapLibreStyleLayer { Type = "default" }, layer)];
        }

        var entries = new List<LegendSwatchEntry>();
        var layerEntryAdded = false;
        foreach (var styleLayer in drawable)
        {
            var classes = LegendClassifier.Classify(styleLayer, withheldFields);
            if (classes.IsDataDriven)
            {
                entries.AddRange(ClassLegendEntries(styleLayer, layer, classes.Classes));
            }
            else if (styleLayer.Filter is not null && !ReferencesWithheldField(styleLayer, withheldFields))
            {
                entries.Add(FilteredLayerLegendEntry(styleLayer, layer, classes.Classes));
            }
            else if (!layerEntryAdded)
            {
                entries.Add(SingleLegendEntry(styleLayer, layer));
                layerEntryAdded = true;
            }
        }

        return entries;
    }

    private static bool ReferencesWithheldField(MapLibreStyleLayer styleLayer, IReadOnlySet<string> withheldFields)
        => withheldFields.Count > 0
            && StyleTranslator.CollectReferencedFields([styleLayer]).Any(withheldFields.Contains);

    private static LegendSwatchEntry FilteredLayerLegendEntry(
        MapLibreStyleLayer styleLayer,
        LegendLayer layer,
        IReadOnlyList<LegendClass> classes) => new()
        {
            Label = classes.Count > 0 ? classes[0].Label : styleLayer.Id ?? layer.Label,
            SwatchBytes = SkiaMapRenderer.RenderLegendSwatch(styleLayer, layer.GeometryType)
        };

    private static IEnumerable<LegendSwatchEntry> ClassLegendEntries(
        MapLibreStyleLayer styleLayer,
        LegendLayer layer,
        IReadOnlyList<LegendClass> classes)
        => classes.Select(legendClass => new LegendSwatchEntry
        {
            Label = legendClass.Label,
            SwatchBytes = SkiaMapRenderer.RenderLegendSwatch(styleLayer, layer.GeometryType, properties: legendClass.Properties)
        });

    private static LegendSwatchEntry SingleLegendEntry(MapLibreStyleLayer styleLayer, LegendLayer layer) => new()
    {
        Label = layer.Label,
        SwatchBytes = SkiaMapRenderer.RenderLegendSwatch(styleLayer, layer.GeometryType)
    };

    internal readonly record struct LegendLayer(string Label, MetadataV2GeometryType GeometryType);
}
