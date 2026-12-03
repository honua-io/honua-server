// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal static partial class StyleTranslator
{
    private const string IconImageProperty = "icon-image";
    private static readonly SKColor DefaultMarkerColor = new(45, 105, 165, 255);
    private static readonly Dictionary<string, MapLibreExpression> NoExpressions = new();

    // Labels need a text engine the server renderer does not have, so a style made only of label
    // layers would draw nothing. Any other authored layer, hidden ones included, is honoured as is.
    public static bool HasDrawableLayer(MapLibreStyleLayer[] styleLayers)
        => styleLayers.Length > 0 && !styleLayers.All(IsLabelOnlyLayer);

    public static bool IsIconLayer(MapLibreStyleLayer layer)
        => string.Equals(layer.Type, "symbol", StringComparison.Ordinal)
            && layer.Layout?.ContainsKey(IconImageProperty) == true;

    // A well-known mark draws as its shape in icon-color; any other graphic (a sprite, a URL, a
    // picture marker) draws as the default marker, so a point layer is never invisible.
    public static ResolvedIconMarker ResolveIconMarker(
        MapLibreStyleLayer layer,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom)
    {
        var layout = layer.Layout ?? NoExpressions;
        var paint = layer.Paint ?? NoExpressions;
        var shape = SymbolMarkerShapes.Parse(ResolveString(layout, IconImageProperty, properties, zoom));
        var opacity = ResolveFloat(paint, "icon-opacity", properties, zoom, 1f);
        if (shape == MarkerShape.DefaultMarker)
        {
            return new ResolvedIconMarker
            {
                Shape = shape,
                Size = SymbolMarkerShapes.DefaultMarkerSize,
                Color = ApplyOpacity(DefaultMarkerColor, opacity)
            };
        }

        var color = ResolveColor(paint, "icon-color", properties, zoom, DefaultMarkerColor);
        return new ResolvedIconMarker
        {
            Shape = shape,
            Size = ResolveFloat(layout, "icon-size", properties, zoom, 1f) * SymbolMarkerShapes.WellKnownMarkBaseSize,
            Color = ApplyOpacity(color, opacity),
            Rotation = ResolveFloat(layout, "icon-rotate", properties, zoom, 0f)
        };
    }

    private static bool IsLabelOnlyLayer(MapLibreStyleLayer layer)
        => string.Equals(layer.Type, "symbol", StringComparison.Ordinal) && !IsIconLayer(layer);
}
