// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Queries.Filters.OData;

internal readonly record struct ODataInListRules(
    Func<FilterExpression, bool> IsNonNullValue,
    Func<FilterExpression, FilterExpression, FilterExpression> BuildNullSafeEqual);

internal static class ODataInListNormalizer
{
    // SQL IN never matches NULL, so only non-null literals stay in the list.
    public static FilterExpression Normalize(
        FilterExpression left,
        IReadOnlyList<FilterExpression> values,
        ODataInListRules rules)
    {
        if (values.Count == 0)
        {
            return new BinaryExpression(left, BinaryOperator.In, new ValueList(values));
        }

        var nonNullLiterals = new List<FilterExpression>(values.Count);
        var nullSafeMatches = new List<FilterExpression>();
        var hasNullLiteral = false;
        foreach (var value in values)
        {
            if (value is Literal { Type: LiteralType.Null })
            {
                hasNullLiteral = true;
            }
            else if (rules.IsNonNullValue(value))
            {
                nonNullLiterals.Add(value);
            }
            else
            {
                nullSafeMatches.Add(rules.BuildNullSafeEqual(left, value));
            }
        }

        if (hasNullLiteral)
        {
            nullSafeMatches.Insert(0, new UnaryExpression(UnaryOperator.IsNull, left));
        }

        if (nonNullLiterals.Count > 0)
        {
            nullSafeMatches.Insert(0, new BinaryExpression(left, BinaryOperator.In, new ValueList(nonNullLiterals)));
        }

        return CombineBalanced(nullSafeMatches, 0, nullSafeMatches.Count);
    }

    // A balanced tree keeps a flat list within the expression depth limit.
    private static FilterExpression CombineBalanced(List<FilterExpression> matches, int start, int count)
    {
        if (count == 1)
        {
            return matches[start];
        }

        var leftCount = count / 2;
        return new BinaryExpression(
            CombineBalanced(matches, start, leftCount),
            BinaryOperator.Or,
            CombineBalanced(matches, start + leftCount, count - leftCount));
    }
}
