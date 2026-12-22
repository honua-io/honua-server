// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Edit;

// CarriedOver holds the stored values the written row keeps, masked ones included; a replaced row keeps few or none.
public readonly record struct AttributeUpdate(
    IReadOnlyDictionary<string, object?> Submitted,
    IReadOnlyDictionary<string, object?> CarriedOver);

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

    // A partial update that omits the subtype field keeps the subtype of the row it updates.
    public static IReadOnlySet<string> FieldsWithSubtypeDomain(MetadataV2Object resource, AttributeUpdate update)
        => resource.Subtypes is { SubtypeField.Length: > 0 } subtypes &&
           !update.Submitted.Keys.Contains(subtypes.SubtypeField, StringComparer.OrdinalIgnoreCase)
            ? FieldsWithSubtypeDomain(resource, update.CarriedOver)
            : FieldsWithSubtypeDomain(resource, update.Submitted);

    // The fields whose domain cannot be judged yet, because an update omits the subtype field and its row is not loaded.
    public static IReadOnlySet<string> FieldsAwaitingStoredSubtype(MetadataV2Object resource, IReadOnlyDictionary<string, object?> submitted)
        => resource.Subtypes is not { SubtypeField.Length: > 0 } subtypes ||
           submitted.Keys.Contains(subtypes.SubtypeField, StringComparer.OrdinalIgnoreCase)
            ? FrozenSet<string>.Empty
            : FieldsAnySubtypeRestricts(subtypes);

    // The submitted fields whose domain can change when a calculation changes the row's subtype.
    public static IEnumerable<string> FieldsRejudgedAfter(
        MetadataV2Object resource, IReadOnlyCollection<string> calculated, IReadOnlyDictionary<string, object?> submitted)
        => resource.Subtypes is { SubtypeField.Length: > 0 } subtypes &&
           calculated.Contains(subtypes.SubtypeField, StringComparer.OrdinalIgnoreCase)
            ? submitted.Keys.Where(FieldsAnySubtypeRestricts(subtypes).Contains)
            : [];

    private static HashSet<string> FieldsAnySubtypeRestricts(MetadataV2Subtypes subtypes)
        => subtypes.Subtypes
            .SelectMany(static subtype => subtype.FieldOverrides)
            .Where(static pair => pair.Value.Domain is not null)
            .Select(static pair => pair.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static MetadataV2Subtype? FindSubtype(MetadataV2Subtypes subtypes, object code)
        => subtypes.Subtypes.FirstOrDefault(candidate => CodeMatches(code, candidate.Code));

    // Integer codes compare exactly; large BigInteger codes would collide as doubles.
    private static bool CodeMatches(object code, JsonElement declared)
        => declared.ValueKind == JsonValueKind.Number && declared.TryGetInt64(out var declaredInteger) && ReadInteger(code) is { } integer
            ? integer == declaredInteger
            : ContingentValueValidator.JsonElementMatches(code, declared);

    private static long? ReadInteger(object value) => value switch
    {
        long or int or short or byte or sbyte or ushort or uint => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        decimal number when number == decimal.Truncate(number) && number is >= long.MinValue and <= long.MaxValue => (long)number,
        string text when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt64(out var parsed) => parsed,
        _ => null,
    };

    private static object? ReadAttribute(IReadOnlyDictionary<string, object?> attributes, string name)
    {
        if (attributes.TryGetValue(name, out var value))
        {
            return value;
        }

        return attributes.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
    }
}
