// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Queries.Filters;

namespace Honua.Infrastructure.Filtering;

internal sealed partial class Cql2FilterProcessor
{
    private static FilterExpression? TryFoldCollectionMembership(
        BinaryExpression binary,
        string? collectionId)
    {
        if (binary.Operator is not (BinaryOperator.In or BinaryOperator.NotIn) ||
            !IsCollectionReference(binary.Left) ||
            binary.Right is not ValueList list)
        {
            return null;
        }

        var hasNull = false;
        var matched = false;
        var target = collectionId ?? string.Empty;
        foreach (var item in list.Values)
        {
            if (item is Literal { Type: LiteralType.Null })
            {
                hasNull = true;
                continue;
            }

            if (item is not Literal { Value: { } value })
            {
                return null;
            }

            if (string.Equals(target, Convert.ToString(value, CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                matched = true;
            }
        }

        if (!matched && hasNull)
        {
            return null;
        }

        var isMatch = binary.Operator == BinaryOperator.In ? matched : !matched;
        return isMatch ? AlwaysTruePredicate() : AlwaysFalsePredicate();
    }
}
