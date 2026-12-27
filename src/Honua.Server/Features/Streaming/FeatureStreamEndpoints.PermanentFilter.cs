// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Server.Features.Streaming;

internal static partial class FeatureStreamEndpoints
{
    private static FilterExpression[]? TryResolveAcceptedPermanentFilterBranches(
        LayerReadSecurityTarget[] targets,
        IFilterExpressionService filterExpressionService,
        List<FilterExpression> predicates)
    {
        try
        {
            for (var index = 0; index < predicates.Count; index++)
            {
                if (!InMemoryFilterEvaluator.TryValidateStreamingExpression(predicates[index], out _))
                {
                    return null;
                }

                predicates[index] = CanonicalizePermanentFilter(predicates[index], targets[0].Resource);
            }

            // Evaluate each layer's saved filter as an independent branch so many filtered layers
            // do not blow the single-expression OR nesting limit.
            return ResolvePermanentFilterBranches(targets, filterExpressionService);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // A subscription to several layers of one dataset receives a row when any of those layers holds it.
    internal static void AppendPermanentFilterPredicate(
        IReadOnlyList<LayerReadSecurityTarget> targets,
        IFilterExpressionService filterExpressionService,
        List<FilterExpression> predicates)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        var branches = ResolvePermanentFilterBranches(targets, filterExpressionService);
        if (branches.Length == 0)
        {
            return;
        }

        var expression = BuildBalancedOr(branches);

        // The same depth guard as a subscriber filter. Past the limit the
        // evaluator fails closed, and a surrounding NOT would invert that.
        if (InMemoryFilterEvaluator.ExceedsMaxDepth(expression))
        {
            throw new InvalidOperationException(
                $"Saved permanent filter for resource '{targets[0].Resource.Metadata.Id}' exceeds the streaming depth limit.");
        }

        predicates.Add(expression);
    }

    private static FilterExpression[] ResolvePermanentFilterBranches(
        IReadOnlyList<LayerReadSecurityTarget> targets,
        IFilterExpressionService filterExpressionService)
    {
        var resource = targets[0].Resource;
        var expressions = targets
            .Select(target => LayerReadSecurityResolver.RequirePermanentFilterExpression(target, filterExpressionService))
            .ToArray();
        if (expressions.Contains(null))
        {
            return [];
        }

        var branches = new List<FilterExpression>(expressions.Length);
        foreach (var expression in expressions.OfType<FilterExpression>())
        {
            // The same depth guard as a subscriber filter. Past the limit the
            // evaluator fails closed, and a surrounding NOT would invert that.
            if (InMemoryFilterEvaluator.ExceedsMaxDepth(expression))
            {
                throw new InvalidOperationException(
                    $"Saved permanent filter for resource '{resource.Metadata.Id}' exceeds the streaming depth limit.");
            }

            if (!InMemoryFilterEvaluator.TryValidateStreamingExpression(expression, out _))
            {
                throw new InvalidOperationException(
                    $"Saved permanent filter for resource '{resource.Metadata.Id}' cannot be evaluated.");
            }

            branches.Add(CanonicalizePermanentFilter(expression, resource));
        }

        return [.. branches.Distinct()];
    }

    private static FilterExpression BuildBalancedOr(IReadOnlyList<FilterExpression> expressions)
    {
        var level = expressions.ToArray();
        while (level.Length > 1)
        {
            var next = new FilterExpression[(level.Length + 1) / 2];
            var pairCount = level.Length / 2;
            for (var index = 0; index < pairCount; index++)
            {
                next[index] = new BinaryExpression(level[index * 2], BinaryOperator.Or, level[(index * 2) + 1]);
            }

            if ((level.Length & 1) == 1)
            {
                next[^1] = level[^1];
            }

            level = next;
        }

        return level[0];
    }

    private static FilterExpression CanonicalizePermanentFilter(
        FilterExpression expression,
        MetadataV2Object resource)
        => expression switch
        {
            PropertyReference property => ResolvePermanentFilterProperty(property, resource),
            BinaryExpression binary => CanonicalizePermanentFilterBinary(binary, resource),
            UnaryExpression { Operator: UnaryOperator.Negate } unary => IsNegatedIntegerLiteral(unary)
                ? unary
                : throw new InvalidOperationException("Saved permanent filter numeric literal cannot be evaluated consistently."),
            UnaryExpression unary => unary with
            {
                Operand = CanonicalizePermanentFilter(unary.Operand, resource)
            },
            ValueList values => new ValueList(values.Values
                .Select(value => CanonicalizePermanentFilter(value, resource)).ToArray()),
            Literal { Type: LiteralType.Number, Value: not (byte or sbyte or short or ushort or int or uint or long) } =>
                throw new InvalidOperationException("Saved permanent filter numeric literal cannot be evaluated consistently."),
            Literal { Type: LiteralType.Text, Value: not (string or null) } =>
                throw new InvalidOperationException("Saved permanent filter text literal cannot be evaluated consistently."),
            Literal literal when literal.Type is LiteralType.Text or LiteralType.Number or LiteralType.Boolean or LiteralType.Null => literal,
            _ => throw new InvalidOperationException("Saved permanent filter cannot be evaluated consistently.")
        };

    private static BinaryExpression CanonicalizePermanentFilterBinary(
        BinaryExpression binary,
        MetadataV2Object resource)
    {
        if (binary.Operator is not (BinaryOperator.And or BinaryOperator.Or or
            BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.In or BinaryOperator.NotIn))
        {
            throw new InvalidOperationException("Saved permanent filter operator cannot be evaluated consistently.");
        }

        var left = CanonicalizePermanentFilter(binary.Left, resource);
        var right = CanonicalizePermanentFilter(binary.Right, resource);
        if (binary.Operator is BinaryOperator.And or BinaryOperator.Or)
        {
            return binary with { Left = left, Right = right };
        }

        var leftKind = PermanentFilterOperandKind(left, resource);
        var operands = right is ValueList list ? list.Values : [right];
        foreach (var operand in operands)
        {
            var rightKind = PermanentFilterOperandKind(operand, resource);
            if (leftKind != LiteralType.Null && rightKind != LiteralType.Null && leftKind != rightKind)
            {
                throw new InvalidOperationException("Saved permanent filter operand types cannot be evaluated consistently.");
            }
        }

        return binary with { Left = left, Right = right };
    }

    private static LiteralType PermanentFilterOperandKind(FilterExpression expression, MetadataV2Object resource)
        => expression switch
        {
            Literal literal => literal.Type,
            UnaryExpression { Operator: UnaryOperator.Negate } unary when IsNegatedIntegerLiteral(unary) => LiteralType.Number,
            PropertyReference property => resource.SchemaFields.Single(field => field.Name == property.PropertyName).Type switch
            {
                MetadataV2FieldType.String => LiteralType.Text,
                MetadataV2FieldType.Boolean => LiteralType.Boolean,
                _ => LiteralType.Number
            },
            _ => throw new InvalidOperationException("Saved permanent filter operand cannot be evaluated consistently.")
        };

    private static PropertyReference ResolvePermanentFilterProperty(
        PropertyReference property,
        MetadataV2Object resource)
    {
        var fields = resource.SchemaFields.Where(field =>
            string.Equals(field.Name, property.PropertyName, StringComparison.OrdinalIgnoreCase)).ToArray();
        // System fields map to physical SQL columns rather than event attributes.
        // Temporal, UUID and floating-point attributes need SQL type conversions the evaluator does not apply.
        if (property.PropertyName.ToUpperInvariant() is
            "ID" or "OBJECTID" or "OBJECT_ID" or "LAYERID" or "LAYER_ID" or "GEOM" or "GEOMETRY" or "SHAPE")
        {
            throw new InvalidOperationException("Saved permanent filter field cannot be evaluated consistently.");
        }
        if (fields.Length != 1 || fields[0].Type is not
            (MetadataV2FieldType.String or MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger or
             MetadataV2FieldType.Boolean))
        {
            throw new InvalidOperationException("Saved permanent filter field cannot be evaluated consistently.");
        }

        return new PropertyReference(fields[0].Name);
    }

    private static bool IsNegatedIntegerLiteral(UnaryExpression unary)
    {
        FilterExpression current = unary;
        while (current is UnaryExpression { Operator: UnaryOperator.Negate } nested)
        {
            current = nested.Operand;
        }

        return current is Literal
        {
            Type: LiteralType.Number,
            Value: byte or sbyte or short or ushort or int or uint or long
        };
    }
}
