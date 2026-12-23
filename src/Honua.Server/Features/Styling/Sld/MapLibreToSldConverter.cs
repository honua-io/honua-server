// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Styling.Sld;

internal static class MapLibreToSldConverter
{
    private static readonly XNamespace Sld = SldNamespaces.SldNs;
    private static readonly XNamespace Ogc = SldNamespaces.OgcNs;
    private static readonly XNamespace Xlink = SldNamespaces.XlinkNs;

    public static SldExportResult Export(MapLibreStyleLayer[] layers, string layerName)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentException.ThrowIfNullOrWhiteSpace(layerName);

        var diagnostics = new List<SldConversionDiagnostic>();
        var rules = new List<XElement>();

        foreach (var rule in layers
                     .Select(layer => ConvertLayerToRule(layer, diagnostics))
                     .OfType<XElement>())
        {
            rules.Add(rule);
        }

        if (rules.Count == 0)
        {
            diagnostics.Add(new SldConversionDiagnostic
            {
                Severity = SldDiagnosticSeverity.Error,
                Construct = "MapLibreLayers",
                Message = "Stored MapLibre style contained no layers convertible to SLD."
            });
        }

        var featureTypeStyle = new XElement(Sld + "FeatureTypeStyle", rules);
        var userStyle = new XElement(Sld + "UserStyle",
            new XElement(Sld + "Name", layerName),
            new XElement(Sld + "Title", layerName),
            featureTypeStyle);
        var namedLayer = new XElement(Sld + "NamedLayer",
            new XElement(Sld + "Name", layerName),
            userStyle);
        var root = new XElement(Sld + "StyledLayerDescriptor",
            new XAttribute("version", "1.0.0"),
            new XAttribute(XNamespace.Xmlns + "ogc", Ogc.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "xlink", Xlink.NamespaceName),
            namedLayer);
        var document = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);

        return new SldExportResult
        {
            SldXml = document.Declaration + Environment.NewLine + document,
            Diagnostics = diagnostics.ToArray()
        };
    }

    private static XElement? ConvertLayerToRule(MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
    {
        if (string.IsNullOrEmpty(layer.Type))
        {
            // Hidden layer (visibility: none).
            diagnostics.Add(Warn(
                "MapLibreLayer",
                $"Layer '{layer.Id}' has no type or is hidden; skipped.",
                layer.Id));
            return null;
        }

        var rule = new XElement(Sld + "Rule");
        if (!string.IsNullOrEmpty(layer.Id))
        {
            rule.Add(new XElement(Sld + "Name", layer.Id));
        }

        if (layer.Filter.HasValue)
        {
            var filterElement = ConvertFilter(layer.Filter, diagnostics, layer.Id);
            if (filterElement == null)
            {
                return null;
            }

            rule.Add(filterElement);
        }

        if (layer.MaxZoom.HasValue)
        {
            var minScale = ZoomToScale(layer.MaxZoom.Value);
            rule.Add(new XElement(Sld + "MinScaleDenominator", minScale.ToString("R", CultureInfo.InvariantCulture)));
        }

        if (layer.MinZoom.HasValue)
        {
            var maxScale = ZoomToScale(layer.MinZoom.Value);
            rule.Add(new XElement(Sld + "MaxScaleDenominator", maxScale.ToString("R", CultureInfo.InvariantCulture)));
        }

        switch (layer.Type)
        {
            case "circle":
                AddPointSymbolizer(rule, layer, diagnostics);
                return rule;
            case "line":
                AddLineSymbolizer(rule, layer, diagnostics);
                return rule;
            case "fill":
                AddPolygonSymbolizer(rule, layer, diagnostics);
                return rule;
            case "symbol":
                // A symbol layer with neither an icon nor text has nothing to export; dropping
                // the rule (as for background layers) lets a style made only of such layers
                // reach the MapLibreLayers error instead of exporting an empty <Rule>.
                return AddSymbolLayer(rule, layer, diagnostics) ? rule : null;
            case "background":
                diagnostics.Add(Warn(
                    "BackgroundLayer",
                    "Background layer has no SLD equivalent and was skipped.",
                    layer.Id));
                return null;
            default:
                diagnostics.Add(Warn(
                    "UnsupportedLayerType",
                    $"Layer type '{layer.Type}' is not exported.",
                    layer.Id));
                return null;
        }
    }

    private static void AddPointSymbolizer(XElement rule, MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
    {
        var graphic = new XElement(Sld + "Graphic");
        var mark = new XElement(Sld + "Mark",
            new XElement(Sld + "WellKnownName", "circle"));

        var fillColor = TryGetLiteralColor(layer, "circle-color", diagnostics);
        var fillOpacity = TryGetLiteralNumber(layer, "circle-opacity", diagnostics);
        if (fillColor != null || fillOpacity.HasValue)
        {
            mark.Add(BuildFill(fillColor, fillOpacity));
        }

        var strokeColor = TryGetLiteralColor(layer, "circle-stroke-color", diagnostics);
        var strokeOpacity = TryGetLiteralNumber(layer, "circle-stroke-opacity", diagnostics);
        var strokeWidth = TryGetLiteralNumber(layer, "circle-stroke-width", diagnostics);
        if (strokeColor != null || strokeOpacity.HasValue || strokeWidth.HasValue)
        {
            mark.Add(BuildStroke(strokeColor, strokeOpacity, strokeWidth, null, null, null));
        }

        graphic.Add(mark);
        var radius = TryGetLiteralNumber(layer, "circle-radius", diagnostics);
        if (radius.HasValue)
        {
            graphic.Add(new XElement(Sld + "Size", FormatNumber(radius.Value * 2d)));
        }

        rule.Add(new XElement(Sld + "PointSymbolizer", graphic));
    }

    private static void AddLineSymbolizer(XElement rule, MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
    {
        var color = TryGetLiteralColor(layer, "line-color", diagnostics);
        var opacity = TryGetLiteralNumber(layer, "line-opacity", diagnostics);
        var width = TryGetLiteralNumber(layer, "line-width", diagnostics);
        var dashArray = TryGetLiteralNumberArray(layer, "line-dasharray", diagnostics);
        var lineCap = TryGetLiteralString(layer, "line-cap", diagnostics, isLayout: true);
        var lineJoin = TryGetLiteralString(layer, "line-join", diagnostics, isLayout: true);

        var symbolizer = new XElement(Sld + "LineSymbolizer",
            BuildStroke(color, opacity, width, lineCap, lineJoin, dashArray));
        rule.Add(symbolizer);
    }

    private static void AddPolygonSymbolizer(XElement rule, MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
    {
        var fillColor = TryGetLiteralColor(layer, "fill-color", diagnostics);
        var fillOpacity = TryGetLiteralNumber(layer, "fill-opacity", diagnostics);
        var outlineColor = TryGetLiteralColor(layer, "fill-outline-color", diagnostics);

        var symbolizer = new XElement(Sld + "PolygonSymbolizer",
            BuildFill(fillColor, fillOpacity));

        if (outlineColor != null)
        {
            symbolizer.Add(BuildStroke(outlineColor, null, null, null, null, null));
        }

        rule.Add(symbolizer);
    }

    private static bool AddSymbolLayer(XElement rule, MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
    {
        var iconImage = TryGetLiteralString(layer, "icon-image", diagnostics, isLayout: true);
        var hasText = layer.Layout?.ContainsKey("text-field") == true
            || layer.Paint?.ContainsKey("text-color") == true;

        if (!string.IsNullOrEmpty(iconImage))
        {
            rule.Add(BuildSymbolPointSymbolizer(layer, iconImage, diagnostics));
        }

        var textSymbolizer = hasText ? TryBuildTextSymbolizer(layer, diagnostics) : null;
        if (textSymbolizer is not null)
        {
            rule.Add(textSymbolizer);
        }

        if (string.IsNullOrEmpty(iconImage) && textSymbolizer is null)
        {
            diagnostics.Add(Warn(
                "SymbolLayer",
                $"Symbol layer '{layer.Id}' has no icon-image or exportable text-field; nothing to export.",
                layer.Id));
            return false;
        }

        return true;
    }

    private static XElement BuildSymbolPointSymbolizer(
        MapLibreStyleLayer layer,
        string iconImage,
        List<SldConversionDiagnostic> diagnostics)
    {
        return iconImage.StartsWith(SldSharedConstants.WellKnownMarkPrefix, StringComparison.OrdinalIgnoreCase)
            ? BuildWellKnownMarkSymbolizer(layer, iconImage[SldSharedConstants.WellKnownMarkPrefix.Length..], diagnostics)
            : BuildExternalGraphicSymbolizer(layer, iconImage, diagnostics);
    }

    private static XElement BuildWellKnownMarkSymbolizer(
        MapLibreStyleLayer layer,
        string markName,
        List<SldConversionDiagnostic> diagnostics)
    {
        var mark = new XElement(Sld + "Mark", new XElement(Sld + "WellKnownName", markName));
        var iconColor = TryGetLiteralColor(layer, "icon-color", diagnostics);
        var iconOpacity = TryGetLiteralNumber(layer, "icon-opacity", diagnostics);
        if (iconColor != null || iconOpacity.HasValue)
        {
            mark.Add(BuildFill(iconColor, iconOpacity));
        }

        var graphic = new XElement(Sld + "Graphic", mark);
        var iconSize = TryGetLiteralNumber(layer, "icon-size", diagnostics, isLayout: true);
        if (iconSize.HasValue)
        {
            graphic.Add(new XElement(Sld + "Size", FormatNumber(iconSize.Value * SldSharedConstants.WellKnownMarkBaseSizePx)));
        }

        var iconRotate = TryGetLiteralNumber(layer, "icon-rotate", diagnostics, isLayout: true);
        if (iconRotate.HasValue)
        {
            graphic.Add(new XElement(Sld + "Rotation", FormatNumber(iconRotate.Value)));
        }

        return new XElement(Sld + "PointSymbolizer", graphic);
    }

    private static XElement BuildExternalGraphicSymbolizer(
        MapLibreStyleLayer layer,
        string iconImage,
        List<SldConversionDiagnostic> diagnostics)
    {
        var externalGraphic = new XElement(Sld + "Graphic",
            new XElement(Sld + "ExternalGraphic",
                new XElement(Sld + "OnlineResource",
                    new XAttribute(Xlink + "href", iconImage)),
                new XElement(Sld + "Format", "image/png")));
        var externalSize = TryGetLiteralNumber(layer, "icon-size", diagnostics, isLayout: true);
        if (externalSize.HasValue)
        {
            diagnostics.Add(Warn(
                "icon-size",
                $"MapLibre icon-size ({FormatNumber(externalSize.Value)}) is a scale factor; SLD Graphic Size requires absolute pixels. <Size> omitted from export.",
                layer.Id));
        }

        var iconRotate = TryGetLiteralNumber(layer, "icon-rotate", diagnostics, isLayout: true);
        if (iconRotate.HasValue)
        {
            externalGraphic.Add(new XElement(Sld + "Rotation", FormatNumber(iconRotate.Value)));
        }

        return new XElement(Sld + "PointSymbolizer", externalGraphic);
    }

    private static string? GetFontFamily(MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
    {
        if (layer.Layout == null || !layer.Layout.TryGetValue("text-font", out var expr))
        {
            return null;
        }

        if (expr.Kind == MapLibreExpressionKind.String)
        {
            return expr.StringValue;
        }

        if (expr.Kind == MapLibreExpressionKind.Array && expr.Items is { Length: > 0 } items)
        {
            var first = items[0];
            if (first.Kind == MapLibreExpressionKind.String)
            {
                return first.StringValue;
            }
        }

        diagnostics.Add(Warn(
            "text-font",
            "text-font expression is not a literal string; SLD font-family omitted.",
            layer.Id));
        return null;
    }

    private static XElement BuildFill(string? color, double? opacity)
    {
        (color, opacity) = NormalizeSldColor(color, opacity);
        var fill = new XElement(Sld + "Fill");
        if (!string.IsNullOrEmpty(color))
        {
            fill.Add(BuildCss("fill", color));
        }

        if (opacity.HasValue)
        {
            fill.Add(BuildCss("fill-opacity", FormatNumber(opacity.Value)));
        }

        return fill;
    }

    private static XElement BuildStroke(
        string? color,
        double? opacity,
        double? width,
        string? lineCap,
        string? lineJoin,
        double[]? dashArray)
    {
        (color, opacity) = NormalizeSldColor(color, opacity);
        var stroke = new XElement(Sld + "Stroke");
        if (!string.IsNullOrEmpty(color))
        {
            stroke.Add(BuildCss("stroke", color));
        }

        if (opacity.HasValue)
        {
            stroke.Add(BuildCss("stroke-opacity", FormatNumber(opacity.Value)));
        }

        if (width.HasValue)
        {
            stroke.Add(BuildCss("stroke-width", FormatNumber(width.Value)));
        }

        if (!string.IsNullOrEmpty(lineCap))
        {
            stroke.Add(BuildCss("stroke-linecap", lineCap));
        }

        if (!string.IsNullOrEmpty(lineJoin))
        {
            stroke.Add(BuildCss("stroke-linejoin", lineJoin));
        }

        if (dashArray is { Length: > 0 })
        {
            var formatted = string.Join(' ', dashArray.Select(d => FormatNumber(d)));
            stroke.Add(BuildCss("stroke-dasharray", formatted));
        }

        return stroke;
    }

    // A TextSymbolizer needs a Label; without one it would render nothing, so it is not written.
    private static XElement? TryBuildTextSymbolizer(MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
        => TryGetLabel(layer, diagnostics) is { } label
            ? new XElement(Sld + "TextSymbolizer", label, BuildFont(layer, diagnostics), BuildTextFill(layer, diagnostics), BuildHalo(layer, diagnostics))
            : null;

    // text-field as an SLD Label: a literal or {field} template, or the data-driven ["get", field]
    // (optionally inside ["to-string", ...]) that the SLD importer writes for <ogc:PropertyName>.
    private static XElement? TryGetLabel(MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
    {
        if (layer.Layout is null || !layer.Layout.TryGetValue("text-field", out var expression))
        {
            return null;
        }

        if (expression.Kind == MapLibreExpressionKind.String)
        {
            return string.IsNullOrEmpty(expression.StringValue) ? null : BuildLabel(expression.StringValue);
        }

        if (TryGetPropertyName(expression) is { } field)
        {
            return new XElement(Sld + "Label", new XElement(Ogc + "PropertyName", field));
        }

        diagnostics.Add(Warn(
            "text-field",
            "Property 'text-field' is an expression SLD cannot express; the text symbolizer was omitted from SLD output.",
            layer.Id));
        return null;
    }

    private static string? TryGetPropertyName(MapLibreExpression expression) => expression.Items switch
    {
        [{ StringValue: "get" }, { Kind: MapLibreExpressionKind.String, StringValue.Length: > 0 } field] => field.StringValue,
        [{ StringValue: "to-string" }, var inner] => TryGetPropertyName(inner),
        _ => null,
    };

    private static XElement? BuildFont(MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
    {
        var textSize = TryGetLiteralNumber(layer, "text-size", diagnostics, isLayout: true);
        var family = GetFontFamily(layer, diagnostics);
        if (!textSize.HasValue && string.IsNullOrEmpty(family))
        {
            return null;
        }

        return new XElement(Sld + "Font",
            string.IsNullOrEmpty(family) ? null : BuildCss("font-family", family),
            textSize.HasValue ? BuildCss("font-size", FormatNumber(textSize.Value)) : null);
    }

    // text-opacity rides on a separate paint property on the import side, so it is written as
    // fill-opacity in the SLD <Fill> rather than dropped; otherwise it round-trips as 1.0.
    private static XElement? BuildTextFill(MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
    {
        var textColor = TryGetLiteralColor(layer, "text-color", diagnostics);
        var textOpacity = TryGetLiteralNumber(layer, "text-opacity", diagnostics);
        return !string.IsNullOrEmpty(textColor) || textOpacity.HasValue ? BuildFill(textColor, textOpacity) : null;
    }

    private static XElement? BuildHalo(MapLibreStyleLayer layer, List<SldConversionDiagnostic> diagnostics)
    {
        var haloColor = TryGetLiteralColor(layer, "text-halo-color", diagnostics);
        var haloWidth = TryGetLiteralNumber(layer, "text-halo-width", diagnostics);
        if (!haloWidth.HasValue && string.IsNullOrEmpty(haloColor))
        {
            return null;
        }

        return new XElement(Sld + "Halo",
            haloWidth.HasValue ? new XElement(Sld + "Radius", FormatNumber(haloWidth.Value)) : null,
            string.IsNullOrEmpty(haloColor) ? null : BuildFill(haloColor, null));
    }

    private static XElement BuildLabel(string textField)
    {
        // {fieldName} → ogc:PropertyName; otherwise treat as literal text.
        if (textField.Length > 2 && textField.StartsWith('{') && textField.EndsWith('}'))
        {
            var propertyName = textField[1..^1];
            return new XElement(Sld + "Label",
                new XElement(Ogc + "PropertyName", propertyName));
        }

        return new XElement(Sld + "Label", textField);
    }

    // SLD writes a colour only as #rrggbb, with any transparency in the matching opacity parameter.
    private static (string? Color, double? Opacity) NormalizeSldColor(string? color, double? opacity)
    {
        if (string.IsNullOrEmpty(color))
        {
            return (color, opacity);
        }

        var trimmed = color.Trim();
        var isSldColor = trimmed.StartsWith('#') && trimmed.Length == 7;
        if (isSldColor || !StyleJsonUtilities.TryParseMapLibreColor(trimmed, out var parsed))
        {
            return (trimmed, opacity);
        }

        var hex = string.Create(CultureInfo.InvariantCulture, $"#{parsed.R:x2}{parsed.G:x2}{parsed.B:x2}");
        if (parsed.A == 255)
        {
            return (hex, opacity);
        }

        var alpha = parsed.A / 255d;
        var combined = opacity.HasValue ? opacity.Value * alpha : alpha;
        return (hex, Math.Round(Math.Clamp(combined, 0d, 1d), 3, MidpointRounding.AwayFromZero));
    }

    private static XElement BuildCss(string name, string value) =>
        new(Sld + "CssParameter", new XAttribute("name", name), value);

    private static XElement? ConvertFilter(MapLibreExpression? filter, List<SldConversionDiagnostic> diagnostics, string? layerId)
    {
        if (!filter.HasValue || filter.Value.Kind != MapLibreExpressionKind.Array)
        {
            return null;
        }

        var converted = ConvertFilterExpression(filter.Value, diagnostics, layerId);
        if (converted == null)
        {
            return null;
        }

        return new XElement(Ogc + "Filter", converted);
    }

    private static XElement? ConvertFilterExpression(MapLibreExpression expression, List<SldConversionDiagnostic> diagnostics, string? layerId)
    {
        if (expression.Kind != MapLibreExpressionKind.Array || expression.Items is null || expression.Items.Length == 0)
        {
            return null;
        }

        var head = expression.Items[0];
        if (head.Kind != MapLibreExpressionKind.String || head.StringValue is null)
        {
            diagnostics.Add(Warn(
                "filter",
                "Filter expression operator must be a string literal; filter omitted.",
                layerId));
            return null;
        }

        var op = head.StringValue;
        switch (op)
        {
            case "all":
                {
                    var element = new XElement(Ogc + "And");
                    if (!TryAppendOperands(element, expression.Items, diagnostics, layerId))
                    {
                        return null;
                    }

                    return element.Elements().Any() ? element : null;
                }

            case "any":
                {
                    var element = new XElement(Ogc + "Or");
                    if (!TryAppendOperands(element, expression.Items, diagnostics, layerId))
                    {
                        return null;
                    }

                    return element.Elements().Any() ? element : null;
                }

            case "!":
                {
                    if (expression.Items.Length < 2)
                    {
                        return null;
                    }

                    var inner = ConvertFilterExpression(expression.Items[1], diagnostics, layerId);
                    return inner == null ? null : new XElement(Ogc + "Not", inner);
                }

            case "==":
                return ConvertComparison("PropertyIsEqualTo", expression, diagnostics, layerId);
            case "!=":
                return ConvertComparison("PropertyIsNotEqualTo", expression, diagnostics, layerId);
            case "<":
                return ConvertComparison("PropertyIsLessThan", expression, diagnostics, layerId);
            case "<=":
                return ConvertComparison("PropertyIsLessThanOrEqualTo", expression, diagnostics, layerId);
            case ">":
                return ConvertComparison("PropertyIsGreaterThan", expression, diagnostics, layerId);
            case ">=":
                return ConvertComparison("PropertyIsGreaterThanOrEqualTo", expression, diagnostics, layerId);

            default:
                diagnostics.Add(Warn(
                    "filter",
                    $"MapLibre filter operator '{op}' has no portable SLD form; filter omitted.",
                    layerId));
                return null;
        }
    }

    private static bool TryAppendOperands(XElement target, MapLibreExpression[] items, List<SldConversionDiagnostic> diagnostics, string? layerId)
    {
        for (var i = 1; i < items.Length; i++)
        {
            var converted = ConvertFilterExpression(items[i], diagnostics, layerId);
            if (converted == null)
            {
                // One of the operands could not be expressed in SLD; the caller must drop
                // the entire compound filter so the exported document does not silently
                // narrow (And) or broaden (Or) the original rule semantics.
                return false;
            }

            target.Add(converted);
        }

        return true;
    }

    private static XElement? ConvertComparison(string predicateName, MapLibreExpression expression, List<SldConversionDiagnostic> diagnostics, string? layerId)
    {
        if (expression.Items is null || expression.Items.Length < 3)
        {
            return null;
        }

        var lhs = expression.Items[1];
        var rhs = expression.Items[2];

        // SLD equality ignores whether the attribute holds text or a number; its ordering does not.
        var isEquality = predicateName is "PropertyIsEqualTo" or "PropertyIsNotEqualTo";
        if (isEquality && lhs.Items is [{ StringValue: "to-string" }, var convertedProperty])
        {
            lhs = convertedProperty;
        }

        if (!TryExtractPropertyName(lhs, out var propertyName))
        {
            diagnostics.Add(Warn(
                "filter",
                "Filter comparison left-hand side must be a property reference (`get`); filter omitted.",
                layerId));
            return null;
        }

        if (!TryExtractLiteral(rhs, out var literal))
        {
            diagnostics.Add(Warn(
                "filter",
                "Filter comparison right-hand side must be a literal value; filter omitted.",
                layerId));
            return null;
        }

        return new XElement(Ogc + predicateName,
            new XElement(Ogc + "PropertyName", propertyName),
            new XElement(Ogc + "Literal", literal));
    }

    private static bool TryExtractPropertyName(MapLibreExpression expr, out string propertyName)
    {
        propertyName = string.Empty;
        if (expr.Kind == MapLibreExpressionKind.Array
            && expr.Items is { Length: 2 } items
            && items[0].Kind == MapLibreExpressionKind.String
            && items[0].StringValue == "get"
            && items[1].Kind == MapLibreExpressionKind.String
            && items[1].StringValue is { } name)
        {
            propertyName = name;
            return true;
        }

        return false;
    }

    private static bool TryExtractLiteral(MapLibreExpression expr, out string literal)
    {
        switch (expr.Kind)
        {
            case MapLibreExpressionKind.String:
                literal = expr.StringValue ?? string.Empty;
                return true;
            case MapLibreExpressionKind.Number:
                literal = expr.NumberValue.ToString("R", CultureInfo.InvariantCulture);
                return true;
            case MapLibreExpressionKind.Boolean:
                literal = expr.BoolValue ? "true" : "false";
                return true;
            default:
                literal = string.Empty;
                return false;
        }
    }

    private static string? TryGetLiteralString(MapLibreStyleLayer layer, string key, List<SldConversionDiagnostic> diagnostics, bool isLayout = false)
    {
        var dict = isLayout ? layer.Layout : layer.Paint;
        if (dict == null || !dict.TryGetValue(key, out var expr))
        {
            return null;
        }

        if (expr.Kind == MapLibreExpressionKind.String)
        {
            return expr.StringValue;
        }

        diagnostics.Add(Warn(
            key,
            $"Property '{key}' is a non-literal expression and was omitted from SLD output.",
            layer.Id));
        return null;
    }

    private static string? TryGetLiteralColor(MapLibreStyleLayer layer, string key, List<SldConversionDiagnostic> diagnostics)
    {
        var color = TryGetLiteralString(layer, key, diagnostics);
        if (string.IsNullOrEmpty(color) || StyleJsonUtilities.TryParseMapLibreColor(color, out _))
        {
            return color;
        }

        diagnostics.Add(Warn(
            key,
            $"Property '{key}' is not a colour SLD can express and was omitted from SLD output.",
            layer.Id));
        return null;
    }

    private static double? TryGetLiteralNumber(MapLibreStyleLayer layer, string key, List<SldConversionDiagnostic> diagnostics, bool isLayout = false)
    {
        var dict = isLayout ? layer.Layout : layer.Paint;
        if (dict == null || !dict.TryGetValue(key, out var expr))
        {
            return null;
        }

        if (expr.Kind == MapLibreExpressionKind.Number)
        {
            return expr.NumberValue;
        }

        diagnostics.Add(Warn(
            key,
            $"Property '{key}' is a non-literal expression and was omitted from SLD output.",
            layer.Id));
        return null;
    }

    private static double[]? TryGetLiteralNumberArray(MapLibreStyleLayer layer, string key, List<SldConversionDiagnostic> diagnostics)
    {
        if (layer.Paint == null || !layer.Paint.TryGetValue(key, out var expr))
        {
            return null;
        }

        if (expr.Kind != MapLibreExpressionKind.Array || expr.Items is null)
        {
            diagnostics.Add(Warn(
                key,
                $"Property '{key}' is not a literal array and was omitted from SLD output.",
                layer.Id));
            return null;
        }

        var result = new double[expr.Items.Length];
        for (var i = 0; i < expr.Items.Length; i++)
        {
            if (expr.Items[i].Kind != MapLibreExpressionKind.Number)
            {
                diagnostics.Add(Warn(
                    key,
                    $"Property '{key}' contains a non-numeric element and was omitted from SLD output.",
                    layer.Id));
                return null;
            }

            result[i] = expr.Items[i].NumberValue;
        }

        return result;
    }

    private static double ZoomToScale(double zoom)
        => RenderZoom.ScaleDenominatorAt(Math.Clamp(zoom, 0d, 24d));

    private static string FormatNumber(double value)
        => value.ToString("R", CultureInfo.InvariantCulture);

    private static SldConversionDiagnostic Warn(string construct, string message, string? ruleName) => new()
    {
        Severity = SldDiagnosticSeverity.Warning,
        Construct = construct,
        Message = message,
        RuleName = ruleName
    };
}
