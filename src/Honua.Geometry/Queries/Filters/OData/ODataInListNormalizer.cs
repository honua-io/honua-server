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

        var nonNullLiterals = values.Where(rules.IsNonNullValue).ToArray();
        var matches = new List<FilterExpression>();
        if (nonNullLiterals.Length > 0)
        {
            matches.Add(new BinaryExpression(left, BinaryOperator.In, new ValueList(nonNullLiterals)));
        }

        if (values.Any(IsNullLiteral))
        {
            matches.Add(new UnaryExpression(UnaryOperator.IsNull, left));
        }

        matches.AddRange(values
            .Where(value => !IsNullLiteral(value) && !rules.IsNonNullValue(value))
            .Select(value => rules.BuildNullSafeEqual(left, value)));
        return CombineBalanced(matches, 0, matches.Count);
    }

    private static bool IsNullLiteral(FilterExpression value)
        => value is Literal { Type: LiteralType.Null };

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
