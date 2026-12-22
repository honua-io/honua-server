// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const double LongRangeLimit = 9223372036854775808d;
    private const int MostZerosInALong = 18;

    // 5, 5.0 and 5e0 are one key.
    private static string? NormalizeIntegerMatchKey(object value)
    {
        var text = NumericKeyText(value);
        return ReadWholeNumber(text)?.ToString(CultureInfo.InvariantCulture) ?? text;
    }

    // The edit path reads a number as a double, which can turn a fraction or a tiny value into a whole number.
    private static bool IsRoundedIntegerKey(string key, MetadataV2FieldType fieldType)
        => fieldType is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger &&
            ReadWholeNumber(key) is null &&
            double.TryParse(key, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
            double.IsInteger(number) && number is >= -LongRangeLimit and < LongRangeLimit;

    // Reads the digits as written: a double or decimal would round a large key or a tiny fraction onto another row's key.
    private static long? ReadWholeNumber(string? text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            return null;
        }

        var parts = text.Trim().Split('e', 'E');
        var digits = parts[0].Replace(".", string.Empty, StringComparison.Ordinal);
        var significant = digits.TrimEnd('0');
        if (significant is "" or "-" or "+")
        {
            return 0;
        }

        if (!long.TryParse(parts.ElementAtOrDefault(1) ?? "0", NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exponent))
        {
            return null;
        }

        var point = parts[0].IndexOf('.');
        var fractionDigits = point < 0 ? 0 : parts[0].Length - point - 1;
        var zeros = exponent - fractionDigits + digits.Length - significant.Length;
        return zeros is >= 0 and <= MostZerosInALong &&
            long.TryParse(significant + new string('0', (int)zeros), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;
    }

    // The edit path reads a number written with a fraction as a double, which would round the key it matched on.
    private static void KeepExactIntegerKey(Dictionary<string, object?> attributes, AppendMatchField field, string key)
    {
        if (field.Type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger &&
            long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
            var submittedName = attributes.Keys.First(name => string.Equals(name, field.Name, StringComparison.OrdinalIgnoreCase));
            attributes[submittedName] = integer;
        }
    }

    // Both sides compare as doubles, whatever digits the client wrote.
    private static string? NormalizeFloatingMatchKey(object value)
    {
        var text = NumericKeyText(value);
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
        {
            return text;
        }

        // Adding zero turns -0 into 0, which the column treats as equal.
        return (number + 0d).ToString("R", CultureInfo.InvariantCulture);
    }

    private static string? NumericKeyText(object value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        JsonElement element => element.GetRawText(),
        double number when double.IsInteger(number) && Math.Abs(number) < LongRangeLimit =>
            ((long)number).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };
}
