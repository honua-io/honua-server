// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Validation.Abstractions;

namespace Honua.Infrastructure.Validation;

internal readonly record struct LayerDefEntry(string? Where, string? OutFields);

internal readonly record struct LayerDefsParseResult(Dictionary<int, LayerDefEntry> Definitions, string? Error);

internal static class LayerDefsParser
{
    private const string InvalidLayerDefsJsonMessage = "layerDefs contains invalid JSON.";

    public static bool TryParse(
        string? layerDefsValue,
        ICommonQueryValidator queryValidator,
        out Dictionary<int, string?> layerDefs,
        out string? error)
    {
        layerDefs = new Dictionary<int, string?>();
        var parsed = ParseDefinitions(layerDefsValue, queryValidator);
        error = parsed.Error;
        if (error is not null)
        {
            return false;
        }

        foreach (var pair in parsed.Definitions)
        {
            layerDefs[pair.Key] = pair.Value.Where;
        }

        return true;
    }

    public static LayerDefsParseResult ParseDefinitions(
        string? layerDefsValue,
        ICommonQueryValidator queryValidator)
    {
        var layerDefs = new Dictionary<int, LayerDefEntry>();
        if (string.IsNullOrWhiteSpace(layerDefsValue))
        {
            return new LayerDefsParseResult(layerDefs, null);
        }

        var trimmed = layerDefsValue.Trim();
        var ok = trimmed.StartsWith('{')
            ? TryParseJson(trimmed, queryValidator, layerDefs, out var error)
            : trimmed.StartsWith('[')
                ? TryParseJsonArray(trimmed, queryValidator, layerDefs, out error)
                : TryParsePairs(trimmed, queryValidator, layerDefs, out error);
        return ok
            ? new LayerDefsParseResult(layerDefs, null)
            : new LayerDefsParseResult(layerDefs, error);
    }

    private static bool TryParseJsonArray(
        string layerDefsValue,
        ICommonQueryValidator queryValidator,
        Dictionary<int, LayerDefEntry> layerDefs,
        out string? error)
    {
        error = null;

        try
        {
            using var document = JsonDocument.Parse(layerDefsValue);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "layerDefs must be a JSON array.";
                return false;
            }

            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    error = "layerDefs array entries must be JSON objects with a layerId.";
                    return false;
                }

                if (!element.TryGetProperty("layerId", out var layerIdElement))
                {
                    error = "layerDefs array entries must include a 'layerId'.";
                    return false;
                }

                int layerId;
                if (layerIdElement.ValueKind == JsonValueKind.Number)
                {
                    if (!layerIdElement.TryGetInt32(out layerId))
                    {
                        error = $"Invalid layer id '{layerIdElement.GetRawText()}' in layerDefs.";
                        return false;
                    }
                }
                else if (layerIdElement.ValueKind == JsonValueKind.String &&
                         int.TryParse(layerIdElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out layerId))
                {
                    // Parsed string-form layer id.
                }
                else
                {
                    error = $"Invalid layer id '{layerIdElement.GetRawText()}' in layerDefs.";
                    return false;
                }

                string? where = null;
                if (element.TryGetProperty("where", out var whereElement))
                {
                    if (whereElement.ValueKind == JsonValueKind.String)
                    {
                        where = whereElement.GetString();
                    }
                    else if (whereElement.ValueKind != JsonValueKind.Null)
                    {
                        error = $"Invalid layerDefs where value for layer '{layerId}'. Expected a string.";
                        return false;
                    }
                }

                if (!ValidateWhere(where, queryValidator, out error))
                {
                    return false;
                }

                var (outFields, outFieldsError) = ReadOutFields(element, layerId);
                if (outFieldsError is not null)
                {
                    error = outFieldsError;
                    return false;
                }

                layerDefs[layerId] = new LayerDefEntry(
                    string.IsNullOrWhiteSpace(where) ? null : where,
                    string.IsNullOrWhiteSpace(outFields) ? null : outFields);
            }

            return true;
        }
        catch (JsonException)
        {
            error = InvalidLayerDefsJsonMessage;
            return false;
        }
    }

    private static (string? OutFields, string? Error) ReadOutFields(JsonElement element, int layerId)
    {
        if (!element.TryGetProperty("outFields", out var outFieldsElement) ||
            outFieldsElement.ValueKind == JsonValueKind.Null)
        {
            return (null, null);
        }

        if (outFieldsElement.ValueKind == JsonValueKind.String)
        {
            return (outFieldsElement.GetString(), null);
        }

        if (outFieldsElement.ValueKind != JsonValueKind.Array)
        {
            return (null, $"Invalid layerDefs outFields value for layer '{layerId}'. Expected a string or string array.");
        }

        var names = new List<string>();
        foreach (var item in outFieldsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return (null, $"Invalid layerDefs outFields value for layer '{layerId}'. Expected a string or string array.");
            }

            var name = item.GetString();
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name.Trim());
            }
        }

        return (names.Count == 0 ? null : string.Join(',', names), null);
    }

    private static bool TryParseJson(
        string layerDefsValue,
        ICommonQueryValidator queryValidator,
        Dictionary<int, LayerDefEntry> layerDefs,
        out string? error)
    {
        error = null;

        try
        {
            using var document = JsonDocument.Parse(layerDefsValue);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "layerDefs must be a JSON object.";
                return false;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!int.TryParse(property.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId))
                {
                    error = $"Invalid layer id '{property.Name}' in layerDefs.";
                    return false;
                }

                string? where;
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    where = property.Value.GetString();
                }
                else if (property.Value.ValueKind == JsonValueKind.Null)
                {
                    where = null;
                }
                else
                {
                    error = $"Invalid layerDefs value for layer '{property.Name}'. Expected a string.";
                    return false;
                }

                if (!ValidateWhere(where, queryValidator, out error))
                {
                    return false;
                }

                layerDefs[layerId] = new LayerDefEntry(string.IsNullOrWhiteSpace(where) ? null : where, null);
            }

            return true;
        }
        catch (JsonException)
        {
            error = InvalidLayerDefsJsonMessage;
            return false;
        }
    }

    private static bool TryParsePairs(
        string layerDefsValue,
        ICommonQueryValidator queryValidator,
        Dictionary<int, LayerDefEntry> layerDefs,
        out string? error)
    {
        error = null;

        var pairs = layerDefsValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var pair in pairs)
        {
            var separatorIndex = pair.IndexOf(':');
            if (separatorIndex <= 0)
            {
                error = "layerDefs must use the format: layerId:where;layerId:where";
                return false;
            }

            var idPart = pair[..separatorIndex].Trim();
            var where = separatorIndex == pair.Length - 1
                ? string.Empty
                : pair[(separatorIndex + 1)..].Trim();

            if (!int.TryParse(idPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId))
            {
                error = $"Invalid layer id '{idPart}' in layerDefs.";
                return false;
            }

            if (!ValidateWhere(where, queryValidator, out error))
            {
                return false;
            }

            layerDefs[layerId] = new LayerDefEntry(string.IsNullOrWhiteSpace(where) ? null : where, null);
        }

        return true;
    }

    private static bool ValidateWhere(string? where, ICommonQueryValidator queryValidator, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(where))
        {
            return true;
        }

        var validation = queryValidator.ValidateWhereClause(where);
        if (validation.IsValid)
        {
            return true;
        }

        error = validation.ErrorMessage ?? "Invalid layerDefs where clause.";
        return false;
    }
}
