// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.OData.Services;

// Attribute validation reads a JSON number that is not written as a whole number as a double, which
// cannot hold every Edm.Int64 or Edm.Decimal value. Both are read from the digits of the request here.
internal static class ODataExactNumbers
{
    public static Dictionary<string, object?> Read(IReadOnlyDictionary<string, object?> attributes, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        ArgumentNullException.ThrowIfNull(resource);
        var exact = new Dictionary<string, object?>(attributes, StringComparer.OrdinalIgnoreCase);
        foreach (var field in resource.SchemaFields)
        {
            if (exact.TryGetValue(field.Name, out var value) &&
                value is JsonElement { ValueKind: JsonValueKind.Number } number &&
                ReadNumber(field.Type, number) is { } exactNumber)
            {
                exact[field.Name] = exactNumber;
            }
        }

        return exact;
    }

    private static object? ReadNumber(MetadataV2FieldType type, JsonElement number) => type switch
    {
        MetadataV2FieldType.Decimal => ExactAttributeValues.FormatDecimalNumber(number),
        MetadataV2FieldType.BigInteger => ReadInt64(number),
        _ => null
    };

    private static long? ReadInt64(JsonElement number)
        => number.TryGetDecimal(out var value) && decimal.IsInteger(value) && value is >= long.MinValue and <= long.MaxValue
            ? (long)value
            : null;
}
