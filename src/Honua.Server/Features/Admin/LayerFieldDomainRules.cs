// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

// Operator-authored field domains: coded values typed to the field, or a numeric range.
internal static class LayerFieldDomainRules
{
    private const string CodedValueType = "codedValue";
    private const string RangeType = "range";
    private const int MaxDomainNameLength = 128;
    private const int MaxDomainLabelLength = 256;
    private const int MaxCodedValues = 512;

    public static string? Validate(MetadataV2Field field, MetadataV2FieldDomain? domain)
    {
        if (domain is null || IsUnchanged(field, domain))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(domain.Name) || domain.Name.Length > MaxDomainNameLength)
        {
            return $"Domain name for field '{field.Name}' must be 1 to {MaxDomainNameLength} characters.";
        }

        if (IsType(domain, CodedValueType))
        {
            return ValidateCodedValues(field, domain);
        }

        return IsType(domain, RangeType)
            ? ValidateRange(field, domain)
            : $"Domain for field '{field.Name}' must use type '{CodedValueType}' or '{RangeType}'.";
    }

    // Numeric codes sent as JSON text are stored as JSON numbers, so every protocol serves the field's type.
    public static MetadataV2FieldDomain? Normalize(MetadataV2Field field, MetadataV2FieldDomain? domain)
    {
        if (domain is not null && IsUnchanged(field, domain))
        {
            return field.Domain;
        }

        if (domain is null || !IsNumeric(field.Type) || !IsType(domain, CodedValueType))
        {
            return domain;
        }

        return domain with
        {
            CodedValues = domain.CodedValues
                .Select(value => value with { Code = AsNumber(field.Type, value.Code) })
                .ToArray()
        };
    }

    private static string? ValidateCodedValues(MetadataV2Field field, MetadataV2FieldDomain domain)
    {
        if (domain.CodedValues is not { Count: > 0 and <= MaxCodedValues })
        {
            return $"Domain for field '{field.Name}' must include 1 to {MaxCodedValues} coded values.";
        }

        var seenCodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var codedValue in domain.CodedValues)
        {
            var problem = ValidateCode(field, codedValue);
            if (problem is not null)
            {
                return problem;
            }

            if (!seenCodes.Add(CodeKey(field, codedValue.Code)))
            {
                return $"Domain code '{codedValue.Code.GetRawText()}' for field '{field.Name}' is duplicated.";
            }
        }

        return null;
    }

    private static string? ValidateCode(MetadataV2Field field, MetadataV2CodedValue codedValue)
    {
        if (codedValue.Code.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return $"Domain code for field '{field.Name}' is required.";
        }

        if (string.IsNullOrWhiteSpace(codedValue.Name) || codedValue.Name.Length > MaxDomainLabelLength)
        {
            return $"Domain label for field '{field.Name}' must be 1 to {MaxDomainLabelLength} characters.";
        }

        return IsNumeric(field.Type) && !FitsField(field.Type, codedValue.Code)
            ? $"Domain code '{codedValue.Code.GetRawText()}' for field '{field.Name}' must be a {DescribeNumber(field.Type)}."
            : null;
    }

    private static string? ValidateRange(MetadataV2Field field, MetadataV2FieldDomain domain)
    {
        if (!IsNumeric(field.Type))
        {
            return $"Range domain for field '{field.Name}' requires a numeric field.";
        }

        if (domain.Range is not { Count: 2 } bounds
            || !FitsField(field.Type, bounds[0])
            || !FitsField(field.Type, bounds[1]))
        {
            return $"Range domain for field '{field.Name}' must have a minimum and a maximum that are each a {DescribeNumber(field.Type)}.";
        }

        return IsGreater(field.Type, bounds[0], bounds[1])
            ? $"Range domain for field '{field.Name}' must have a minimum no greater than its maximum."
            : null;
    }

    // A range may be published with bounds that are not numbers. Settings clients read a bound as a number, so numeric text
    // is reported as the number it spells, and a range with any other bound is reported without its bounds.
    public static MetadataV2FieldDomain? Report(MetadataV2Field field)
    {
        if (field.Domain is not { Range: { } range } domain)
        {
            return field.Domain;
        }

        var bounds = range.Select(bound => AsNumber(field.Type, bound)).ToArray();
        return domain with { Range = bounds.All(IsFiniteNumber) ? bounds : null };
    }

    private static bool IsFiniteNumber(JsonElement value)
        => value.ValueKind == JsonValueKind.Number && ReadDouble(value) is not null;

    private static bool IsUnchanged(MetadataV2Field field, MetadataV2FieldDomain domain)
        => IsSameDomain(field, domain) || IsSameDomain(field with { Domain = Report(field) }, domain);

    private static bool IsSameDomain(MetadataV2Field field, MetadataV2FieldDomain domain)
        => field.Domain is { } current
           && (domain.CodedValues ?? []).All(value => value.Code.ValueKind != JsonValueKind.Undefined)
           && (domain.Range ?? []).All(bound => bound.ValueKind != JsonValueKind.Undefined)
           && HasSameBounds(field, domain.Range ?? [])
           && SerializeWithoutRange(current) == SerializeWithoutRange(domain);

    private static bool HasSameBounds(MetadataV2Field field, IReadOnlyList<JsonElement> sent)
    {
        var current = field.Domain?.Range ?? [];
        return current.Count == sent.Count && current.Zip(sent).All(pair => IsSameBound(field.Type, pair.First, pair.Second));
    }

    // Clients may respell a bound when they send back the range they read: 0.0 as 0, or the largest long as its nearest
    // double, which is too large for the field.
    private static bool IsSameBound(MetadataV2FieldType type, JsonElement current, JsonElement sent)
        => current.GetRawText() == sent.GetRawText()
           || (IsExact(type)
               ? ReadDecimal(sent) is { } exact && ReadDecimal(current) == exact
               : ReadDouble(sent) is { } number && number.Equals(ReadDouble(current)))
           || (!FitsField(type, sent) && ReadDouble(sent) is { } nearest && nearest.Equals(ReadDouble(current)));

    private static string SerializeWithoutRange(MetadataV2FieldDomain domain)
        => JsonSerializer.Serialize(
            domain with { Range = null, CodedValues = domain.CodedValues ?? [] },
            LayerFieldConfigurationJsonContext.Default.MetadataV2FieldDomain);

    private static bool IsType(MetadataV2FieldDomain domain, string type)
        => string.Equals(domain.Type, type, StringComparison.OrdinalIgnoreCase);

    private static bool IsNumeric(MetadataV2FieldType type)
        => type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger or MetadataV2FieldType.Double
            or MetadataV2FieldType.Float or MetadataV2FieldType.Decimal;

    private static bool IsIntegral(MetadataV2FieldType type)
        => type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger;

    private static bool FitsField(MetadataV2FieldType type, JsonElement value) => type switch
    {
        MetadataV2FieldType.Integer => ReadDecimal(value) is { } number
            && decimal.Truncate(number) == number && number is >= int.MinValue and <= int.MaxValue,
        MetadataV2FieldType.BigInteger => ReadDecimal(value) is { } number
            && decimal.Truncate(number) == number && number is >= long.MinValue and <= long.MaxValue,
        MetadataV2FieldType.Float => ReadDouble(value) is { } number && Math.Abs(number) <= float.MaxValue,
        MetadataV2FieldType.Decimal => ReadDecimal(value) is not null,
        _ => ReadDouble(value) is not null,
    };

    private static string DescribeNumber(MetadataV2FieldType type)
        => IsIntegral(type) ? "whole number" : "number";

    private static bool IsExact(MetadataV2FieldType type)
        => IsIntegral(type) || type == MetadataV2FieldType.Decimal;

    private static bool IsGreater(MetadataV2FieldType type, JsonElement left, JsonElement right)
        => IsExact(type)
            ? ReadDecimal(left) > ReadDecimal(right)
            : ReadDouble(left) > ReadDouble(right);

    private static string CodeKey(MetadataV2Field field, JsonElement code)
        => IsNumeric(field.Type) ? NumberText(field.Type, code) ?? code.GetRawText() : code.GetRawText();

    private static string? ReadText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.String => value.GetString(),
        _ => null
    };

    private static decimal? ReadDecimal(JsonElement value)
        => decimal.TryParse(ReadText(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static double? ReadDouble(JsonElement value)
        => double.TryParse(ReadText(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
           && double.IsFinite(number)
            ? number
            : null;

    private static string? NumberText(MetadataV2FieldType type, JsonElement value)
        => IsExact(type)
            ? ReadDecimal(value)?.ToString("G29", CultureInfo.InvariantCulture)
            : ReadDouble(value)?.ToString("R", CultureInfo.InvariantCulture);

    private static JsonElement AsNumber(MetadataV2FieldType type, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || NumberText(type, value) is not { } number)
        {
            return value;
        }

        using var document = JsonDocument.Parse(number);
        return document.RootElement.Clone();
    }
}
