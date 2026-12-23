// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerQueryHandler
{
    private const decimal MaxExactDoubleInteger = 9_007_199_254_740_992m;

    private static FilterExpression BuildEmptyObjectIdsFilter(FilterExpression? filterExpression)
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

    private static MetadataV2FieldType ResolveIntegralSumFieldType(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        string fieldName,
        HashSet<string> stringSumFields)
    {
        var exceedsSafeDouble = false;
        var exceedsInt64 = false;
        foreach (var row in rows)
        {
            if (!row.TryGetValue(fieldName, out var value) || value is null)
            {
                continue;
            }

            var number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            if (number != decimal.Truncate(number))
            {
                return MetadataV2FieldType.Double;
            }

            if (number is < long.MinValue or > long.MaxValue)
            {
                exceedsInt64 = true;
            }
            else if (Math.Abs(number) > MaxExactDoubleInteger)
            {
                exceedsSafeDouble = true;
            }
        }

        if (exceedsInt64)
        {
            stringSumFields.Add(fieldName);
            return MetadataV2FieldType.String;
        }

        return exceedsSafeDouble ? MetadataV2FieldType.BigInteger : MetadataV2FieldType.Double;
    }

    private static object? ResolveStatisticsAttributeValue(
        KeyValuePair<string, object?> pair,
        HashSet<string> stringSumFields)
        => stringSumFields.Contains(pair.Key) && pair.Value is not null
            ? Convert.ToString(pair.Value, CultureInfo.InvariantCulture)
            : GeoServicesAttributeValue(pair.Value);
}
