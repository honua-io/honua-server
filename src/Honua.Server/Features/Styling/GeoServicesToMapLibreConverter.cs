// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using System.Text.Json;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Features.Styling.Domain;
using GeometryType = Honua.Core.Features.Metadata.Domain.V2.MetadataV2GeometryType;

namespace Honua.Server.Features.Styling;

internal static class GeoServicesToMapLibreConverter
{
    internal const int MaxRendererClasses = 256;
    internal const double MaxSymbolSizePoints = 256d;
    internal const double MaxLineWidthPoints = 128d;
    private const double OffsetEqualityEpsilon = 0.01d;

    public static StyleConversionResult Convert(JsonElement drawingInfo, StyleLayerDescriptor layer)
    {
        var unsupported = new List<UnsupportedSymbolizerInfo>();
        var styleJson = ConvertRenderer(drawingInfo, layer, unsupported);
        if (layer.GeometryType is not GeometryType.None)
        {
            styleJson = GeoServicesLabelingConverter.AppendLabelLayers(
                styleJson,
                drawingInfo,
                new LabelingConversionContext(layer, unsupported));
        }

        styleJson = GeoServicesClassSymbology.Record(LayerTransparency.Apply(styleJson, drawingInfo), drawingInfo);
        return new StyleConversionResult(styleJson, unsupported);
    }

