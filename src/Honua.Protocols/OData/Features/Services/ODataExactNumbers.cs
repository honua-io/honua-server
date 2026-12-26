// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.OData.Services;

internal enum ODataNumberEncoding
{
    Standard,
    Ieee754Compatible
}

// Attribute validation reads a JSON number that is not written as a whole number as a double, which
// cannot hold every Edm.Int64 or Edm.Decimal value. Both are read from the digits of the request here.
internal static class ODataExactNumbers
{
    public static Dictionary<string, object?> Read(
        IReadOnlyDictionary<string, object?> attributes,
        MetadataV2Object resource,
        ODataNumberEncoding encoding = ODataNumberEncoding.Standard)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        ArgumentNullException.ThrowIfNull(resource);
        var exact = new Dictionary<string, object?>(attributes, StringComparer.OrdinalIgnoreCase);
        foreach (var field in resource.SchemaFields)
        {
            if (exact.TryGetValue(field.Name, out var value) &&
                ReadExactValue(field.Type, value, encoding) is { } exactNumber)
            {
                exact[field.Name] = exactNumber;
            }
        }

        return exact;
    }

    private static object? ReadExactValue(MetadataV2FieldType type, object? value, ODataNumberEncoding encoding)
        => value switch
        {
            JsonElement { ValueKind: JsonValueKind.Number } number => ReadNumber(type, number),
            JsonElement { ValueKind: JsonValueKind.String } text when encoding == ODataNumberEncoding.Ieee754Compatible => ReadString(type, text.GetString()),
            string rawText when encoding == ODataNumberEncoding.Ieee754Compatible => ReadString(type, rawText),
            _ => null
        };

    private static object? ReadNumber(MetadataV2FieldType type, JsonElement number) => type switch
    {
        MetadataV2FieldType.Decimal => ExactAttributeValues.FormatDecimalNumber(number),
        MetadataV2FieldType.BigInteger => ReadInt64(number),
        _ => null
    };

    private static object? ReadString(MetadataV2FieldType type, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return type switch
        {
            MetadataV2FieldType.BigInteger when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) && !text.StartsWith('+') => parsed,
            MetadataV2FieldType.Decimal when ODataDecimalText.Parse(text) is not null => text.Trim(),
            _ => null
        };
    }

    private static long? ReadInt64(JsonElement number)
        => number.TryGetDecimal(out var value) && decimal.IsInteger(value) && value is >= long.MinValue and <= long.MaxValue
            ? (long)value
            : null;
}
