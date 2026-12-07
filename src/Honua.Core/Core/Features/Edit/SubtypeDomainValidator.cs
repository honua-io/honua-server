// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Edit;

// A subtype's field override replaces the field's own domain for rows of that subtype.
public static class SubtypeDomainValidator
{
    // A partial update must already be merged with the stored row so the row's subtype is known.
    public static string? Validate(MetadataV2Object resource, IReadOnlyDictionary<string, object?> attributes)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(attributes);
        if (resource.Subtypes is not { SubtypeField.Length: > 0, Subtypes.Count: > 0 } subtypes ||
            ReadAttribute(attributes, subtypes.SubtypeField) is not { } code)
        {
            return null;
        }

        var subtype = FindSubtype(subtypes, code);
        if (subtype is null)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Field '{subtypes.SubtypeField}' value '{code}' is not a declared subtype code.");
        }

        var fields = CompiledResourceFieldIndex.For(resource).FieldsByName;
        foreach (var (fieldName, fieldOverride) in subtype.FieldOverrides)
        {
            if (fieldOverride.Domain is { } domain &&
                fields.TryGetValue(fieldName, out var field) &&
                FeatureAttributeValidator.ValidateAgainstOverrideDomain(field, domain, ReadAttribute(attributes, fieldName)) is { } error)
            {
                return $"{error} Subtype '{subtype.Name}' restricts this field.";
            }
        }

        return null;
    }

    public static IReadOnlySet<string> FieldsWithSubtypeDomain(MetadataV2Object resource, IReadOnlyDictionary<string, object?> attributes)
    {
        if (resource.Subtypes is not { SubtypeField.Length: > 0, Subtypes.Count: > 0 } subtypes ||
            ReadAttribute(attributes, subtypes.SubtypeField) is not { } code ||
            FindSubtype(subtypes, code) is not { } subtype)
        {
            return FrozenSet<string>.Empty;
        }

        return subtype.FieldOverrides
            .Where(pair => pair.Value.Domain is not null)
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static MetadataV2Subtype? FindSubtype(MetadataV2Subtypes subtypes, object code)
        => subtypes.Subtypes.FirstOrDefault(candidate => CodeMatches(code, candidate.Code));

    // Integer codes compare exactly; large BigInteger codes would collide as doubles.
    private static bool CodeMatches(object code, JsonElement declared)
        => declared.ValueKind == JsonValueKind.Number && declared.TryGetInt64(out var declaredInteger) && TryReadInteger(code, out var integer)
            ? integer == declaredInteger
            : ContingentValueValidator.JsonElementMatches(code, declared);

    private static bool TryReadInteger(object value, out long integer)
    {
        switch (value)
        {
            case long or int or short or byte or sbyte or ushort or uint:
                integer = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                return true;
            case decimal number when number == decimal.Truncate(number) && number is >= long.MinValue and <= long.MaxValue:
                integer = (long)number;
                return true;
            case string text:
                return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer);
            case JsonElement { ValueKind: JsonValueKind.Number } element:
                return element.TryGetInt64(out integer);
            default:
                integer = 0;
                return false;
        }
    }

    private static object? ReadAttribute(IReadOnlyDictionary<string, object?> attributes, string name)
    {
        if (attributes.TryGetValue(name, out var value))
        {
            return value;
        }

        return attributes.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
    }
}
