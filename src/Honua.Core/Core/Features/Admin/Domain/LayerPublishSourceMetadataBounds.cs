// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Services;

namespace Honua.Core.Features.Admin.Domain;

public static class LayerPublishSourceMetadataBounds
{
    public const int MaxCodedValuesPerDomain = GeoServicesFieldDomainParser.CodedValueDomainCap;

    public const int MaxSubtypes = GeoServicesSubtypeParser.SubtypeCap;

    public const int MaxAttributeRules = GeoServicesAttributeRuleParser.AttributeRuleCap;

    public const int MaxFieldDomains = 512;

    public const int MaxFieldOverridesPerSubtype = 512;

    public const int MaxTriggeringEventsPerRule = 16;

    public const int MaxNameLength = 256;

    public const int MaxScriptExpressionLength = 16_384;

    public static bool TryValidate(LayerPublishRequest request, out string? error)
    {
        ArgumentNullException.ThrowIfNull(request);
        return TryValidate(request.FieldDomains, request.Subtypes, request.AttributeRules, out error);
    }

    public static bool TryValidate(
        IReadOnlyDictionary<string, MetadataV2FieldDomain>? fieldDomains,
        MetadataV2Subtypes? subtypes,
        IReadOnlyList<MetadataV2AttributeRule>? attributeRules,
        out string? error)
    {
        error = ValidateFieldDomains(fieldDomains)
            ?? ValidateSubtypes(subtypes)
            ?? ValidateAttributeRules(attributeRules);
        return error is null;
    }

    private static string? ValidateFieldDomains(IReadOnlyDictionary<string, MetadataV2FieldDomain>? fieldDomains)
    {
        if (fieldDomains is null)
        {
            return null;
        }

        if (fieldDomains.Count > MaxFieldDomains)
        {
            return $"fieldDomains are limited to {MaxFieldDomains} per layer.";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fieldName, domain) in fieldDomains)
        {
            if (string.IsNullOrWhiteSpace(fieldName))
            {
                return "fieldDomains keys must be field names.";
            }

            if (fieldName.Length > MaxNameLength)
            {
                return $"fieldDomains keys are limited to {MaxNameLength} characters.";
            }

            if (!names.Add(fieldName))
            {
                return "fieldDomains keys must be unique ignoring case.";
            }

            if (ValidateDomain(domain, "fieldDomains") is { } domainError)
            {
                return domainError;
            }
        }

