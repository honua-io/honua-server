// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Queries.Filters.OData;

internal readonly record struct ODataNegatedInRules(
    Func<FilterExpression, bool> IsNonNullValue,
    Func<FilterExpression, FilterExpression, FilterExpression> BuildNullSafeNotEqual);

internal static class ODataNegatedInRewriter
{
    public static FilterExpression Rewrite(BinaryExpression membership, ODataNegatedInRules rules)
    {
        if (membership.Right is not ValueList values || values.Values.Count == 0)
        {
            return new UnaryExpression(UnaryOperator.Not, membership);
        }

        var (hasNullLiteral, nonNullLiterals, dynamicValues) = PartitionValues(values.Values, rules.IsNonNullValue);
        var combined = hasNullLiteral
            ? BuildWithNullLiteral(membership.Left, nonNullLiterals)
            : BuildWithoutNullLiteral(membership.Left, nonNullLiterals, rules);

        foreach (var value in dynamicValues)
        {
            combined = CombineAnd(combined, rules.BuildNullSafeNotEqual(membership.Left, value));
        }

        return combined!;
    }

    private static FilterExpression? BuildWithNullLiteral(
        FilterExpression left, List<FilterExpression> nonNullLiterals)
    {
        FilterExpression combined = new UnaryExpression(UnaryOperator.IsNotNull, left);
        if (nonNullLiterals.Count > 1)
        {
            return CombineAnd(combined, new BinaryExpression(left, BinaryOperator.NotIn, new ValueList(nonNullLiterals)));
        }

        return nonNullLiterals.Count == 1
            ? CombineAnd(combined, new BinaryExpression(left, BinaryOperator.NotEqual, nonNullLiterals[0]))
            : combined;
    }

    private static FilterExpression? BuildWithoutNullLiteral(
        FilterExpression left, List<FilterExpression> nonNullLiterals, ODataNegatedInRules rules)
    {
        if (nonNullLiterals.Count > 1)
        {
            FilterExpression notIn = new BinaryExpression(left, BinaryOperator.NotIn, new ValueList(nonNullLiterals));
            return rules.IsNonNullValue(left)
                ? notIn
                : new BinaryExpression(notIn, BinaryOperator.Or, new UnaryExpression(UnaryOperator.IsNull, left));
        }

        return nonNullLiterals.Count == 1
            ? rules.BuildNullSafeNotEqual(left, nonNullLiterals[0])
            : null;
    }

    private static (bool HasNullLiteral, List<FilterExpression> NonNullLiterals, List<FilterExpression> DynamicValues)
        PartitionValues(IReadOnlyList<FilterExpression> values, Func<FilterExpression, bool> isNonNullValue)
    {
        var hasNullLiteral = false;
        var nonNullLiterals = new List<FilterExpression>(values.Count);
        var dynamicValues = new List<FilterExpression>();
        foreach (var value in values)
        {
            if (value is Literal { Type: LiteralType.Null })
            {
                hasNullLiteral = true;
            }
            else if (isNonNullValue(value))
            {
                nonNullLiterals.Add(value);
            }
            else
            {
                dynamicValues.Add(value);
            }
        }

        return (hasNullLiteral, nonNullLiterals, dynamicValues);
    }

    private static FilterExpression CombineAnd(FilterExpression? existing, FilterExpression next)
        => existing is null ? next : new BinaryExpression(existing, BinaryOperator.And, next);
}
