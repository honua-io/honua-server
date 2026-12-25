// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Core.Queries.Filters;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

internal sealed class ImageServerCatalogFilterEvaluator
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Retains the instance API used by dependency-injected consumers.")]
    public IEnumerable<ImageServerCatalogItem> Apply(
        IEnumerable<ImageServerCatalogItem> items,
        string whereClause)
    {
        ArgumentNullException.ThrowIfNull(items);

        FilterExpression expression;
        try
        {
            expression = new GeoServicesSqlParser().Parse(whereClause);
        }
        catch (ArgumentException ex)
        {
            throw new ImageServerCatalogFilterException(ex.Message, ex);
        }

        return items.Where(item => Evaluate(expression, item) is true).ToList();
    }

    private static bool? Evaluate(FilterExpression expression, ImageServerCatalogItem item)
    {
        return expression switch
        {
            BinaryExpression binary => EvaluateBinary(binary, item),
            UnaryExpression unary => EvaluateUnary(unary, item),
            _ => throw new ImageServerCatalogFilterException(
                $"Unsupported filter expression at root: {expression.GetType().Name}.")
        };
    }

    private static bool? EvaluateBinary(BinaryExpression expression, ImageServerCatalogItem item)
    {
        switch (expression.Operator)
        {
            case BinaryOperator.And:
                var andLeft = Evaluate(expression.Left, item);
                return andLeft is false ? false : andLeft & Evaluate(expression.Right, item);
            case BinaryOperator.Or:
                var orLeft = Evaluate(expression.Left, item);
                return orLeft is true ? true : orLeft | Evaluate(expression.Right, item);
        }

        var left = ResolveValue(expression.Left, item);
        if (expression.Operator is BinaryOperator.In or BinaryOperator.NotIn)
        {
            return MatchIn(left, expression.Right, item, negate: expression.Operator == BinaryOperator.NotIn);
        }

        var right = ResolveValue(expression.Right, item);

        // SQL three-valued logic: a comparison with NULL is unknown, so it never
        // selects a row. IS [NOT] NULL is the unary path and is unchanged.
        return expression.Operator switch
        {
            BinaryOperator.Equal => CompareEquality(left, right),
            BinaryOperator.NotEqual => !CompareEquality(left, right),
            BinaryOperator.LessThan => CompareRelational(left, right, static comparison => comparison < 0),
            BinaryOperator.LessThanOrEqual => CompareRelational(left, right, static comparison => comparison <= 0),
            BinaryOperator.GreaterThan => CompareRelational(left, right, static comparison => comparison > 0),
            BinaryOperator.GreaterThanOrEqual => CompareRelational(left, right, static comparison => comparison >= 0),
            BinaryOperator.Like => MatchLike(left, right, negate: false),
            BinaryOperator.NotLike => MatchLike(left, right, negate: true),
            _ => throw new ImageServerCatalogFilterException(
                $"Unsupported binary operator '{expression.Operator}' in raster catalog WHERE clause.")
        };
    }

    private static bool? EvaluateUnary(UnaryExpression expression, ImageServerCatalogItem item)
    {
        return expression.Operator switch
        {
            UnaryOperator.Not => !Evaluate(expression.Operand, item),
            UnaryOperator.IsNull => ResolveValue(expression.Operand, item) is null,
            UnaryOperator.IsNotNull => ResolveValue(expression.Operand, item) is not null,
            _ => throw new ImageServerCatalogFilterException(
                $"Unsupported unary operator '{expression.Operator}' in raster catalog WHERE clause.")
        };
    }

    private static object? ResolveValue(FilterExpression expression, ImageServerCatalogItem item)
    {
        return expression switch
        {
            PropertyReference property => ResolveProperty(property.PropertyName, item),
            Literal literal => literal.Value,
            UnaryExpression { Operator: UnaryOperator.Negate } unary
                when TryResolveNegatedNumericLiteral(unary, out var value) => value,
            _ => throw new ImageServerCatalogFilterException(
                $"Unsupported expression in raster catalog WHERE clause: {expression.GetType().Name}.")
        };
    }

    private static bool TryResolveNegatedNumericLiteral(UnaryExpression unary, out object? value)
    {
        var negate = false;
        FilterExpression current = unary;
        while (current is UnaryExpression { Operator: UnaryOperator.Negate } nested)
        {
            negate = !negate;
            current = nested.Operand;
        }

        if (current is not Literal { Type: LiteralType.Number, Value: not null } literal)
        {
            value = null;
            return false;
        }

        if (!negate)
        {
            value = literal.Value;
            return true;
        }

        value = NegateNumeric(literal.Value);
        return value is not null;
    }

    private static object? NegateNumeric(object value) => value switch
    {
        long l => l == long.MinValue ? -(decimal)l : -l,
        int i => -(long)i,
        decimal m => -m,
        double d => -d,
        float f => -f,
        byte b => -(long)b,
        sbyte sb => -(long)sb,
        short s => -(long)s,
        ushort us => -(long)us,
        uint ui => -(long)ui,
        _ => null,
    };

    private static object? ResolveProperty(string propertyName, ImageServerCatalogItem item)
        => ImageServerCatalogFields.TryResolve(propertyName, item, out var value)
            ? value
            : throw new ImageServerCatalogFilterException(
                $"Unknown raster catalog field '{propertyName}'.");

    private static bool? CompareEquality(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        if (NormalizeTemporalPair(left, right) is { } temporal)
        {
            return temporal.Left == temporal.Right;
        }

        if (TryCompareWithLong(left, right) is { } longComparison)
        {
            return longComparison == 0;
        }

        if (TryCoerceToDouble(left, out var leftDouble) && TryCoerceToDouble(right, out var rightDouble))
        {
            return leftDouble.Equals(rightDouble);
        }

        return string.Equals(left.ToString(), right.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool? CompareRelational(object? left, object? right, Func<int, bool> predicate)
    {
        if (left is null || right is null)
        {
            return null;
        }

        if (NormalizeTemporalPair(left, right) is { } temporal)
        {
            return predicate(DateTime.Compare(temporal.Left, temporal.Right));
        }

        if (TryCompareWithLong(left, right) is { } longComparison)
        {
            return predicate(longComparison);
        }

        if (TryCoerceToDouble(left, out var leftDouble) && TryCoerceToDouble(right, out var rightDouble))
        {
            return predicate(leftDouble.CompareTo(rightDouble));
        }

        return predicate(string.Compare(left.ToString(), right.ToString(), StringComparison.Ordinal));
    }

    private static (DateTime Left, DateTime Right)? NormalizeTemporalPair(object left, object right)
    {
        if (TryNormalizeTemporal(left, out var leftUtc))
        {
            var rightUtc = TryNormalizeTemporal(right, out var normalizedRight)
                ? normalizedRight
                : ParseTemporalLiteral(right);
            return rightUtc is { } resolvedRight ? (leftUtc, resolvedRight) : null;
        }

        if (TryNormalizeTemporal(right, out var fallbackRightUtc))
        {
            return ParseTemporalLiteral(left) is { } resolvedLeft ? (resolvedLeft, fallbackRightUtc) : null;
        }

        return null;
    }

    private static DateTime? ParseTemporalLiteral(object value)
    {
        var minEpochMs = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
        var maxEpochMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
        return value switch
        {
            string text when DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed) => parsed.UtcDateTime,
            long epochMs when epochMs >= minEpochMs && epochMs <= maxEpochMs =>
                DateTimeOffset.FromUnixTimeMilliseconds(epochMs).UtcDateTime,
            int epochMs => DateTimeOffset.FromUnixTimeMilliseconds(epochMs).UtcDateTime,
            double epochMs when double.IsFinite(epochMs) && epochMs >= minEpochMs && epochMs <= maxEpochMs =>
                DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Truncate(epochMs)).UtcDateTime,
            decimal epochMs when epochMs >= minEpochMs && epochMs <= maxEpochMs =>
                DateTimeOffset.FromUnixTimeMilliseconds((long)decimal.Truncate(epochMs)).UtcDateTime,
            _ => null,
        };
    }

    // Catalog fields are UTC DateTime values. DATE literals parse as DateOnly and
    // TIMESTAMP literals as DateTimeOffset; compare both on the UTC timeline instead
    // of culture-formatted strings.
    private static bool TryNormalizeTemporal(object value, out DateTime utc)
    {
        switch (value)
        {
            case DateTime dateTime:
                utc = dateTime.Kind switch
                {
                    DateTimeKind.Utc => dateTime,
                    DateTimeKind.Local => dateTime.ToUniversalTime(),
                    _ => DateTime.SpecifyKind(dateTime, DateTimeKind.Utc),
                };
                return true;
            case DateTimeOffset offset:
                utc = offset.UtcDateTime;
                return true;
            case DateOnly date:
                utc = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                return true;
            default:
                utc = default;
                return false;
        }
    }

    private static bool? MatchLike(object? left, object? right, bool negate)
    {
        if (left is null || right is null)
        {
            return null;
        }

        var pattern = right.ToString() ?? string.Empty;
        var input = left.ToString() ?? string.Empty;

        // Same matcher and limits as every other in-memory LIKE: linear time, and a pattern
        // over the limits is a client error that the catalog handlers map to 400.
        bool matched;
        try
        {
            matched = SqlLikePattern.IsMatchIgnoringCase(input, pattern);
        }
        catch (UnevaluableLikePatternException ex)
        {
            throw new ImageServerCatalogFilterException("Raster catalog LIKE pattern could not be evaluated.", ex);
        }

        return negate ? !matched : matched;
    }

    private static bool? MatchIn(object? left, FilterExpression rightExpression, ImageServerCatalogItem item, bool negate)
    {
        if (rightExpression is not ValueList values)
        {
            throw new ImageServerCatalogFilterException("Right operand of IN must be a value list.");
        }

        var candidates = values.Values.Select(value => ResolveValue(value, item)).ToArray();
        if (left is null)
        {
            return null;
        }

        var matched = candidates.Any(candidate => candidate is not null && MembershipEquals(left, candidate));
        return matched ? !negate : candidates.Any(candidate => candidate is null) ? null : negate;
    }

    private static bool MembershipEquals(object left, object right)
    {
        // Catalog OBJECTIDs are Int64: list membership must not round adjacent large IDs.
        if (left is long leftId && CompareLongToValue(leftId, right) is { } comparison)
        {
            return comparison == 0;
        }

        return CompareEquality(left, right) == true;
    }

    private static int? TryCompareWithLong(object left, object right)
    {
        if (left is long leftId)
        {
            return CompareLongToValue(leftId, right);
        }

        if (right is long rightId)
        {
            var reversed = CompareLongToValue(rightId, left);
            return reversed.HasValue ? -reversed.Value : null;
        }

        return null;
    }

    private static int? CompareLongToValue(long leftId, object right)
        => right switch
        {
            long rightId => leftId.CompareTo(rightId),
            int rightId => leftId.CompareTo(rightId),
            decimal number => ((decimal)leftId).CompareTo(number),
            double number => CompareLongToDouble(leftId, number),
            float number => CompareLongToDouble(leftId, number),
            string text when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                => ((decimal)leftId).CompareTo(number),
            _ => null,
        };

    private static int? CompareLongToDouble(long leftId, double right)
    {
        if (double.IsNaN(right))
        {
            return null;
        }

        if (!double.IsFinite(right))
        {
            return right > 0 ? -1 : 1;
        }

        // Values outside [long.MinValue, 2^63) cannot equal any Int64.
        if (right < long.MinValue)
        {
            return 1;
        }

        if (right >= 9223372036854775808d)
        {
            return -1;
        }

        var truncated = Math.Truncate(right);
        var comparison = leftId.CompareTo((long)truncated);
        if (comparison != 0)
        {
            return comparison;
        }

        var remainder = right - truncated;
        if (remainder > 0)
        {
            return -1;
        }

        return remainder < 0 ? 1 : 0;
    }

    private static bool TryCoerceToDouble(object? value, out double result)
    {
        switch (value)
        {
            case null:
                result = 0;
                return false;
            case double d:
                result = d;
                return true;
            case float f:
                result = f;
                return true;
            case long l:
                result = l;
                return true;
            case int i:
                result = i;
                return true;
            case decimal m:
                result = (double)m;
                return true;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                result = parsed;
                return true;
            default:
                result = 0;
                return false;
        }
    }
}

internal class ImageServerCatalogFilterException : Exception
{
    public ImageServerCatalogFilterException(string message)
        : base(message)
    {
    }

    public ImageServerCatalogFilterException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

// A where, orderByFields or returnIdsOnly query is finished in memory over a bounded scan; when the
// catalog holds more candidate rows than the scan reads, the answer would be partial, so it is refused.
internal sealed class ImageServerCatalogScanLimitException(int scanLimit)
    : ImageServerCatalogFilterException(
        $"The query matches more than {scanLimit} catalog items before where, orderByFields or returnIdsOnly " +
        "can be applied. Narrow it with geometry, time or objectIds.");
