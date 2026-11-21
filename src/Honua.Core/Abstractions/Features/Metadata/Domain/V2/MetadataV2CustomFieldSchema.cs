// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Honua.Core.Features.Metadata.Domain.V2;

[JsonConverter(typeof(JsonStringEnumConverter<MetadataV2CustomFieldType>))]
public enum MetadataV2CustomFieldType
{
    [JsonStringEnumMemberName("text")]
    Text,
    [JsonStringEnumMemberName("number")]
    Number,
    [JsonStringEnumMemberName("boolean")]
    Boolean,
    [JsonStringEnumMemberName("date")]
    Date,
    [JsonStringEnumMemberName("enum")]
    Enum
}

public static class MetadataV2CustomFieldItemKinds
{
    public const string Dataset = "dataset";
    public const string Service = "service";
    public const string Catalog = "catalog";

    public static readonly FrozenSet<string> All = FrozenSet.ToFrozenSet(
        [Dataset, Service, Catalog],
        StringComparer.Ordinal);
}

public sealed record MetadataV2CustomFieldDefinition
{
    private IReadOnlyList<string>? _itemKinds;
    private IReadOnlyList<string>? _allowedValues;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("label")]
    public string? Label { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("type")]
    public MetadataV2CustomFieldType Type { get; init; } = MetadataV2CustomFieldType.Text;

    [JsonPropertyName("required")]
    public bool Required { get; init; }

    [JsonPropertyName("itemKinds")]
    public IReadOnlyList<string> ItemKinds
    {
        get => _itemKinds ?? [];
        init => _itemKinds = value;
    }

    [JsonPropertyName("allowedValues")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AllowedValues
    {
        get => _allowedValues;
        init => _allowedValues = value;
    }

    [JsonPropertyName("facetable")]
    public bool Facetable { get; init; } = true;

    public bool AppliesTo(string itemKind)
        => ItemKinds.Any(kind => string.Equals(kind, itemKind, StringComparison.Ordinal));
}

public static partial class MetadataV2CustomFieldValidator
{
    public const int MaxFieldsPerEnvironment = 64;
    public const int MaxTextValueLength = 4096;
    public const int MaxAllowedValues = 200;