        return null;
    }

    private static string? ValidateDomain(MetadataV2FieldDomain? domain, string slot)
    {
        if (domain is null || string.IsNullOrWhiteSpace(domain.Type))
        {
            return $"{slot} entries must declare a domain type.";
        }

        if (domain.Type.Length > MaxNameLength || domain.Name is { Length: > MaxNameLength })
        {
            return $"{slot} domain names and types are limited to {MaxNameLength} characters.";
        }

        // Bound stored arrays independently of the client-supplied domain kind. The
        // publication projection retains these properties even for unknown kinds.
        var codedValues = domain.CodedValues;
        if (codedValues is { Count: > MaxCodedValuesPerDomain })
        {
            return $"{slot} coded-value domains are limited to {MaxCodedValuesPerDomain} coded values.";
        }

        if (domain.Range is not null && ValidateRange(domain.Range, slot) is { } rangeError)
        {
            return rangeError;
        }

        if (codedValues is null
            && string.Equals(domain.Type, GeoServicesFieldDomainParser.CodedValueDomainType, StringComparison.OrdinalIgnoreCase))
        {
            return $"{slot} coded-value domains must list their coded values.";
        }

        return codedValues is not null ? ValidateCodedValues(codedValues, slot) : null;
    }

    private static string? ValidateRange(IReadOnlyList<JsonElement> range, string slot)
    {
        if (range.Count != 2)
        {
            return $"{slot} range domains must declare exactly [min, max].";
        }

        var (minValid, min) = ReadRangeBound(range[0]);
        var (maxValid, max) = ReadRangeBound(range[1]);
        if (!minValid || !maxValid)
        {
            return $"{slot} range domain bounds must be finite numbers.";
        }

        return min is null || max is null || min <= max
            ? null
            : $"{slot} range domain min must be less than or equal to max.";
    }

    private static string? ValidateCodedValues(IReadOnlyList<MetadataV2CodedValue> codedValues, string slot)
    {
        foreach (var codedValue in codedValues)
        {
            if (codedValue is null || !IsSupportedCode(codedValue.Code) || string.IsNullOrWhiteSpace(codedValue.Name))
            {
                return $"{slot} coded values need a string, number or boolean code and a name.";
            }

            if (codedValue.Name.Length > MaxNameLength || IsOverlengthStringCode(codedValue.Code))
            {
                return $"{slot} coded value names and string codes are limited to {MaxNameLength} characters.";
            }
        }

        return null;
    }

    private static string? ValidateSubtypes(MetadataV2Subtypes? subtypes)
    {
        if (subtypes is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(subtypes.SubtypeField))
        {
            return "subtypes.subtypeField is required.";
        }

        if (subtypes.SubtypeField.Length > MaxNameLength)
        {
            return $"subtypes.subtypeField is limited to {MaxNameLength} characters.";
        }

        var entries = subtypes.Subtypes;
        if (entries is null || entries.Count == 0)
        {
            return "subtypes must declare at least one subtype.";
        }

        if (entries.Count > MaxSubtypes)
        {
            return $"subtypes are limited to {MaxSubtypes} per layer.";
        }

        if (subtypes.DefaultSubtypeCode is { } defaultCode
            && (!IsSupportedCode(defaultCode) || IsOverlengthStringCode(defaultCode)))
        {
            return "subtypes.defaultSubtypeCode must be a string, number or boolean.";
        }

        foreach (var subtype in entries)
        {
            if (ValidateSubtype(subtype) is { } subtypeError)
            {
                return subtypeError;
            }
        }

        return null;
    }

    private static string? ValidateSubtype(MetadataV2Subtype? subtype)
    {
        if (subtype is null || !IsSupportedCode(subtype.Code) || string.IsNullOrWhiteSpace(subtype.Name))
        {
            return "subtypes entries need a string, number or boolean code and a name.";
        }

        if (subtype.Name.Length > MaxNameLength || IsOverlengthStringCode(subtype.Code))
        {
            return $"subtypes names and string codes are limited to {MaxNameLength} characters.";
        }

        return ValidateSubtypeFieldOverrides(subtype.FieldOverrides);
    }

    private static string? ValidateSubtypeFieldOverrides(
        IReadOnlyDictionary<string, MetadataV2SubtypeFieldOverride>? fieldOverrides)
    {
        if (fieldOverrides is null)
        {
            return "subtypes fieldOverrides must not be null.";
        }

        if (fieldOverrides.Count > MaxFieldOverridesPerSubtype)
        {
            return $"subtypes fieldOverrides are limited to {MaxFieldOverridesPerSubtype} per subtype.";
        }

        foreach (var (fieldName, fieldOverride) in fieldOverrides)
        {
            if (string.IsNullOrWhiteSpace(fieldName) || fieldOverride is null)
            {
                return "subtypes fieldOverrides must be keyed by field name.";
            }

            if (fieldName.Length > MaxNameLength)
            {
                return $"subtypes fieldOverrides keys are limited to {MaxNameLength} characters.";
            }

            if (fieldOverride.Domain is not null
                && ValidateDomain(fieldOverride.Domain, "subtypes fieldOverrides") is { } domainError)
            {
                return domainError;
            }
        }

        return null;
    }

    private static string? ValidateAttributeRules(IReadOnlyList<MetadataV2AttributeRule>? attributeRules)
    {
        if (attributeRules is null)
        {
            return null;
        }

        if (attributeRules.Count > MaxAttributeRules)
        {
            return $"attributeRules are limited to {MaxAttributeRules} per layer.";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in attributeRules)
        {
            if (ValidateAttributeRule(rule, names) is { } ruleError)
            {
                return ruleError;
            }
        }

        return null;
    }

    private static string? ValidateAttributeRule(MetadataV2AttributeRule? rule, HashSet<string> names)
    {
        if (rule is null || string.IsNullOrWhiteSpace(rule.Name))
        {
            return "attributeRules entries need a name.";
        }

        if (rule.Name.Length > MaxNameLength)
        {
            return $"attributeRules names are limited to {MaxNameLength} characters.";
        }

        if (!names.Add(rule.Name))
        {
            return "attributeRules names must be unique.";
        }

        if (rule.Type == MetadataV2AttributeRuleType.Unknown || !Enum.IsDefined(rule.Type))
        {
            return "attributeRules type is not supported.";
        }

        return ValidateAttributeRuleExpression(rule) ?? ValidateTriggeringEvents(rule.TriggeringEvents);
    }

    private static string? ValidateAttributeRuleExpression(MetadataV2AttributeRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.ScriptExpression))
        {
            return "attributeRules entries need a scriptExpression.";
        }

        if (rule.ScriptExpression.Length > MaxScriptExpressionLength)
        {
            return $"attributeRules scriptExpression is limited to {MaxScriptExpressionLength} characters.";
        }

        if (rule.Type == MetadataV2AttributeRuleType.Calculation && string.IsNullOrWhiteSpace(rule.FieldName))
        {
            return "attributeRules calculation rules need a fieldName.";
        }

        return rule.FieldName is { Length: > MaxNameLength }
            ? $"attributeRules fieldName is limited to {MaxNameLength} characters."
            : null;
    }

    private static string? ValidateTriggeringEvents(IReadOnlyList<string>? triggeringEvents)
    {
        if (triggeringEvents is null)
        {
            return "attributeRules triggeringEvents must not be null.";
        }

        if (triggeringEvents.Count > MaxTriggeringEventsPerRule)
        {
            return $"attributeRules triggeringEvents are limited to {MaxTriggeringEventsPerRule} per rule.";
        }

        return triggeringEvents.Any(ev => string.IsNullOrWhiteSpace(ev) || ev.Length > MaxNameLength)
            ? $"attributeRules triggeringEvents must be non-blank and limited to {MaxNameLength} characters."
            : null;
    }

    private static bool IsSupportedCode(JsonElement code)
        => code.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;

    private static bool IsOverlengthStringCode(JsonElement code)
        => code.ValueKind == JsonValueKind.String && code.GetString() is { Length: > MaxNameLength };

    private static (bool Valid, double? Value) ReadRangeBound(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return (true, null);
        }

        if (element.ValueKind == JsonValueKind.Number
            && element.TryGetDouble(out var numeric)
            && double.IsFinite(numeric))
        {
            return (true, numeric);
        }

        if (element.ValueKind == JsonValueKind.String
            && element.GetString() is { Length: <= MaxNameLength } text
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed))
        {
            return (true, parsed);
        }

        return (false, null);
    }
}
