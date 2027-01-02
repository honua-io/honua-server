// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;

namespace Honua.Core.Features.Edit;

public static partial class FeatureAttributeValidator
{
    private static readonly ConditionalWeakTable<MetadataV2FieldDomain, CompiledCodedValueDomain> OverrideCodedDomains = new();

    // Checks a value against a domain that replaces the field's own, such as a subtype's field override.
    public static string? ValidateAgainstOverrideDomain(MetadataV2Field field, MetadataV2FieldDomain domain, object? value)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(domain);
        return value is null
            ? null
            : ValidateDomainValue(
                new DomainCheck(field, domain, OverrideCodedDomains.GetValue(domain, CompileCodedValues)),
                value);
    }

    private static string? ValidateDomainValue(MetadataV2Field field, object value, CompiledResourceFieldIndex index)
        => field.Domain is { } domain
            ? ValidateDomainValue(
                new DomainCheck(field, domain, index.CodedValueDomainsByFieldName?.GetValueOrDefault(field.Name)),
                value)
            : null;

    // A JSON field keeps its element for storage; its domain is checked against the JSON scalar.
    private static string? ValidateDomainValue(DomainCheck check, object value)
        => value switch
        {
            JsonElement { ValueKind: JsonValueKind.Object or JsonValueKind.Array }
                => $"Field '{check.Field.Name}' must be a JSON string, number or boolean to meet its domain.",
            JsonElement element => ValidateAgainstDomain(check, JsonElementConverter.ConvertToScalar(element)!),
            _ => ValidateAgainstDomain(check, value),
        };

    private static string? ValidateAgainstDomain(DomainCheck check, object value)
    {
        var (field, domain, codedValues) = check;
        if (string.Equals(domain.Type, "codedValue", StringComparison.OrdinalIgnoreCase))
        {
            if (domain.CodedValues.Count == 0
                || codedValues?.Matches(value) == true
                || MatchesTemporalCode(field, domain, value)
                || (field.Type == MetadataV2FieldType.Decimal
                    && value is string exactText
                    && ParseExactDecimal(exactText) is { } exactDecimal
                    && codedValues?.MatchesDecimal(exactDecimal) == true))
            {
                return null;
            }
            return $"Field '{field.Name}' value is not in the coded-value domain.";
        }

        return string.Equals(domain.Type, "range", StringComparison.OrdinalIgnoreCase)
            ? ValidateRange(field, value, domain) : null;
    }

    // One instant has several spellings, and a value may be judged after it was put in canonical form.
    private static bool MatchesTemporalCode(MetadataV2Field field, MetadataV2FieldDomain domain, object value)
        => field.Type is MetadataV2FieldType.DateTime or MetadataV2FieldType.Date or MetadataV2FieldType.Time &&
           TryCanonicalizeTemporalValue(field.Type, value, AttributeValidationProfile.GeoServices) is { } canonical &&
           domain.CodedValues.Any(coded => TryCanonicalizeTemporalValue(
               field.Type, JsonElementConverter.ConvertToScalar(coded.Code), AttributeValidationProfile.GeoServices) == canonical);

    private static CompiledCodedValueDomain CompileCodedValues(MetadataV2FieldDomain domain)
        => CompiledCodedValueDomain.Build(domain.CodedValues);

    private readonly record struct DomainCheck(
        MetadataV2Field Field,
        MetadataV2FieldDomain Domain,
        CompiledCodedValueDomain? CodedValues);

    private static string? ValidateRange(MetadataV2Field field, object value, MetadataV2FieldDomain domain)
    {
        if (domain.Range is null || domain.Range.Count != 2)
        {
            return null;
        }
        if (field.Type == MetadataV2FieldType.Decimal && value is string exactText)
        {
            return ValidateDecimalRange(field, exactText, domain.Range);
        }
        var numeric = IsTemporalRangeField(field.Type)
            ? ReadTemporalRangeValue(field.Type, value)
            : ReadDouble(value);
        if (numeric is not { } resolved)
        {
            // Non-numeric value against a numeric range — type validation
            // already covers the canonical-type case; let it pass.
            return null;
        }
        if (ReadRangeBound(domain.Range[0]) is not { } rawMin ||
            ReadRangeBound(domain.Range[1]) is not { } rawMax)
        {
            return null;
        }
        var min = NormalizeTemporalEpoch(field.Type, rawMin);
        var max = NormalizeTemporalEpoch(field.Type, rawMax);
        if (resolved < min || resolved > max)
        {
            return $"Field '{field.Name}' value {FormatRangeBound(field.Type, resolved)} is outside the allowed range " +
                   $"[{FormatRangeBound(field.Type, min)}, {FormatRangeBound(field.Type, max)}].";
        }
        return null;
    }

    private static string? ValidateDecimalRange(MetadataV2Field field, string exactText, IReadOnlyList<JsonElement> range)
    {
        var numericDecimal = ExactAttributeValues.ParseDecimal(exactText);
        if (ReadDecimalBound(range[0]) is not { } decimalMin ||
            ReadDecimalBound(range[1]) is not { } decimalMax)
        {
            return $"Field '{field.Name}' has unsupported decimal range bounds.";
        }
        return numericDecimal < decimalMin || numericDecimal > decimalMax
            ? $"Field '{field.Name}' value is outside the allowed range."
            : null;
    }

    private static bool IsTemporalRangeField(MetadataV2FieldType fieldType)
        => fieldType is MetadataV2FieldType.DateTime or MetadataV2FieldType.Date or MetadataV2FieldType.TimestampOffset;

    private static double? ReadTemporalRangeValue(MetadataV2FieldType fieldType, object value)
        => ReadDouble(value) is { } epochMs
            ? NormalizeTemporalEpoch(fieldType, epochMs)
            : TryReadTemporalEpochMilliseconds(fieldType, value);

    private static double NormalizeTemporalEpoch(MetadataV2FieldType fieldType, double epochMs)
    {
        if (fieldType == MetadataV2FieldType.Date && IsWholeEpochInRange(epochMs))
        {
            var date = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds((long)epochMs).UtcDateTime);
            return new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        }
        return epochMs;
    }

    private static string FormatRangeBound(MetadataV2FieldType fieldType, double value)
    {
        if (IsTemporalRangeField(fieldType) && IsWholeEpochInRange(value))
        {
            var instant = DateTimeOffset.FromUnixTimeMilliseconds((long)value);
            return fieldType == MetadataV2FieldType.Date
                ? FormatCanonicalDate(DateOnly.FromDateTime(instant.UtcDateTime))
                : FormatCanonicalDateTime(instant);
        }
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static decimal? ReadDecimalBound(JsonElement bound)
    {
        if (bound.ValueKind == JsonValueKind.Number)
        {
            return bound.TryGetDecimal(out var value) ? value : null;
        }
        if (bound.ValueKind == JsonValueKind.String)
        {
            return ParseExactDecimal(bound.GetString()!);
        }
        return null;
    }

    internal static decimal? ParseExactDecimal(string text)
    {
        try
        {
            return ExactAttributeValues.ParseDecimal(text);
        }
        catch (Exception exception) when (exception is ArgumentException or ExactValueRangeException)
        {
            return null;
        }
    }

    private static double? ReadRangeBound(JsonElement bound)
    {
        if (bound.ValueKind == JsonValueKind.Number && bound.TryGetDouble(out var numeric))
        {
            return numeric;
        }
        if (bound.ValueKind == JsonValueKind.String &&
            double.TryParse(bound.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var textValue))
        {
            return textValue;
        }
        return null;
    }

}
