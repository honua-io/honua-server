// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Infrastructure.Filtering;

// The parser refuses arithmetic and scalar functions as a condition, but it cannot know a field's type, and it accepts
// every conditional function whatever its arguments return.
internal static class GeoServicesBooleanExpression
{
    internal static bool IsBoolean(FilterExpression expression, MetadataV2Object callerResource)
        => expression switch
        {
            PropertyReference field => callerResource.FindVisibleSchemaField(field.PropertyName)?.Type == MetadataV2FieldType.Boolean,
            UnaryExpression { Operator: UnaryOperator.Not } negation => IsBoolean(negation.Operand, callerResource),
            BinaryExpression { Operator: BinaryOperator.And or BinaryOperator.Or } combined
                => IsBoolean(combined.Left, callerResource) && IsBoolean(combined.Right, callerResource),
            FunctionCall function => IsBooleanFunction(function, callerResource),
            _ => FilterPredicateValidation.IsGeoServicesSqlBooleanExpression(expression),
        };

    private static bool IsBooleanFunction(FunctionCall function, MetadataV2Object callerResource)
    {
        var arguments = function.Arguments;
        return function.FunctionName.ToUpperInvariant() switch
        {
            "COALESCE" or "NULLIF" => ReturnsBoolean(arguments, callerResource),
            "IIF" => arguments.Count == 3
                && IsBoolean(arguments[0], callerResource)
                && ReturnsBoolean(arguments.Skip(1), callerResource),
            "CASE" => IsBooleanCase(arguments, callerResource),
            _ => FilterPredicateValidation.IsGeoServicesSqlBooleanExpression(function),
        };
    }

    // The arguments are condition and result pairs, then the ELSE result when their count is odd.
    private static bool IsBooleanCase(IReadOnlyList<FilterExpression> arguments, MetadataV2Object callerResource)
    {
        var pairedCount = arguments.Count - (arguments.Count % 2);
        var conditions = arguments.Where((_, index) => index < pairedCount && index % 2 == 0);
        var results = arguments.Where((_, index) => index >= pairedCount || index % 2 == 1);
        return conditions.All(condition => IsBoolean(condition, callerResource))
            && ReturnsBoolean(results, callerResource);
    }

    // NULL takes the type of the other results, so at least one of them has to be a typed boolean.
    private static bool ReturnsBoolean(IEnumerable<FilterExpression> results, MetadataV2Object callerResource)
    {
        var typedResults = results.Where(static result => result is not Literal { Type: LiteralType.Null }).ToArray();
        return typedResults.Length > 0 && typedResults.All(result => IsBoolean(result, callerResource));
    }
}
