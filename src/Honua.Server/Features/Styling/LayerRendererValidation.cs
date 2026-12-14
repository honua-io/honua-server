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

    public static bool TryValidate(JsonElement drawingInfo, MetadataV2Object resource, out string error)
    {
        ArgumentNullException.ThrowIfNull(resource);
        error = string.Empty;
        if (drawingInfo.ValueKind != JsonValueKind.Object
            || !drawingInfo.TryGetProperty("renderer", out var renderer)
            || renderer.ValueKind != JsonValueKind.Object
            || !renderer.TryGetProperty("type", out var typeElement)
            || typeElement.ValueKind != JsonValueKind.String
            || typeElement.GetString() is not { } rendererType)
        {
            return true;
        }

        if (!SupportedRendererTypes.Contains(rendererType, StringComparer.Ordinal))
        {
            error = $"drawingInfo.renderer.type '{rendererType}' is not supported. Use 'simple', 'uniqueValue' or 'classBreaks', or submit a MapLibre style.";
            return false;
        }

        return TryValidateField(renderer, rendererType, resource, out error)
            && TryValidateGeometry(drawingInfo, resource, out error);
    }

    private static bool TryValidateField(JsonElement renderer, string rendererType, MetadataV2Object resource, out string error)
    {
        error = string.Empty;
        var fieldProperty = rendererType == "uniqueValue" ? "field1" : "field";
        if (rendererType == "simple"
            || resource.SchemaFields.Count == 0
            || !renderer.TryGetProperty(fieldProperty, out var fieldElement)
            || fieldElement.ValueKind != JsonValueKind.String
            || fieldElement.GetString() is not { Length: > 0 } fieldName
            || resource.SchemaFields.Any(field => string.Equals(field.Name, fieldName, StringComparison.Ordinal)))
        {
            return true;
        }

        var declared = resource.SchemaFields
            .FirstOrDefault(field => string.Equals(field.Name, fieldName, StringComparison.OrdinalIgnoreCase));
        error = declared is null
            ? $"drawingInfo.renderer.{fieldProperty} '{fieldName}' is not a field of this layer."
            : $"drawingInfo.renderer.{fieldProperty} '{fieldName}' is not a field of this layer; the field is named '{declared.Name}'.";
        return false;
    }

    private static bool TryValidateGeometry(JsonElement drawingInfo, MetadataV2Object resource, out string error)
    {
        error = string.Empty;
        var layerGeometry = resource.ReadGeometryType();
        if (!StandaloneStyleDescriptor.TryInferConsistentGeometryType(drawingInfo, out var symbolGeometry, out _, out var inconsistency))
        {
            error = inconsistency ?? "The renderer is invalid.";
            return false;
        }

        if (layerGeometry is MetadataV2GeometryType.None
            || symbolGeometry is MetadataV2GeometryType.None
            || UsesSameGeometryFamily(layerGeometry, symbolGeometry))
        {
            return true;
        }

        error = $"The renderer symbolizes {symbolGeometry}, but the layer uses {layerGeometry}. Submit a renderer for the layer's geometry type.";
        return false;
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
