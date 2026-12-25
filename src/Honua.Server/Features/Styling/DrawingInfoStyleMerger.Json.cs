// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.Styling.Domain;
using GeometryType = Honua.Core.Features.Metadata.Domain.V2.MetadataV2GeometryType;

namespace Honua.Server.Features.Styling;

internal static partial class DrawingInfoStyleMerger
{
    private static bool HasRendererOrTransparencyChanged(
        string existingJson,
        JsonElement submittedDrawingInfo,
        StyleLayerDescriptor layer)
    {
        if (submittedDrawingInfo.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        var servedJson = MapLibreToGeoServicesConverter.Convert(existingJson, layer);
        using var servedDoc = JsonDocument.Parse(servedJson);
        var served = servedDoc.RootElement;

        if (!submittedDrawingInfo.TryGetProperty("renderer", out var submittedRenderer)
            || !served.TryGetProperty("renderer", out var servedRenderer)
            || !JsonElementsEqual(submittedRenderer, servedRenderer))
        {
            return true;
        }

        var submittedTransparency = ReadTransparency(submittedDrawingInfo);
        var servedTransparency = ReadTransparency(served);
        return Math.Abs(submittedTransparency - servedTransparency) > TransparencyEpsilon;
    }

    private static double ReadTransparency(JsonElement drawingInfo)
        => drawingInfo.ValueKind == JsonValueKind.Object
            && drawingInfo.TryGetProperty("transparency", out var value)
            && StyleParsingHelpers.TryGetDouble(value, out var parsed)
                ? parsed
                : 0d;

    private static bool JsonElementsEqual(JsonElement left, JsonElement right)
    {
        if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
        {
            return left.TryGetDouble(out var l) && right.TryGetDouble(out var r)
                && Math.Abs(l - r) <= NumericEpsilon;
        }

        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        return left.ValueKind switch
        {
            JsonValueKind.Object => JsonObjectsEqual(left, right),
            JsonValueKind.Array => JsonArraysEqual(left, right),
            JsonValueKind.String => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => true,
            _ => string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal),
        };
    }

    private static bool JsonObjectsEqual(JsonElement left, JsonElement right)
    {
        var leftCount = 0;
        foreach (var prop in left.EnumerateObject())
        {
            leftCount++;
            if (!right.TryGetProperty(prop.Name, out var rightValue) || !JsonElementsEqual(prop.Value, rightValue))
            {
                return false;
            }
        }

        var rightCount = 0;
        foreach (var _ in right.EnumerateObject())
        {
            rightCount++;
        }

        return leftCount == rightCount;
    }

    private static bool JsonArraysEqual(JsonElement left, JsonElement right)
    {
        using var leftEnum = left.EnumerateArray();
        using var rightEnum = right.EnumerateArray();
        while (true)
        {
            var leftNext = leftEnum.MoveNext();
            var rightNext = rightEnum.MoveNext();
            if (leftNext != rightNext)
            {
                return false;
            }

            if (!leftNext)
            {
                return true;
            }

            if (!JsonElementsEqual(leftEnum.Current, rightEnum.Current))
            {
                return false;
            }
        }
    }

    private static void CopyProperties(JsonObject? source, JsonObject target)
    {
        if (source is null)
        {
            return;
        }

        foreach (var pair in source)
        {
            target[pair.Key] = pair.Value?.DeepClone();
        }
    }

    private static void SetOrRemoveObject(JsonObject parent, string key, JsonObject value)
    {
        if (value.Count > 0)
        {
            parent[key] = value;
        }
        else
        {
            parent.Remove(key);
        }
    }

    private static void ApplySourceBinding(JsonObject layer, string? source, string? sourceLayer)
    {
        if (!string.IsNullOrEmpty(source))
        {
            layer["source"] = source;
        }

        if (!string.IsNullOrEmpty(sourceLayer))
        {
            layer["source-layer"] = sourceLayer;
        }
    }

    private static void RemoveKeys(JsonObject target, string[]? keys)
    {
        if (keys is null)
        {
            return;
        }

        foreach (var key in keys)
        {
            target.Remove(key);
        }
    }

    private static bool IsPolygonGeometry(GeometryType geometryType)
        => geometryType is GeometryType.Polygon or GeometryType.MultiPolygon or GeometryType.GeometryCollection;

    private static string? GetString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool TryParseStyleObject(string json, out JsonObject root)
    {
        root = null!;
        try
        {
            if (JsonNode.Parse(json) is JsonObject obj)
            {
                root = obj;
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static DrawingInfoStyleMergeResult WarningResult(string mapLibreJson, string code, string guidance)
        => new(
            mapLibreJson,
            [
                new UnsupportedSymbolizerInfo
                {
                    Code = code,
                    SymbolizerType = "style-merge",
                    Guidance = guidance,
                }
            ]);
}
