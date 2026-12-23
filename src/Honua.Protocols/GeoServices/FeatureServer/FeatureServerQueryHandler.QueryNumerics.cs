// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerQueryHandler
{
    private const decimal MaxExactDoubleInteger = 9_007_199_254_740_992m;

    private static BinaryExpression BuildEmptyObjectIdsFilter(FilterExpression? filterExpression)
    {
        var matchNothing = new BinaryExpression(
            new Literal(1, LiteralType.Number),
            BinaryOperator.Equal,
            new Literal(0, LiteralType.Number));
        return filterExpression is null
            ? matchNothing
            : new BinaryExpression(filterExpression, BinaryOperator.And, matchNothing);
    }

    private static FilterExpression ApplyExplicitObjectIdsFilter(
        MetadataV2Object resource,
        long[] objectIds,
        FilterExpression? filterExpression)
        => TryCreateObjectIdsExpression(resource, objectIds, out var objectIdsExpression)
            ? filterExpression is null
                ? objectIdsExpression
                : new BinaryExpression(filterExpression, BinaryOperator.And, objectIdsExpression)
            : filterExpression!;

    private enum IntegralSumWidth
    {
        SafeDouble,
        Int64,
        WideText,
        Fractional
    }

    internal static MetadataV2FieldType ResolveIntegralSumFieldType(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        string fieldName,
        HashSet<string> stringSumFields)
    {
        var width = IntegralSumWidth.SafeDouble;
        var hasFractional = false;
        foreach (var row in rows)
        {
            if (!row.TryGetValue(fieldName, out var value) || value is null)
            {
                continue;
            }

            var current = ClassifyIntegralSumWidth(value);
            if (current == IntegralSumWidth.Fractional)
            {
                hasFractional = true;
                continue;
            }

            if (current > width)
            {
                width = current;
            }
        }

        if (width == IntegralSumWidth.WideText || (hasFractional && width == IntegralSumWidth.Int64))
        {
            stringSumFields.Add(fieldName);
            return MetadataV2FieldType.String;
        }

        if (hasFractional)
        {
            return MetadataV2FieldType.Double;
        }

        return width == IntegralSumWidth.Int64 ? MetadataV2FieldType.BigInteger : MetadataV2FieldType.Double;
    }

    private static IntegralSumWidth ClassifyIntegralSumWidth(object value) => value switch
    {
        long l => l == long.MinValue || Math.Abs(l) > (long)MaxExactDoubleInteger
            ? IntegralSumWidth.Int64
            : IntegralSumWidth.SafeDouble,
        int or short or sbyte or byte or ushort => IntegralSumWidth.SafeDouble,
        uint u => u > MaxExactDoubleInteger ? IntegralSumWidth.Int64 : IntegralSumWidth.SafeDouble,
        ulong ul => ul > long.MaxValue
            ? IntegralSumWidth.WideText
            : ul > MaxExactDoubleInteger ? IntegralSumWidth.Int64 : IntegralSumWidth.SafeDouble,
        decimal m when m != decimal.Truncate(m) => IntegralSumWidth.Fractional,
        decimal m when m is < long.MinValue or > long.MaxValue => IntegralSumWidth.WideText,
        decimal m => Math.Abs(m) > MaxExactDoubleInteger ? IntegralSumWidth.Int64 : IntegralSumWidth.SafeDouble,
        string text when decimal.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            => ClassifyIntegralSumWidth(parsed),
        string text when IsIntegerDigits(text) => IntegralSumWidth.WideText,
        _ => IntegralSumWidth.Fractional
    };

    private static bool IsIntegerDigits(string text)
    {
        var span = text.AsSpan().Trim();
        if (span.IsEmpty) return false;
        if (span[0] is '+' or '-') span = span[1..];
        if (span.IsEmpty) return false;
        foreach (var ch in span)
        {
            if (!char.IsAsciiDigit(ch)) return false;
        }
        return true;
    }

    private static object? ResolveStatisticsAttributeValue(
        KeyValuePair<string, object?> pair,
        HashSet<string> stringSumFields)
        => stringSumFields.Contains(pair.Key) && pair.Value is not null
            ? Convert.ToString(pair.Value, CultureInfo.InvariantCulture)
            : GeoServicesAttributeValue(pair.Value);
}
