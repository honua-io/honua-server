// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Styling.Domain;

namespace Honua.Server.Features.Styling;

internal static class GeoServicesRendererOptionWarnings
{
    public static void RecordForUniqueValue(
        JsonElement renderer,
        List<UnsupportedSymbolizerInfo> unsupported)
    {
        var extraFields = new List<string>();
        foreach (var key in (string[])["field2", "field3"])
        {
            if (HasNonEmptyStringProperty(renderer, key))
            {
                extraFields.Add(key);
            }
        }

        if (extraFields.Count > 0)
        {
            var delimiterNote = HasNonEmptyStringProperty(renderer, "fieldDelimiter")
                ? " and 'fieldDelimiter'"
                : string.Empty;
            unsupported.Add(new UnsupportedSymbolizerInfo
            {
                Code = StyleErrorCodes.RendererTypeUnsupported,
                SymbolizerType = "uniqueValue",
                Guidance = $"Multi-field uniqueValue properties ({string.Join(", ", extraFields)}{delimiterNote}) are not converted to MapLibre; only the primary field was used."
            });
        }

        RecordVisualVariables(renderer, "uniqueValue", unsupported);
    }

    public static void RecordForClassBreaks(
        JsonElement renderer,
        List<UnsupportedSymbolizerInfo> unsupported)
    {
        var normalizationProps = new List<string>();
        if (HasNonEmptyStringProperty(renderer, "normalizationField"))
        {
            normalizationProps.Add("normalizationField");
        }

        if (renderer.TryGetProperty("normalizationType", out var normType)
            && normType.ValueKind == JsonValueKind.String
            && normType.GetString() is { Length: > 0 } normTypeValue
            && !string.Equals(normTypeValue, "none", StringComparison.OrdinalIgnoreCase))
        {
            normalizationProps.Add("normalizationType");
        }

        if (normalizationProps.Count > 0)
        {
            unsupported.Add(new UnsupportedSymbolizerInfo
            {
                Code = StyleErrorCodes.RendererTypeUnsupported,
                SymbolizerType = "classBreaks",
                Guidance = $"Class break normalization ({string.Join(", ", normalizationProps)}) is not converted to MapLibre; raw field values were used."
            });
        }

        RecordVisualVariables(renderer, "classBreaks", unsupported);
    }

    public static void RecordVisualVariables(
        JsonElement renderer,
        string rendererType,
        List<UnsupportedSymbolizerInfo> unsupported)
    {
        if (renderer.TryGetProperty("visualVariables", out var visualVariables)
            && visualVariables.ValueKind == JsonValueKind.Array
            && visualVariables.GetArrayLength() > 0)
        {
            unsupported.Add(new UnsupportedSymbolizerInfo
            {
                Code = StyleErrorCodes.RendererTypeUnsupported,
                SymbolizerType = rendererType,
                Guidance = $"'{rendererType}' renderer 'visualVariables' are not converted to MapLibre and were omitted."
            });
        }
    }

    private static bool HasNonEmptyStringProperty(JsonElement obj, string propertyName)
        => obj.TryGetProperty(propertyName, out var element)
            && element.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(element.GetString());
}
