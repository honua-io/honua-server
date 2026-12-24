// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Shared.Services;

// An exactly typed decimal is read as text so no digit is lost. Drawing a style needs its number instead.
public static class ExactDecimalAttributes
{
    public static string[] FieldNames(IEnumerable<MetadataV2Field> fields)
        => [.. fields.Where(static field => field.Type == MetadataV2FieldType.Decimal).Select(static field => field.Name)];

    // NaN, Infinity and values beyond the decimal range stay text.
    public static void ReadAsNumbers(string[] decimalFields, IDictionary<string, object?> attributes)
    {
        ArgumentNullException.ThrowIfNull(decimalFields);
        ArgumentNullException.ThrowIfNull(attributes);
        foreach (var field in decimalFields)
        {
            if (attributes.TryGetValue(field, out var value) && value is string text
                && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                attributes[field] = number;
            }
        }
    }
}
