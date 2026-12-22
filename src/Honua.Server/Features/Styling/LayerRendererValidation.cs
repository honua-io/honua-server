// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Styling;

// A drawingInfo saved as a layer's style must be one the layer can draw. Converting it would
// otherwise replace an unknown renderer type with the default style, keep a renderer keyed on a
// field the layer does not have, or draw a symbol made for another geometry, and report success.
internal static class LayerRendererValidation
{
    private static readonly string[] SupportedRendererTypes = ["simple", "uniqueValue", "classBreaks"];

    // The reason the layer cannot draw the renderer, or null when it can.
    public static string? FindProblem(JsonElement drawingInfo, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (drawingInfo.ValueKind != JsonValueKind.Object
            || !drawingInfo.TryGetProperty("renderer", out var renderer)
            || renderer.ValueKind != JsonValueKind.Object
            || !renderer.TryGetProperty("type", out var typeElement)
            || typeElement.ValueKind != JsonValueKind.String
            || typeElement.GetString() is not { } rendererType)
        {
            return null;
        }

        if (!SupportedRendererTypes.Contains(rendererType, StringComparer.Ordinal))
        {
            return $"drawingInfo.renderer.type '{rendererType}' is not supported. Use 'simple', 'uniqueValue' or 'classBreaks', or submit a MapLibre style.";
        }

        return FindUnknownField(new RendererOnLayer(renderer, rendererType, resource))
            ?? FindGeometryMismatch(drawingInfo, resource);
    }

    private sealed record RendererOnLayer(JsonElement Renderer, string RendererType, MetadataV2Object Resource);

    private static string? FindUnknownField(RendererOnLayer candidate)
    {
        var (renderer, rendererType, resource) = candidate;
        if (rendererType == "simple" || resource.SchemaFields.Count == 0)
        {
            return null;
        }

        var propertiesToCheck = rendererType == "uniqueValue"
            ? new[] { "field1", "field2", "field3" }
            : new[] { "field", "normalizationField" };

        foreach (var fieldProperty in propertiesToCheck)
        {
            if (FindUnknownFieldProperty(renderer, fieldProperty, resource) is { } problem)
            {
                return problem;
            }
        }

        return null;
    }

    private static string? FindUnknownFieldProperty(JsonElement renderer, string fieldProperty, MetadataV2Object resource)
    {
        if (!renderer.TryGetProperty(fieldProperty, out var fieldElement)
            || fieldElement.ValueKind != JsonValueKind.String
            || fieldElement.GetString() is not { Length: > 0 } fieldName
            || resource.SchemaFields.Any(field => string.Equals(field.Name, fieldName, StringComparison.Ordinal)))
        {
            return null;
        }

        var declared = resource.SchemaFields
            .FirstOrDefault(field => string.Equals(field.Name, fieldName, StringComparison.OrdinalIgnoreCase));
        return declared is null
            ? $"drawingInfo.renderer.{fieldProperty} '{fieldName}' is not a field of this layer."
            : $"drawingInfo.renderer.{fieldProperty} '{fieldName}' is not a field of this layer; the field is named '{declared.Name}'.";
    }

    private static string? FindGeometryMismatch(JsonElement drawingInfo, MetadataV2Object resource)
    {
        var layerGeometry = resource.ReadGeometryType();
        if (!StandaloneStyleDescriptor.TryInferConsistentGeometryType(drawingInfo, out var symbolGeometry, out _, out var inconsistency))
        {
            return inconsistency ?? "The renderer is invalid.";
        }

        return layerGeometry is MetadataV2GeometryType.None
            || symbolGeometry is MetadataV2GeometryType.None
            || UsesSameGeometryFamily(layerGeometry, symbolGeometry)
                ? null
                : $"The renderer symbolizes {symbolGeometry}, but the layer uses {layerGeometry}. Submit a renderer for the layer's geometry type.";
    }

    private static bool UsesSameGeometryFamily(
        MetadataV2GeometryType resourceGeometryType,
        MetadataV2GeometryType rendererGeometryType)
        => resourceGeometryType switch
        {
            MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint =>
                rendererGeometryType is MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint,
            MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString =>
                rendererGeometryType is MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString,
            MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon =>
                rendererGeometryType is MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon,
            _ => resourceGeometryType == rendererGeometryType
        };
}