    private static string ConvertRenderer(
        JsonElement drawingInfo,
        StyleLayerDescriptor layer,
        List<UnsupportedSymbolizerInfo> unsupported)
    {
        if (layer.GeometryType is GeometryType.None)
        {
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        if (!drawingInfo.TryGetProperty("renderer", out var renderer) || renderer.ValueKind != JsonValueKind.Object)
        {
            unsupported.Add(new UnsupportedSymbolizerInfo
            {
                Code = StyleErrorCodes.RendererPayloadIncomplete,
                SymbolizerType = string.Empty,
                Guidance = "drawingInfo did not include a 'renderer' object; default style was applied."
            });
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        var rendererType = renderer.TryGetProperty("type", out var typeElement)
            && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()
            : null;

        switch (rendererType)
        {
            case "simple":
                return ConvertSimpleRenderer(renderer, layer, unsupported);
            case "uniqueValue":
                return ConvertUniqueValueRenderer(renderer, layer, unsupported);
            case "classBreaks":
                return ConvertClassBreaksRenderer(renderer, layer, unsupported);
            default:
                unsupported.Add(new UnsupportedSymbolizerInfo
                {
                    Code = StyleErrorCodes.RendererTypeUnsupported,
                    SymbolizerType = rendererType ?? string.Empty,
                    Guidance = "Renderer type is not supported. Use 'simple', 'uniqueValue', or 'classBreaks', or submit a MapLibre style."
                });
                return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }
    }

    private static readonly string[] SupportedPointSymbolTypes = ["esriSMS", "esriPMS"];
    private static readonly string[] SupportedLineSymbolTypes = ["esriSLS"];
    private static readonly string[] SupportedFillSymbolTypes = ["esriSFS"];

    private static void RecordPayloadIncomplete(
        List<UnsupportedSymbolizerInfo> unsupported,
        string rendererType,
        string detail)
    {
        unsupported.Add(new UnsupportedSymbolizerInfo
        {
            Code = StyleErrorCodes.RendererPayloadIncomplete,
            SymbolizerType = rendererType,
            Guidance = $"'{rendererType}' renderer payload was incomplete: {detail}. Default style was applied."
        });
    }


    private static void ValidateSymbolType(
        JsonElement symbol,
        StyleLayerDescriptor layer,
        List<UnsupportedSymbolizerInfo> unsupported)
    {
        if (!TryGetSymbolType(symbol, out var symbolType))
        {
            return;
        }

        var supported = layer.GeometryType switch
        {
            GeometryType.Point or GeometryType.MultiPoint => SupportedPointSymbolTypes,
            GeometryType.LineString or GeometryType.MultiLineString => SupportedLineSymbolTypes,
            GeometryType.Polygon or GeometryType.MultiPolygon or GeometryType.GeometryCollection => SupportedFillSymbolTypes,
            _ => null
        };

        if (supported == null)
        {
            return;
        }

        if (supported.Any(allowed => string.Equals(allowed, symbolType, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        unsupported.Add(new UnsupportedSymbolizerInfo
        {
            Code = StyleErrorCodes.SymbolTypeUnsupported,
            SymbolizerType = symbolType ?? string.Empty,
            Guidance = $"Symbol type '{symbolType}' is not supported for the layer geometry; default symbology was applied."
        });
    }

    private static void RecordPictureMarkerPartialIfNeeded(
        IReadOnlyCollection<PictureMarkerPayload> payloads,
        List<UnsupportedSymbolizerInfo> unsupported)
    {
        if (payloads.Count == 0)
        {
            return;
        }

        if (TryGetUniformPictureMarkerLayout(payloads, out _))
        {
            return;
        }

        var hasLayoutHints = payloads.Any(payload =>
            Math.Abs(payload.XOffset ?? 0d) > OffsetEqualityEpsilon
            || Math.Abs(payload.YOffset ?? 0d) > OffsetEqualityEpsilon
            || Math.Abs(payload.Angle ?? 0d) > OffsetEqualityEpsilon);

        if (!hasLayoutHints)
        {
            return;
        }

        unsupported.Add(new UnsupportedSymbolizerInfo
        {
            Code = StyleErrorCodes.PictureMarkerPartial,
            SymbolizerType = "esriPMS",
            Guidance = "Picture marker images were preserved in style metadata, but per-stop offsets or rotation could not be projected onto a single icon-offset/icon-rotate layout."
        });
    }

    private static void RecordPictureMarkerServerFallback(List<UnsupportedSymbolizerInfo> unsupported)
        => unsupported.Add(new UnsupportedSymbolizerInfo
        {
            Code = StyleErrorCodes.PictureMarkerServerFallback,
            SymbolizerType = "esriPMS",
            Guidance = "Server-rendered maps (export, WMS, OGC API Maps and raster tiles) draw a default marker in place of a picture marker; clients that draw from the drawingInfo show the picture."
        });

    private static string ConvertSimpleRenderer(
        JsonElement renderer,
        StyleLayerDescriptor layer,
        List<UnsupportedSymbolizerInfo> unsupported)
    {
        if (!renderer.TryGetProperty("symbol", out var symbol) || symbol.ValueKind != JsonValueKind.Object)
        {
            RecordPayloadIncomplete(unsupported, "simple", "missing 'symbol' object");
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        ValidateSymbolType(symbol, layer, unsupported);
        GeoServicesRendererOptionWarnings.RecordVisualVariables(renderer, "simple", unsupported);

        var sourceId = StyleDefaults.GetSourceId(layer);
        var layers = new List<Dictionary<string, object?>>();

        switch (layer.GeometryType)
        {
            case GeometryType.Point:
            case GeometryType.MultiPoint:
                if (TryGetPictureMarkerPayload(symbol, out var picturePayload))
                {
                    RecordPictureMarkerServerFallback(unsupported);
                    return StyleJsonUtilities.Serialize(BuildPictureMarkerStyle(layer, picturePayload));
                }

                layers.Add(BuildPointLayer(layer, sourceId, symbol));
                break;
            case GeometryType.LineString:
            case GeometryType.MultiLineString:
                layers.Add(BuildLineLayer(layer, sourceId, symbol));
                break;
            case GeometryType.Polygon:
            case GeometryType.MultiPolygon:
            case GeometryType.GeometryCollection:
                BuildPolygonLayers(layer, sourceId, symbol, layers);
                break;
            default:
                return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        var style = StyleDefaults.BuildStyleDocument(layer, layers);
        return StyleJsonUtilities.Serialize(style);
    }

    private static string ConvertUniqueValueRenderer(
        JsonElement renderer,
        StyleLayerDescriptor layer,
        List<UnsupportedSymbolizerInfo> unsupported)
    {
        var fieldName = TryGetRendererField(renderer, out var field)
            ? field
            : null;

        if (string.IsNullOrWhiteSpace(fieldName))
        {
            RecordPayloadIncomplete(unsupported, "uniqueValue", "missing 'field1' or 'field' string");
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        GeoServicesRendererOptionWarnings.RecordForUniqueValue(renderer, unsupported);

        if (!renderer.TryGetProperty("uniqueValueInfos", out var infos) || infos.ValueKind != JsonValueKind.Array)
        {
            RecordPayloadIncomplete(unsupported, "uniqueValue", "missing 'uniqueValueInfos' array");
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        if (infos.GetArrayLength() > MaxRendererClasses)
        {
            RecordPayloadIncomplete(unsupported, "uniqueValue", $"exceeds maximum of {MaxRendererClasses} classes");
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        if (layer.GeometryType is GeometryType.Point or GeometryType.MultiPoint
            && TryBuildPictureMarkerUniqueValueStyle(layer, fieldName, infos, renderer, unsupported, out var pictureStyle))
        {
            return StyleJsonUtilities.Serialize(pictureStyle);
        }

        // GeoServices values and vector-tile attributes are not guaranteed to use
        // the same JSON scalar type. Normalize both sides to strings so a GSR
        // numeric category still matches a string-encoded tile attribute.
        var matchExpr = new List<object?> { "match", new object?[] { "to-string", new object?[] { "get", fieldName } } };
        var classEntries = new List<UniqueValueClassEntry>();

        foreach (var info in infos.EnumerateArray())
        {
            if (info.ValueKind != JsonValueKind.Object
                || !info.TryGetProperty("value", out var valueElement)
                || !info.TryGetProperty("symbol", out var symbol)
                || symbol.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            ValidateSymbolType(symbol, layer, unsupported);

            if (!TryGetSymbolColor(symbol, out var color))
            {
                continue;
            }

            var key = ConvertValueTokenAsString(valueElement);
            var resolved = ResolveClassSymbol(layer, symbol, color);
            classEntries.Add(new UniqueValueClassEntry(key, resolved));
            matchExpr.Add(key);
            matchExpr.Add(resolved.Color);
        }

        if (classEntries.Count == 0)
        {
            RecordPayloadIncomplete(unsupported, "uniqueValue", "no parseable 'uniqueValueInfos' entries");
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        var defaultResolved = TryResolveDefaultSymbol(layer, renderer);
        var fallbackStr = defaultResolved?.Color ?? StyleDefaults.NoSymbolColor;
        matchExpr.Add(fallbackStr);

        // Guard null/missing values: to-string(null) → "" would silently match
        // an empty-string category instead of falling through to the default.
        // The non-null guard routes missing/null features to the fallback,
        // matching GeoServices uniqueValue defaultSymbol semantics.
        var expression = new List<object?> { "case", StyleDefaults.BuildNonNullFieldGuard(fieldName), matchExpr, fallbackStr };

        var lineDashArray = layer.GeometryType is GeometryType.LineString or GeometryType.MultiLineString
            ? GetUniformLineDashArray(infos.EnumerateArray())
            : null;

        var layers = GeoServicesPerClassPaintBuilder.BuildUniqueValueLayers(
            new UniqueValuePaintInput
            {
                Layer = layer,
                FieldName = fieldName,
                Classes = classEntries,
                DefaultSymbol = defaultResolved,
                UniformLineDashArray = lineDashArray
            },
            expression);
        if (defaultResolved is null)
        {
            DrawOnlyClassifiedFeatures(layers, BuildUniqueValueMembership(fieldName, matchExpr));
        }

        var style = StyleDefaults.BuildStyleDocument(layer, layers);
        return StyleJsonUtilities.Serialize(style);
    }

    // True for a feature some category draws: the colour match with every category mapped to true.
    private static List<object?> BuildUniqueValueMembership(string fieldName, List<object?> colorMatch)
    {
        var membership = new List<object?> { "match", colorMatch[1] };
        for (var i = 2; i < colorMatch.Count - 1; i += 2)
        {
            membership.Add(colorMatch[i]);
            membership.Add(true);
        }

        membership.Add(false);
        return ["all", StyleDefaults.BuildNonNullFieldGuard(fieldName), membership];
    }

    // Without a defaultSymbol a GeoServices client draws nothing for an unclassified feature, outline
    // and marker stroke included, so every produced layer skips it.
    private static void DrawOnlyClassifiedFeatures(List<Dictionary<string, object?>> layers, List<object?> membership)
    {
        foreach (var styleLayer in layers)
        {
            styleLayer["filter"] = membership;
        }
    }

    private static string ConvertClassBreaksRenderer(
        JsonElement renderer,
        StyleLayerDescriptor layer,
        List<UnsupportedSymbolizerInfo> unsupported)
    {
        var fieldName = TryGetRendererField(renderer, out var field)
            ? field
            : null;

        if (string.IsNullOrWhiteSpace(fieldName))
        {
            RecordPayloadIncomplete(unsupported, "classBreaks", "missing 'field' string");
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        GeoServicesRendererOptionWarnings.RecordForClassBreaks(renderer, unsupported);

        if (!renderer.TryGetProperty("classBreakInfos", out var infos) || infos.ValueKind != JsonValueKind.Array)
        {
            RecordPayloadIncomplete(unsupported, "classBreaks", "missing 'classBreakInfos' array");
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        if (infos.GetArrayLength() > MaxRendererClasses)
        {
            RecordPayloadIncomplete(unsupported, "classBreaks", $"exceeds maximum of {MaxRendererClasses} classes");
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        if (layer.GeometryType is GeometryType.Point or GeometryType.MultiPoint
            && TryBuildPictureMarkerClassBreakStyle(layer, fieldName, infos, renderer, unsupported, out var pictureStyle))
        {
            return StyleJsonUtilities.Serialize(pictureStyle);
        }

        var breaks = new List<ClassBreak>();
        foreach (var info in infos.EnumerateArray())
        {
            if (info.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!info.TryGetProperty("classMaxValue", out var maxElement))
            {
                continue;
            }

            if (!StyleParsingHelpers.TryGetDouble(maxElement, out var maxValue))
            {
                continue;
            }

            if (!info.TryGetProperty("symbol", out var symbol) || symbol.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            ValidateSymbolType(symbol, layer, unsupported);

            if (!TryGetSymbolColor(symbol, out var color))
            {
                continue;
            }

            breaks.Add(new ClassBreak { MinValue = TryGetNumber(info, "classMinValue"), MaxValue = maxValue, Color = color, Symbol = symbol });
        }

        if (breaks.Count == 0)
        {
            RecordPayloadIncomplete(unsupported, "classBreaks", "no parseable 'classBreakInfos' entries");
            return StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        }

        var defaultResolved = TryResolveDefaultSymbol(layer, renderer);
        var minValue = TryGetNumber(renderer, "minValue") ?? breaks[0].MinValue;
        var classLayout = new ClassBreakLayout
        {
            Field = fieldName,
            Classes = [.. breaks.Select((classBreak, index) => new ClassRange(
                index == 0 ? null : classBreak.MinValue, classBreak.MaxValue, classBreak.Color.ToRgbaString()))],
            MinValue = minValue,
            FallbackValue = defaultResolved?.Color ?? StyleDefaults.NoSymbolColor,
        };
        var expression = ClassBreakExpression.Build(classLayout);

        var lineDashArray = layer.GeometryType is GeometryType.LineString or GeometryType.MultiLineString
            ? GetUniformLineDashArray(breaks.Select(breakInfo => breakInfo.Symbol))
            : null;

        var layers = GeoServicesPerClassPaintBuilder.BuildClassBreakLayers(
            new ClassBreakPaintInput
            {
                Layer = layer,
                FieldName = fieldName,
                MinValue = minValue,
                Classes = [.. breaks.Select(classBreak => new ClassBreakClassEntry(
                    classBreak.MinValue,
                    classBreak.MaxValue,
                    ResolveClassSymbol(layer, classBreak.Symbol, classBreak.Color)))],
                DefaultSymbol = defaultResolved,
                UniformLineDashArray = lineDashArray
            },
            expression);
        if (defaultResolved is null)
        {
            DrawOnlyClassifiedFeatures(layers, ClassBreakExpression.BuildMembership(classLayout));
        }

        var style = StyleDefaults.BuildStyleDocument(layer, layers);
        return StyleJsonUtilities.Serialize(style);
    }

    private static ResolvedClassSymbol? TryResolveDefaultSymbol(StyleLayerDescriptor layer, JsonElement renderer)
        => renderer.TryGetProperty("defaultSymbol", out var defaultSymbol)
            && defaultSymbol.ValueKind == JsonValueKind.Object
            && TryGetSymbolColor(defaultSymbol, out var color)
                ? ResolveClassSymbol(layer, defaultSymbol, color)
                : null;

    private static ResolvedClassSymbol ResolveClassSymbol(
        StyleLayerDescriptor layer,
        JsonElement symbol,
        StyleColor color)
        => new()
        {
            Color = color.ToRgbaString(),
            SizePx = TryGetNumber(symbol, "size") is { } sizePt ? StyleUnitConversions.PointsToPixels(ClampSymbolSize(sizePt)) : null,
            LineWidthPx = TryGetNumber(symbol, "width") is { } widthPt ? StyleUnitConversions.PointsToPixels(ClampLineWidth(widthPt)) : null,
            Outline = TryResolveSymbolOutline(layer, symbol)
        };

    private static ResolvedSymbolOutline? TryResolveSymbolOutline(StyleLayerDescriptor layer, JsonElement symbol)
    {
        if (layer.GeometryType is GeometryType.LineString or GeometryType.MultiLineString
            || !symbol.TryGetProperty("outline", out var outline)
            || outline.ValueKind != JsonValueKind.Object
            || !outline.TryGetProperty("color", out var colorElement)
            || !StyleJsonUtilities.TryParseGeoServicesColor(colorElement, out var color))
        {
            return null;
        }

        var widthPt = ClampLineWidth(TryGetNumber(outline, "width") ?? StyleDefaults.DefaultOutlineWidthPoints);
        var dashArray = TryGetLineDashArray(outline, out var dash) ? dash : null;
        return new ResolvedSymbolOutline(color.ToRgbaString(), StyleUnitConversions.PointsToPixels(widthPt), dashArray);
    }

    private static double ClampSymbolSize(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 0d, MaxSymbolSizePoints) : StyleDefaults.DefaultPointSizePoints;

    private static double ClampLineWidth(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 0d, MaxLineWidthPoints) : StyleDefaults.DefaultLineWidthPoints;

    private readonly record struct ClassBreak
    {
        public double? MinValue { get; init; }

        public double MaxValue { get; init; }

        public StyleColor Color { get; init; }

        public JsonElement Symbol { get; init; }
    }

    private static Dictionary<string, object?> BuildPointLayer(StyleLayerDescriptor layer, string sourceId, JsonElement symbol)
    {
        _ = TryGetSymbolColor(symbol, out var color);
        var sizePt = ClampSymbolSize(TryGetNumber(symbol, "size") ?? StyleDefaults.DefaultPointSizePoints);
        var paint = new Dictionary<string, object?>
        {
            ["circle-color"] = color.ToRgbaString(),
            ["circle-radius"] = StyleUnitConversions.PointsToPixels(sizePt) / 2d
        };

        var outline = TryBuildOutlinePaint(layer, symbol);
        if (outline != null)
        {
            if (outline.TryGetValue("line-color", out var strokeColor))
            {
                paint["circle-stroke-color"] = strokeColor;
            }

            if (outline.TryGetValue("line-width", out var strokeWidth))
            {
                paint["circle-stroke-width"] = strokeWidth;
            }
        }

        return BuildLayer(layer, sourceId, "circle", paint, "circle");
    }

    private static Dictionary<string, object?> BuildLineLayer(StyleLayerDescriptor layer, string sourceId, JsonElement symbol)
    {
        _ = TryGetSymbolColor(symbol, out var color);
        var widthPt = ClampLineWidth(TryGetNumber(symbol, "width") ?? StyleDefaults.DefaultLineWidthPoints);
        var paint = new Dictionary<string, object?>
        {
            ["line-color"] = color.ToRgbaString(),
            ["line-width"] = StyleUnitConversions.PointsToPixels(widthPt)
        };

        if (TryGetLineDashArray(symbol, out var dashArray))
        {
            paint["line-dasharray"] = dashArray;
        }

        return BuildLayer(layer, sourceId, "line", paint, "line");
    }

    private static void BuildPolygonLayers(
        StyleLayerDescriptor layer,
        string sourceId,
        JsonElement symbol,
        List<Dictionary<string, object?>> layers)
    {
        _ = TryGetSymbolColor(symbol, out var color);
        var paint = new Dictionary<string, object?>
        {
            ["fill-color"] = color.ToRgbaString()
        };

        if (TryGetFillOpacityOverride(symbol, out var fillOpacity))
        {
            paint["fill-opacity"] = fillOpacity;
        }

        layers.Add(BuildLayer(layer, sourceId, "fill", paint, "fill"));

        var outline = TryBuildOutlinePaint(layer, symbol);
        if (outline != null)
        {
            layers.Add(BuildLayer(layer, sourceId, "outline", outline, "line"));
        }
    }

    private static Dictionary<string, object?> BuildLayer(
        StyleLayerDescriptor layer,
        string sourceId,
        string idSuffix,
        Dictionary<string, object?> paint,
        string type)
        => new()
        {
            ["id"] = $"layer-{layer.Id}-{idSuffix}",
            ["type"] = type,
            ["source"] = sourceId,
            ["source-layer"] = StyleDefaults.SourceLayerName,
            ["paint"] = paint
        };

    private static Dictionary<string, object?> BuildSymbolLayer(
        StyleLayerDescriptor layer,
        string sourceId,
        Dictionary<string, object?> layout)
        => new()
        {
            ["id"] = $"layer-{layer.Id}-symbol",
            ["type"] = "symbol",
            ["source"] = sourceId,
            ["source-layer"] = StyleDefaults.SourceLayerName,
            ["layout"] = layout
        };

    private static Dictionary<string, object?> BuildPictureMarkerStyle(
        StyleLayerDescriptor layer,
        PictureMarkerPayload payload)
    {
        var sourceId = StyleDefaults.GetSourceId(layer);
        var imageId = BuildPictureMarkerId(layer.Id, 0);
        var layout = new Dictionary<string, object?>
        {
            ["icon-image"] = imageId
        };

        if (TryGetUniformPictureMarkerLayout([payload], out var markerLayout))
        {
            ApplyPictureMarkerLayout(layout, markerLayout);
        }

        var layers = new List<Dictionary<string, object?>>
        {
            BuildSymbolLayer(layer, sourceId, layout)
        };

        var style = StyleDefaults.BuildStyleDocument(layer, layers);
        AppendPictureMarkerMetadata(style, [new PictureMarkerImage(imageId, payload)]);
        return style;
    }

    private static bool TryGetRendererField(JsonElement renderer, out string field)
    {
        field = string.Empty;

        if (renderer.TryGetProperty("field1", out var fieldElement) && fieldElement.ValueKind == JsonValueKind.String)
        {
            field = fieldElement.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(field);
        }

        if (renderer.TryGetProperty("field", out var altField) && altField.ValueKind == JsonValueKind.String)
        {
            field = altField.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(field);
        }

        return false;
    }

    private static bool TryBuildPictureMarkerUniqueValueStyle(
        StyleLayerDescriptor layer,
        string fieldName,
        JsonElement infos,
        JsonElement renderer,
        List<UnsupportedSymbolizerInfo> unsupported,
        out Dictionary<string, object?> style)
    {
        style = new Dictionary<string, object?>();

        var stops = new List<(string Value, PictureMarkerPayload Payload)>();
        var sawColorOnlyStop = false;
        foreach (var info in infos.EnumerateArray())
        {
            if (info.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!info.TryGetProperty("value", out var valueElement))
            {
                continue;
            }

            if (!info.TryGetProperty("symbol", out var symbol) || symbol.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            // Skip non-esriPMS stops without aborting so we can detect a mixed
            // esriPMS / non-esriPMS renderer below.  A non-esriPMS stop on its
            // own is fine — the color path will handle it — but mixed with an
            // esriPMS stop it would silently drop the image metadata.
            if (!TryGetSymbolType(symbol, out var symbolType)
                || !string.Equals(symbolType, "esriPMS", StringComparison.OrdinalIgnoreCase))
            {
                sawColorOnlyStop = true;
                continue;
            }

            if (!TryGetPictureMarkerPayload(symbol, out var payload))
            {
                // Malformed esriPMS (missing url AND imageData): keep the
                // existing "fall through to color path" contract so the layer
                // still renders something useful.
                return false;
            }

            stops.Add((ConvertValueTokenAsString(valueElement), payload));
        }

        if (stops.Count == 0)
        {
            return false;
        }

        if (sawColorOnlyStop)
        {
            // At least one esriPMS stop ships image metadata that the color
            // fallback path cannot preserve.  Record PICTURE_MARKER_PARTIAL so
            // the no-silent-drop contract holds, then return false to let the
            // generic color path render a usable layer.
            unsupported.Add(new UnsupportedSymbolizerInfo
            {
                Code = StyleErrorCodes.PictureMarkerPartial,
                SymbolizerType = "esriPMS",
                Guidance = "Picture marker images mixed with non-esriPMS symbols in a uniqueValue renderer; image metadata could not be preserved alongside the color fallback. Use a uniform esriPMS renderer to keep image symbology."
            });
            return false;
        }

        // Collect the optional defaultSymbol payload up front so the partial-layout
        // diagnostic and the layout uniformity check both see the full set of images
        // that ship in the symbol layer.  A defaultSymbol with a divergent
        // xoffset/yoffset/angle would otherwise suppress icon-offset/icon-rotate
        // emission without recording PICTURE_MARKER_PARTIAL.
        PictureMarkerPayload? defaultPayload = null;
        if (renderer.TryGetProperty("defaultSymbol", out var defaultSymbol)
            && defaultSymbol.ValueKind == JsonValueKind.Object
            && TryGetPictureMarkerPayload(defaultSymbol, out var defaultParsed))
        {
            defaultPayload = defaultParsed;
        }

        var allPayloads = new List<PictureMarkerPayload>(stops.Count + 1);
        foreach (var stop in stops)
        {
            allPayloads.Add(stop.Payload);
        }
        if (defaultPayload is { } defaultPayloadValue)
        {
            allPayloads.Add(defaultPayloadValue);
        }

        RecordPictureMarkerPartialIfNeeded(allPayloads, unsupported);
        RecordPictureMarkerServerFallback(unsupported);

        var images = new List<PictureMarkerImage>();
        var matchExpr = new List<object?> { "match", new object?[] { "to-string", new object?[] { "get", fieldName } } };
        var index = 0;

        foreach (var stop in stops)
        {
            var imageId = BuildPictureMarkerId(layer.Id, index++);
            images.Add(new PictureMarkerImage(imageId, stop.Payload));
            matchExpr.Add(stop.Value);
            matchExpr.Add(imageId);
        }

        var fallbackId = string.Empty;
        if (defaultPayload is { } defaultPayloadForImage)
        {
            fallbackId = BuildPictureMarkerId(layer.Id, index);
            images.Add(new PictureMarkerImage(fallbackId, defaultPayloadForImage));
        }

        matchExpr.Add(fallbackId);

        // Guard null/missing values — mirrors the color match guard above.
        var expression = new List<object?> { "case", StyleDefaults.BuildNonNullFieldGuard(fieldName), matchExpr, fallbackId };

        var layout = new Dictionary<string, object?>
        {
            ["icon-image"] = expression
        };

        if (TryGetUniformPictureMarkerLayout(allPayloads, out var markerLayout))
        {
            ApplyPictureMarkerLayout(layout, markerLayout);
        }

        var sourceId = StyleDefaults.GetSourceId(layer);
        var layers = new List<Dictionary<string, object?>>
        {
            BuildSymbolLayer(layer, sourceId, layout)
        };
        if (defaultPayload is null)
        {
            DrawOnlyClassifiedFeatures(layers, BuildUniqueValueMembership(fieldName, matchExpr));
        }

        style = StyleDefaults.BuildStyleDocument(layer, layers);
        AppendPictureMarkerMetadata(style, images);
        return true;
    }

    private static bool TryBuildPictureMarkerClassBreakStyle(
        StyleLayerDescriptor layer,
        string fieldName,
        JsonElement infos,
        JsonElement renderer,
        List<UnsupportedSymbolizerInfo> unsupported,
        out Dictionary<string, object?> style)
    {
        style = new Dictionary<string, object?>();

        var stops = new List<(double? MinValue, double MaxValue, PictureMarkerPayload Payload)>();
        var sawColorOnlyStop = false;
        foreach (var info in infos.EnumerateArray())
        {
            if (info.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!info.TryGetProperty("classMaxValue", out var maxElement))
            {
                continue;
            }

            if (!StyleParsingHelpers.TryGetDouble(maxElement, out var maxValue))
            {
                continue;
            }

            if (!info.TryGetProperty("symbol", out var symbol) || symbol.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            // Skip non-esriPMS stops without aborting so we can detect a mixed
            // esriPMS / non-esriPMS renderer below.  Mirrors the uniqueValue
            // contract so the no-silent-drop guarantee holds for classBreaks.
            if (!TryGetSymbolType(symbol, out var symbolType)
                || !string.Equals(symbolType, "esriPMS", StringComparison.OrdinalIgnoreCase))
            {
                sawColorOnlyStop = true;
                continue;
            }

            if (!TryGetPictureMarkerPayload(symbol, out var payload))
            {
                // Malformed esriPMS (missing url AND imageData): keep the
                // existing "fall through to color path" contract so the layer
                // still renders something useful.
                return false;
            }

            stops.Add((TryGetNumber(info, "classMinValue"), maxValue, payload));
        }

        if (stops.Count == 0)
        {
            return false;
        }

        if (sawColorOnlyStop)
        {
            // At least one esriPMS stop ships image metadata that the color
            // fallback path cannot preserve.  Record PICTURE_MARKER_PARTIAL so
            // the no-silent-drop contract holds, then return false to let the
            // generic color path render a usable layer.
            unsupported.Add(new UnsupportedSymbolizerInfo
            {
                Code = StyleErrorCodes.PictureMarkerPartial,
                SymbolizerType = "esriPMS",
                Guidance = "Picture marker images mixed with non-esriPMS symbols in a classBreaks renderer; image metadata could not be preserved alongside the color fallback. Use a uniform esriPMS renderer to keep image symbology."
            });
            return false;
        }

        // Collect the optional defaultSymbol payload up front so the partial-layout
        // diagnostic and the layout uniformity check both see the full set of images
        // that ship in the symbol layer (mirrors the uniqueValue contract).
        PictureMarkerPayload? defaultPayload = null;
        if (renderer.TryGetProperty("defaultSymbol", out var defaultSymbol)
            && defaultSymbol.ValueKind == JsonValueKind.Object
            && TryGetPictureMarkerPayload(defaultSymbol, out var defaultParsed))
        {
            defaultPayload = defaultParsed;
        }

        var allPayloads = new List<PictureMarkerPayload>(stops.Count + 1);
        foreach (var stop in stops)
        {
            allPayloads.Add(stop.Payload);
        }
        if (defaultPayload is { } defaultPayloadValue)
        {
            allPayloads.Add(defaultPayloadValue);
        }

        RecordPictureMarkerPartialIfNeeded(allPayloads, unsupported);
        RecordPictureMarkerServerFallback(unsupported);

        var images = new List<PictureMarkerImage>(stops.Count + 1);
        var ranges = new List<ClassRange>(stops.Count);
        for (var i = 0; i < stops.Count; i++)
        {
            var imageId = BuildPictureMarkerId(layer.Id, i);
            images.Add(new PictureMarkerImage(imageId, stops[i].Payload));
            ranges.Add(new ClassRange(i == 0 ? null : stops[i].MinValue, stops[i].MaxValue, imageId));
        }

        var fallbackId = string.Empty;
        if (defaultPayload is { } defaultPayloadForImage)
        {
            fallbackId = BuildPictureMarkerId(layer.Id, stops.Count);
            images.Add(new PictureMarkerImage(fallbackId, defaultPayloadForImage));
        }

        var classLayout = new ClassBreakLayout
        {
            Field = fieldName,
            Classes = ranges,
            MinValue = TryGetNumber(renderer, "minValue") ?? stops[0].MinValue,
            FallbackValue = fallbackId
        };
        var expression = ClassBreakExpression.Build(classLayout);

        var layout = new Dictionary<string, object?>
        {
            ["icon-image"] = expression
        };

        if (TryGetUniformPictureMarkerLayout(allPayloads, out var markerLayout))
        {
            ApplyPictureMarkerLayout(layout, markerLayout);
        }

        var sourceId = StyleDefaults.GetSourceId(layer);
        var layers = new List<Dictionary<string, object?>>
        {
            BuildSymbolLayer(layer, sourceId, layout)
        };
        if (defaultPayload is null)
        {
            DrawOnlyClassifiedFeatures(layers, ClassBreakExpression.BuildMembership(classLayout));
        }

        style = StyleDefaults.BuildStyleDocument(layer, layers);
        AppendPictureMarkerMetadata(style, images);
        return true;
    }

    private static bool TryGetSymbolColor(JsonElement symbol, out StyleColor color)
    {
        color = default;

        if (TryGetSymbolStyle(symbol, out var style)
            && GeoServicesStyleMappings.IsNullFillStyle(style))
        {
            color = new StyleColor(0, 0, 0, 0);
            return true;
        }

        if (symbol.TryGetProperty("color", out var colorElement)
            && StyleJsonUtilities.TryParseGeoServicesColor(colorElement, out color))
        {
            return true;
        }

        color = new StyleColor(
            (byte)StyleDefaults.DefaultStrokeColor[0],
            (byte)StyleDefaults.DefaultStrokeColor[1],
            (byte)StyleDefaults.DefaultStrokeColor[2],
            (byte)StyleDefaults.DefaultStrokeColor[3]);
        return true;
    }

    private static Dictionary<string, object?>? TryBuildOutlinePaint(StyleLayerDescriptor layer, JsonElement symbol)
    {
        if (layer.GeometryType is GeometryType.LineString or GeometryType.MultiLineString)
        {
            return null;
        }

        if (!symbol.TryGetProperty("outline", out var outline) || outline.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!outline.TryGetProperty("color", out var colorElement)
            || !StyleJsonUtilities.TryParseGeoServicesColor(colorElement, out var color))
        {
            return null;
        }

        var widthPt = ClampLineWidth(TryGetNumber(outline, "width") ?? StyleDefaults.DefaultOutlineWidthPoints);
        var paint = new Dictionary<string, object?>
        {
            ["line-color"] = color.ToRgbaString(),
            ["line-width"] = StyleUnitConversions.PointsToPixels(widthPt)
        };

        if (TryGetLineDashArray(outline, out var dashArray))
        {
            paint["line-dasharray"] = dashArray;
        }

        return paint;
    }

    private static bool TryGetPictureMarkerPayload(JsonElement symbol, out PictureMarkerPayload payload)
    {
        payload = default;

        if (!TryGetSymbolType(symbol, out var type)
            || !string.Equals(type, "esriPMS", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? url = null;
        string? imageData = null;
        string? contentType = null;
        double? width = null;
        double? height = null;
        double? xOffset = null;
        double? yOffset = null;
        double? angle = null;

        if (symbol.TryGetProperty("url", out var urlElement) && urlElement.ValueKind == JsonValueKind.String)
        {
            url = urlElement.GetString();
        }

        if (symbol.TryGetProperty("imageData", out var imageElement) && imageElement.ValueKind == JsonValueKind.String)
        {
            imageData = imageElement.GetString();
        }

        if (symbol.TryGetProperty("contentType", out var contentElement) && contentElement.ValueKind == JsonValueKind.String)
        {
            contentType = contentElement.GetString();
        }

        if (TryGetNumber(symbol, "width") is { } widthValue)
        {
            width = widthValue;
        }

        if (TryGetNumber(symbol, "height") is { } heightValue)
        {
            height = heightValue;
        }

        if (TryGetNumber(symbol, "xoffset") is { } xOffsetValue)
        {
            xOffset = xOffsetValue;
        }

        if (TryGetNumber(symbol, "yoffset") is { } yOffsetValue)
        {
            yOffset = yOffsetValue;
        }

        if (TryGetNumber(symbol, "angle") is { } angleValue)
        {
            angle = angleValue;
        }

        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(imageData))
        {
            return false;
        }

        payload = new PictureMarkerPayload(url, imageData, contentType, width, height, xOffset, yOffset, angle);
        return true;
    }

    private static bool TryGetSymbolType(JsonElement symbol, out string? type)
    {
        type = null;

        if (symbol.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String)
        {
            type = typeElement.GetString();
            return !string.IsNullOrWhiteSpace(type);
        }

        return false;
    }

    private static string BuildPictureMarkerId(int layerId, int index)
        => $"layer-{layerId}-pms-{index}";

    private static void AppendPictureMarkerMetadata(
        Dictionary<string, object?> style,
        IEnumerable<PictureMarkerImage> images)
    {
        if (!style.TryGetValue("metadata", out var metadataObj) || metadataObj is not Dictionary<string, object?> metadata)
        {
            metadata = new Dictionary<string, object?>();
            style["metadata"] = metadata;
        }

        if (!metadata.TryGetValue(StyleMetadataKeys.Images, out var imagesObj)
            || imagesObj is not Dictionary<string, object?> imagesMap)
        {
            imagesMap = new Dictionary<string, object?>();
            metadata[StyleMetadataKeys.Images] = imagesMap;
        }

        foreach (var image in images)
        {
            var entry = new Dictionary<string, object?>();
            if (!string.IsNullOrWhiteSpace(image.Payload.Url))
            {
                entry["url"] = image.Payload.Url;
            }

            if (!string.IsNullOrWhiteSpace(image.Payload.ImageData))
            {
                entry["imageData"] = image.Payload.ImageData;
            }

            if (!string.IsNullOrWhiteSpace(image.Payload.ContentType))
            {
                entry["contentType"] = image.Payload.ContentType;
            }

            if (image.Payload.Width.HasValue)
            {
                entry["width"] = image.Payload.Width.Value;
            }

            if (image.Payload.Height.HasValue)
            {
                entry["height"] = image.Payload.Height.Value;
            }

            if (image.Payload.XOffset.HasValue)
            {
                entry["xoffset"] = image.Payload.XOffset.Value;
            }

            if (image.Payload.YOffset.HasValue)
            {
                entry["yoffset"] = image.Payload.YOffset.Value;
            }

            if (image.Payload.Angle.HasValue)
            {
                entry["angle"] = image.Payload.Angle.Value;
            }

            imagesMap[image.Id] = entry;
        }
    }

    private static bool TryGetUniformPictureMarkerLayout(
        IEnumerable<PictureMarkerPayload> payloads,
        out PictureMarkerLayout layout)
    {
        layout = default;

        var hasValue = false;
        var baselineSet = false;
        double baselineX = 0d;
        double baselineY = 0d;
        double baselineAngle = 0d;

        foreach (var payload in payloads)
        {
            var x = payload.XOffset ?? 0d;
            var y = payload.YOffset ?? 0d;
            var angle = payload.Angle ?? 0d;

            if (!baselineSet)
            {
                baselineSet = true;
                baselineX = x;
                baselineY = y;
                baselineAngle = angle;
                hasValue = Math.Abs(x) > OffsetEqualityEpsilon
                    || Math.Abs(y) > OffsetEqualityEpsilon
                    || Math.Abs(angle) > OffsetEqualityEpsilon;
                continue;
            }

            if (Math.Abs(x - baselineX) > OffsetEqualityEpsilon
                || Math.Abs(y - baselineY) > OffsetEqualityEpsilon
                || Math.Abs(angle - baselineAngle) > OffsetEqualityEpsilon)
            {
                return false;
            }
        }

        if (!baselineSet || !hasValue)
        {
            return false;
        }

        layout = new PictureMarkerLayout(baselineX, baselineY, baselineAngle);
        return true;
    }

    private static void ApplyPictureMarkerLayout(Dictionary<string, object?> layout, PictureMarkerLayout markerLayout)
    {
        if (Math.Abs(markerLayout.XOffset) > OffsetEqualityEpsilon || Math.Abs(markerLayout.YOffset) > OffsetEqualityEpsilon)
        {
            layout["icon-offset"] = new[] { markerLayout.XOffset, markerLayout.YOffset };
        }

        if (Math.Abs(markerLayout.Angle) > OffsetEqualityEpsilon)
        {
            layout["icon-rotate"] = markerLayout.Angle;
        }
    }

    private readonly record struct PictureMarkerPayload(
        string? Url,
        string? ImageData,
        string? ContentType,
        double? Width,
        double? Height,
        double? XOffset,
        double? YOffset,
        double? Angle);

    private readonly record struct PictureMarkerImage(string Id, PictureMarkerPayload Payload);

    private readonly record struct PictureMarkerLayout(double XOffset, double YOffset, double Angle);

    private static bool TryGetSymbolStyle(JsonElement symbol, out string? style)
    {
        style = null;

        if (symbol.TryGetProperty("style", out var styleElement) && styleElement.ValueKind == JsonValueKind.String)
        {
            style = styleElement.GetString();
            return !string.IsNullOrWhiteSpace(style);
        }

        return false;
    }

    private static bool TryGetLineDashArray(JsonElement symbol, out double[]? dashArray)
    {
        dashArray = null;

        if (!TryGetSymbolStyle(symbol, out var style))
        {
            return false;
        }

        return GeoServicesStyleMappings.TryGetLineDashArray(style, out dashArray);
    }

    private static bool TryGetFillOpacityOverride(JsonElement symbol, out double? fillOpacity)
    {
        fillOpacity = null;

        if (!TryGetSymbolStyle(symbol, out var style))
        {
            return false;
        }

        if (GeoServicesStyleMappings.IsNullFillStyle(style))
        {
            fillOpacity = 0d;
            return true;
        }

        return false;
    }

    private static double[]? GetUniformLineDashArray(IEnumerable<JsonElement> symbols)
    {
        string? baselineStyle = null;
        double[]? baselineDash = null;

        foreach (var symbol in symbols)
        {
            if (symbol.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!TryGetSymbolStyle(symbol, out var style))
            {
                if (baselineStyle != null)
                {
                    continue;
                }

                baselineStyle = GeoServicesStyleMappings.LineStyleSolid;
                continue;
            }

            if (baselineStyle == null)
            {
                baselineStyle = style;
                _ = GeoServicesStyleMappings.TryGetLineDashArray(style, out baselineDash);
                continue;
            }

            if (!string.Equals(style, baselineStyle, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return baselineDash;
    }

    private static double? TryGetNumber(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return StyleParsingHelpers.TryGetDouble(prop, out var value) ? value : null;
    }

    internal static string ConvertValueTokenAsString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Number when element.TryGetDouble(out var numberValue) =>
                EcmaScriptNumberFormatter.Format(numberValue),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => element.ToString() ?? string.Empty
        };
    }
}

internal sealed record StyleConversionResult(
    string MapLibreStyleJson,
    IReadOnlyList<UnsupportedSymbolizerInfo> Unsupported)
{
    public static implicit operator string(StyleConversionResult result) => result.MapLibreStyleJson;
}
