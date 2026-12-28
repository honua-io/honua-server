// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Edit;

// CarriedOver holds the stored values the written row keeps; a replaced row keeps few or none.
// Masked values stay out, and a schema-hidden subtype is ignored, so the answer never depends on a subtype the caller may not know.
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

        return ValidateFallbackFieldDomains(new FallbackDomainContext(subtypes, subtype), fields, attributes);
    }

    private readonly record struct FallbackDomainContext(
        MetadataV2Subtypes Subtypes,
        MetadataV2Subtype CurrentSubtype);

    private static string? ValidateFallbackFieldDomains(
        FallbackDomainContext context,
        FrozenDictionary<string, MetadataV2Field> fields,
        IReadOnlyDictionary<string, object?> attributes)
    {
        HashSet<string>? checkedFields = null;
        foreach (var candidate in context.Subtypes.Subtypes)
        {
            if (ReferenceEquals(candidate, context.CurrentSubtype))
            {
                continue;
            }

            foreach (var (fieldName, fieldOverride) in candidate.FieldOverrides)
            {
                if (fieldOverride.Domain is null ||
                    (context.CurrentSubtype.FieldOverrides.TryGetValue(fieldName, out var current) && current.Domain is not null) ||
                    !(checkedFields ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(fieldName) ||
                    !fields.TryGetValue(fieldName, out var field) ||
                    field.Domain is not { } fieldDomain)
                {
                    continue;
                }

                if (FeatureAttributeValidator.ValidateAgainstOverrideDomain(field, fieldDomain, ReadAttribute(attributes, fieldName)) is { } error)
                {
                    return error;
                }
            }
        }

        return null;
    }

    public static IReadOnlySet<string> FieldsWithSubtypeDomain(MetadataV2Object resource, IReadOnlyDictionary<string, object?> attributes)
        => FieldsWithSubtypeDomain(resource, attributes, AttributeMutationOperation.Update);

    public static IReadOnlySet<string> FieldsWithSubtypeDomain(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?> attributes,
        AttributeMutationOperation operation)
    {
        if (resource.Subtypes is not { SubtypeField.Length: > 0, Subtypes.Count: > 0 } subtypes ||
            ReadAttribute(attributes, subtypes.SubtypeField) is not { } code ||
            FindSubtype(subtypes, code) is not { } subtype ||
            IsEditorTracked(resource, subtypes) ||
            (operation == AttributeMutationOperation.Insert && IsReplacedOnInsert(resource, subtypes)))
        {
            return FrozenSet<string>.Empty;
        }

        return subtype.FieldOverrides
            .Where(pair => pair.Value.Domain is not null)
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsReplacedOnInsert(MetadataV2Object resource, MetadataV2Subtypes subtypes)
        => (OwnerEditPolicyEvaluator.ShouldStampOwnerOnInsert(resource.OwnerEditPolicy) &&
            string.Equals(resource.OwnerEditPolicy!.OwnerField, subtypes.SubtypeField, StringComparison.OrdinalIgnoreCase)) ||
           (resource.FindDeclaredIntegerPrimaryIdField() is { } key &&
            key.Name.Equals(subtypes.SubtypeField, StringComparison.OrdinalIgnoreCase));

    // A partial update that omits the subtype field keeps the subtype of the row it updates.
    public static IReadOnlySet<string> FieldsWithSubtypeDomain(MetadataV2Object resource, AttributeUpdate update)
    {
        if (resource.Subtypes is not { SubtypeField.Length: > 0 } subtypes ||
            update.Submitted.Keys.Contains(subtypes.SubtypeField, StringComparer.OrdinalIgnoreCase))
        {
            return FieldsWithSubtypeDomain(resource, update.Submitted);
        }

        return resource.IsHiddenSchemaField(subtypes.SubtypeField)
            ? FrozenSet<string>.Empty
            : FieldsWithSubtypeDomain(resource, update.CarriedOver);
    }

    // The fields whose domain cannot be judged yet, because an update omits the subtype field and its row is not loaded.
    public static IReadOnlySet<string> FieldsAwaitingStoredSubtype(MetadataV2Object resource, IReadOnlyDictionary<string, object?> submitted)
        => resource.Subtypes is not { SubtypeField.Length: > 0 } subtypes ||
           submitted.Keys.Contains(subtypes.SubtypeField, StringComparer.OrdinalIgnoreCase) ||
           IsEditorTracked(resource, subtypes)
            ? FrozenSet<string>.Empty
            : subtypes.Subtypes
                .SelectMany(static subtype => subtype.FieldOverrides)
                .Where(static pair => pair.Value.Domain is not null)
                .Select(static pair => pair.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // The server can stamp such a subtype after this check, so no field is excused from its own domain because of it.
    private static bool IsEditorTracked(MetadataV2Object resource, MetadataV2Subtypes subtypes)
        => EditorTrackingFields.Names(resource.Editing).Contains(subtypes.SubtypeField, StringComparer.OrdinalIgnoreCase);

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