    [GeneratedRegex("^[a-z][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldNamePattern();

    public static IReadOnlyList<string> ValidateSchemas(IReadOnlyList<MetadataV2CustomFieldDefinition> schemas)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        var errors = new List<string>();
        if (schemas.Count > MaxFieldsPerEnvironment)
        {
            errors.Add($"An environment may define at most {MaxFieldsPerEnvironment} custom metadata fields.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in schemas)
        {
            ValidateDefinition(errors, seen, field);
        }

        return errors;
    }

    public static IReadOnlyList<string> ValidateEditValues(
        string itemKind,
        IReadOnlyList<MetadataV2CustomFieldDefinition> schemas,
        IReadOnlyDictionary<string, JsonElement>? values)
        => ValidateValuesCore(itemKind, schemas, values, enforceRequired: true);

    public static void ValidateGraph(List<string> errors, MetadataV2Graph graph)
    {
        ArgumentNullException.ThrowIfNull(errors);
        ArgumentNullException.ThrowIfNull(graph);

        errors.AddRange(ValidateSchemas(graph.CustomFieldSchemas));
        if (graph.CustomFieldSchemas.Count == 0)
        {
            return;
        }

        AddItemErrors(errors, "catalog", MetadataV2CustomFieldItemKinds.Catalog, graph.CustomFieldSchemas, graph.Metadata.CustomFields);
        foreach (var resource in graph.Resources)
        {
            AddItemErrors(errors, $"resource '{resource.Metadata.Id}'", MetadataV2CustomFieldItemKinds.Dataset,
                graph.CustomFieldSchemas, resource.Metadata.CustomFields);
        }

        foreach (var service in graph.Services)
        {
            AddItemErrors(errors, $"service '{service.Metadata.Id}'", MetadataV2CustomFieldItemKinds.Service,
                graph.CustomFieldSchemas, service.Metadata.CustomFields);
        }
    }

    public static string? FormatFacetValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null
    };

    private static void AddItemErrors(
        List<string> errors,
        string label,
        string itemKind,
        IReadOnlyList<MetadataV2CustomFieldDefinition> schemas,
        IReadOnlyDictionary<string, JsonElement> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        foreach (var error in ValidateValuesCore(itemKind, schemas, values, enforceRequired: false))
        {
            errors.Add($"{label}: {error}");
        }
    }

    private static List<string> ValidateValuesCore(
        string itemKind,
        IReadOnlyList<MetadataV2CustomFieldDefinition> schemas,
        IReadOnlyDictionary<string, JsonElement>? values,
        bool enforceRequired)
    {
        var errors = new List<string>();
        var applicable = schemas
            .Where(field => field.AppliesTo(itemKind))
            .ToDictionary(field => field.Name, StringComparer.Ordinal);
        var entries = values ?? new Dictionary<string, JsonElement>();

        foreach (var (name, value) in entries)
        {
            if (!applicable.TryGetValue(name, out var definition))
            {
                errors.Add($"Custom field '{name}' is not defined for '{itemKind}' items.");
                continue;
            }

            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            if (ValidateValueType(definition, value) is { } typeError)
            {
                errors.Add(typeError);
            }
        }

        if (!enforceRequired)
        {
            return errors;
        }

        foreach (var definition in applicable.Values.Where(static field => field.Required))
        {
            if (!entries.TryGetValue(definition.Name, out var value) || IsMissingValue(value))
            {
                errors.Add($"Required custom field '{definition.Name}' must be supplied.");
            }
        }

        return errors;
    }

    private static void ValidateDefinition(
        List<string> errors,
        HashSet<string> seen,
        MetadataV2CustomFieldDefinition? field)
    {
        if (field is null)
        {
            errors.Add("Custom metadata field definition must not be null.");
            return;
        }

        if (string.IsNullOrWhiteSpace(field.Name) || !FieldNamePattern().IsMatch(field.Name))
        {
            errors.Add($"Custom metadata field name '{field.Name}' must match ^[a-z][a-z0-9_-]{{0,63}}$.");
        }
        else if (!seen.Add(field.Name))
        {
            errors.Add($"Duplicate custom metadata field '{field.Name}'.");
        }

        if (field.ItemKinds.Count == 0 || field.ItemKinds.Any(kind => !MetadataV2CustomFieldItemKinds.All.Contains(kind)))
        {
            errors.Add($"Custom metadata field '{field.Name}' must specify one or more item kinds from dataset, service, catalog.");
        }

        if (field.Type == MetadataV2CustomFieldType.Enum)
        {
            if (field.AllowedValues is null || field.AllowedValues.Count == 0 || field.AllowedValues.Count > MaxAllowedValues ||
                field.AllowedValues.Any(string.IsNullOrWhiteSpace))
            {
                errors.Add($"Enum custom metadata field '{field.Name}' requires 1 to {MaxAllowedValues} nonempty allowedValues.");
            }
        }
        else if (field.AllowedValues is { Count: > 0 })
        {
            errors.Add($"Custom metadata field '{field.Name}' may only set allowedValues when type is enum.");
        }
    }

    private static string? ValidateValueType(MetadataV2CustomFieldDefinition definition, JsonElement value) =>
        definition.Type switch
        {
            MetadataV2CustomFieldType.Text => ValidateText(definition.Name, value),
            MetadataV2CustomFieldType.Number => ValidateNumber(definition.Name, value),
            MetadataV2CustomFieldType.Boolean => value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? null : $"Custom field '{definition.Name}' must be a boolean.",
            MetadataV2CustomFieldType.Date => ValidateDate(definition.Name, value),
            MetadataV2CustomFieldType.Enum => ValidateEnum(definition, value),
            _ => $"Custom field '{definition.Name}' has an unsupported type."
        };

    private static string? ValidateText(string name, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return $"Custom field '{name}' must be a string.";
        }

        var text = value.GetString() ?? string.Empty;
        if (text.Length > MaxTextValueLength || text.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t')))
        {
            return $"Custom field '{name}' exceeds {MaxTextValueLength} characters or contains invalid control characters.";
        }

        return null;
    }

    private static string? ValidateNumber(string name, JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? null
            : $"Custom field '{name}' must be a finite number.";

    private static string? ValidateDate(string name, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return $"Custom field '{name}' must be an ISO 8601 date or timestamp string.";
        }

        var text = value.GetString();
        var valid = !string.IsNullOrWhiteSpace(text) && (
            DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _));
        return valid ? null : $"Custom field '{name}' must be an ISO 8601 date (YYYY-MM-DD) or timestamp.";
    }

    private static string? ValidateEnum(MetadataV2CustomFieldDefinition definition, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return $"Custom field '{definition.Name}' must be one of the allowed enum strings.";
        }

        var text = value.GetString();
        return definition.AllowedValues?.Contains(text, StringComparer.Ordinal) == true
            ? null
            : $"Custom field '{definition.Name}' value '{text}' is not in allowedValues.";
    }

    private static bool IsMissingValue(JsonElement value)
        => value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()));
}
