// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Edit;

public readonly record struct ContingentValueViolation(string FieldGroupName, string Message);

public readonly record struct ContingentValueValidationResult(IReadOnlyList<ContingentValueViolation> Violations)
{
    public bool IsValid => Violations.Count == 0;

    public static ContingentValueValidationResult Valid { get; } =
        new(Array.Empty<ContingentValueViolation>());
}

public static class ContingentValueValidator
{
    // A partial update must already be merged with the stored row so the full combination is checked.
    public static ContingentValueValidationResult Validate(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?> attributes)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(attributes);

        var groups = resource.ContingentValueGroups;
        if (groups.Count == 0)
        {
            return ContingentValueValidationResult.Valid;
        }

        var normalized = AttributeRuleEngine.EnsureCaseInsensitive(attributes);
        var context = new ValidationContext(normalized, BuildFieldTypeIndex(resource));
        var subtypeField = resource.Subtypes?.SubtypeField;
        object? subtypeValue = null;
        if (!string.IsNullOrEmpty(subtypeField))
        {
            normalized.TryGetValue(subtypeField, out subtypeValue);
        }

        List<ContingentValueViolation>? violations = null;

        foreach (var group in groups)
        {
            if (!group.Restrictive || group.Fields.Count == 0 || group.ContingentValues.Count == 0)
            {
                continue;
            }

            // Candidate combinations: those for the row's subtype (or subtype-agnostic).
            var matchedAny = false;
            var hadCandidate = false;

            foreach (var combination in group.ContingentValues)
            {
                if (combination.SubtypeCode is { } subtypeCode &&
                    !JsonElementMatches(subtypeValue, subtypeCode))
                {
                    continue;
                }

                hadCandidate = true;
                if (CombinationMatches(group, combination, context))
                {
                    matchedAny = true;
                    break;
                }
            }

            // A group with no combinations applicable to this subtype imposes no constraint;
            // only reject when at least one candidate existed and none matched.
            if (hadCandidate && !matchedAny)
            {
                violations ??= new List<ContingentValueViolation>();
                violations.Add(new ContingentValueViolation(
                    group.Name,
                    $"Attribute combination for fields ({string.Join(", ", group.Fields)}) violates contingent-value group '{group.Name}'."));
            }
        }

        return new ContingentValueValidationResult(
            (IReadOnlyList<ContingentValueViolation>?)violations ?? Array.Empty<ContingentValueViolation>());
    }

    private static Dictionary<string, MetadataV2FieldType> BuildFieldTypeIndex(MetadataV2Object resource)
    {
        var index = new Dictionary<string, MetadataV2FieldType>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in resource.SchemaFields)
        {
            index[field.Name] = field.Type;
        }

        return index;
    }

    private readonly record struct ValidationContext(
        IReadOnlyDictionary<string, object?> Attributes,
        IReadOnlyDictionary<string, MetadataV2FieldType> FieldTypes);

    private static bool CombinationMatches(
        MetadataV2ContingentValueGroup group,
        MetadataV2ContingentValue combination,
        ValidationContext context)
    {
        foreach (var field in group.Fields)
        {
            context.Attributes.TryGetValue(field, out var value);

            // A field not constrained by this combination accepts any value (wildcard).
            var (found, allowed) = FindAllowedEntry(combination.Values, field);
            if (!found)
            {
                continue;
            }

            MetadataV2FieldType? fieldType = context.FieldTypes.TryGetValue(field, out var resolvedType)
                ? resolvedType
                : null;
            if (allowed is null || !FieldValueMatches(value, allowed, fieldType))
            {
                return false;
            }
        }

        return true;
    }

    private static (bool Found, MetadataV2ContingentFieldValue? Allowed) FindAllowedEntry(
        IReadOnlyDictionary<string, MetadataV2ContingentFieldValue> values,
        string field)
    {
        if (values.TryGetValue(field, out var allowed))
        {
            return (true, allowed);
        }

        if (values is Dictionary<string, MetadataV2ContingentFieldValue> dictionary
            && ReferenceEquals(dictionary.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return (false, null);
        }

        foreach (var entry in values)
        {
            if (string.Equals(entry.Key, field, StringComparison.OrdinalIgnoreCase))
            {
                return (true, entry.Value);
            }
        }

        return (false, null);
    }

    private static bool FieldValueMatches(
        object? value,
        MetadataV2ContingentFieldValue allowed,
        MetadataV2FieldType? fieldType)
    {
        switch (allowed.Type?.ToLowerInvariant())
        {
            case "any":
            case null:
                return true;
            case "null":
                return value is null;
            case "code":
                return allowed.Code is { } code && CodeMatches(value, code, fieldType);
            case "range":
                return allowed.Range is { Count: 2 } range && InRange(value, range[0], range[1]);
            default:
                return false;
        }
    }

    private static bool CodeMatches(object? value, JsonElement code, MetadataV2FieldType? fieldType)
    {
        if (JsonElementMatches(value, code))
        {
            return true;
        }

        return fieldType is MetadataV2FieldType.Date or MetadataV2FieldType.DateTime or MetadataV2FieldType.Time
            && FeatureAttributeValidator.TryCanonicalizeTemporalValue(
                fieldType.Value, value, AttributeValidationProfile.GeoServices) is { } canonicalValue
            && FeatureAttributeValidator.TryCanonicalizeTemporalValue(
                fieldType.Value, JsonElementConverter.ConvertToScalar(code), AttributeValidationProfile.GeoServices) == canonicalValue;
    }

    internal static bool JsonElementMatches(object? value, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
                return value is null;
            case JsonValueKind.Number:
                return NumbersMatch(value, element);
            case JsonValueKind.True:
                return value is bool b && b;
            case JsonValueKind.False:
                return value is bool b2 && !b2;
            case JsonValueKind.String:
                return value is not null && string.Equals(
                    Convert.ToString(value, CultureInfo.InvariantCulture),
                    element.GetString(),
                    StringComparison.Ordinal);
            default:
                return false;
        }
    }

    private static bool NumbersMatch(object? value, JsonElement element)
    {
        if (AttributeRuleExpression.TryParseDecimal(value) is { } actualDecimal
            && AttributeRuleExpression.TryParseDecimal(element) is { } expectedDecimal)
        {
            return actualDecimal == expectedDecimal;
        }

        return element.TryGetDouble(out var number)
            && AttributeRuleExpression.TryToDouble(value, out var actual)
            && actual.CompareTo(number) == 0;
    }

    private static bool InRange(object? value, JsonElement min, JsonElement max)
    {
        if (AttributeRuleExpression.TryParseDecimal(value) is { } actualDecimal
            && AttributeRuleExpression.TryParseDecimal(min) is { } minDecimal
            && AttributeRuleExpression.TryParseDecimal(max) is { } maxDecimal)
        {
            return actualDecimal >= minDecimal && actualDecimal <= maxDecimal;
        }

        if (!AttributeRuleExpression.TryToDouble(value, out var v) ||
            !min.TryGetDouble(out var lo) ||
            !max.TryGetDouble(out var hi))
        {
            return false;
        }

        return v >= lo && v <= hi;
    }
}
