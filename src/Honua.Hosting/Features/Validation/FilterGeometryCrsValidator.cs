// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;

namespace Honua.Infrastructure.Validation;

internal static class FilterGeometryCrsValidator
{
    public static bool HasExplicitCrs(GeometryLiteral geometry)
    {
        if (string.IsNullOrWhiteSpace(geometry.OriginalFormat))
        {
            return false;
        }

        if (geometry.OriginalFormat.Contains("SRID=", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var trimmed = geometry.OriginalFormat.TrimStart();
        return trimmed.StartsWith('{') &&
               geometry.OriginalFormat.Contains("\"crs\"", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlySet<int> GetExplicitGeometrySrids(FilterExpression filterExpression)
    {
        ArgumentNullException.ThrowIfNull(filterExpression);

        var srids = new HashSet<int>();
        CollectExplicitGeometrySrids(filterExpression, srids);
        return srids;
    }

    private static void CollectExplicitGeometrySrids(
        FilterExpression filterExpression,
        ISet<int> explicitSrids)
    {
        switch (filterExpression)
        {
            case GeometryLiteral geometry when HasExplicitCrs(geometry) && geometry.Srid > 0:
                explicitSrids.Add(geometry.Srid);
                break;
            case BinaryExpression binary:
                CollectExplicitGeometrySrids(binary.Left, explicitSrids);
                CollectExplicitGeometrySrids(binary.Right, explicitSrids);
                break;
            case UnaryExpression unary:
                CollectExplicitGeometrySrids(unary.Operand, explicitSrids);
                break;
            case SpatialPredicate spatial:
                CollectExplicitGeometrySrids(spatial.Left, explicitSrids);
                CollectExplicitGeometrySrids(spatial.Right, explicitSrids);
                break;
            case SpatialDistancePredicate spatialDistance:
                CollectExplicitGeometrySrids(spatialDistance.Left, explicitSrids);
                CollectExplicitGeometrySrids(spatialDistance.Right, explicitSrids);
                CollectExplicitGeometrySrids(spatialDistance.Distance, explicitSrids);
                break;
            case TemporalPredicate temporal:
                CollectExplicitGeometrySrids(temporal.Left, explicitSrids);
                CollectExplicitGeometrySrids(temporal.Right, explicitSrids);
                break;
            case ArrayPredicate array:
                CollectExplicitGeometrySrids(array.Left, explicitSrids);
                CollectExplicitGeometrySrids(array.Right, explicitSrids);
                break;
            case FunctionCall functionCall:
                CollectExplicitGeometrySrids(functionCall.Arguments, explicitSrids);
                break;
            case ArrayLiteral arrayLiteral:
                CollectExplicitGeometrySrids(arrayLiteral.Elements, explicitSrids);
                break;
            case ValueList valueList:
                CollectExplicitGeometrySrids(valueList.Values, explicitSrids);
                break;
        }
    }

    private static void CollectExplicitGeometrySrids(
        IReadOnlyList<FilterExpression> expressions,
        ISet<int> explicitSrids)
    {
        foreach (var expression in expressions)
        {
            CollectExplicitGeometrySrids(expression, explicitSrids);
        }
    }
}
