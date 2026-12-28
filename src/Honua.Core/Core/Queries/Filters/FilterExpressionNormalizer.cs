// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Queries.Filters;

public static partial class FilterExpressionNormalizer
{
    public const int MaxExpressionDepth = 50;

    public static FilterExpression Normalize(FilterExpression expression, MetadataV2Object resource)
    {
        EnsureWithinMaxDepth(expression);
        return NormalizeCore(expression, FilterFieldSchema.From(resource));
    }

    private static FilterExpression NormalizeCore(FilterExpression expression, FilterFieldSchema schema)
    {
        return expression switch
        {
            BinaryExpression binary => NormalizeBinaryExpression(binary, schema),
            UnaryExpression unary => new UnaryExpression(unary.Operator, NormalizeCore(unary.Operand, schema)),
            // 'with' preserves protocol-scoped flags (SpatialPredicate.Geodesic,
            // SpatialDistancePredicate.DistanceInMeters) that a positional reconstruction would
            // silently reset to their defaults.
            SpatialPredicate spatial => spatial with
            {
                Left = NormalizeCore(spatial.Left, schema),
                Right = NormalizeCore(spatial.Right, schema)
            },
            SpatialDistancePredicate spatialDistance => spatialDistance with
            {
                Left = NormalizeCore(spatialDistance.Left, schema),
                Right = NormalizeCore(spatialDistance.Right, schema),
                Distance = NormalizeCore(spatialDistance.Distance, schema)
            },
            TemporalPredicate temporal => NormalizeTemporalPredicate(temporal, schema),
            ArrayPredicate array => new ArrayPredicate(
                array.Operator,
                NormalizeCore(array.Left, schema),
                NormalizeCore(array.Right, schema)),
            FunctionCall function => new FunctionCall(function.FunctionName,
                function.Arguments.Select(arg => NormalizeCore(arg, schema)).ToArray()),
            ArrayLiteral arrayLiteral => new ArrayLiteral(arrayLiteral.Elements.Select(arg => NormalizeCore(arg, schema)).ToArray()),
            ValueList valueList => new ValueList(valueList.Values.Select(arg => NormalizeCore(arg, schema)).ToArray()),
            _ => expression
        };
    }

    private static BinaryExpression NormalizeBinaryExpression(BinaryExpression binary, FilterFieldSchema schema)
    {
        var left = NormalizeCore(binary.Left, schema);
        var right = NormalizeCore(binary.Right, schema);

        if (binary.Operator is BinaryOperator.Equal or BinaryOperator.NotEqual or
            BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual or
            BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual)
        {
            (left, right) = NormalizeComparisonOperands(left, right, schema);
        }

        if (binary.Operator is BinaryOperator.And or BinaryOperator.Or)
        {
            ValidateBetweenBounds(binary.Operator, left, right);
        }

        if (binary.Operator is BinaryOperator.Like or BinaryOperator.NotLike)
        {
            ValidateLikeOperands(left, right);
        }

        if (binary.Operator is BinaryOperator.In or BinaryOperator.NotIn && left is PropertyReference listProperty && right is ValueList values)
        {
            right = new ValueList(values.Values.Select(value => CoerceComparisonValue(listProperty, value, schema)).ToArray());
        }

        return new BinaryExpression(left, binary.Operator, right);
    }

    private static (FilterExpression Left, FilterExpression Right) NormalizeComparisonOperands(
        FilterExpression left,
        FilterExpression right,
        FilterFieldSchema schema)
    {
        (left, right) = RemoveCaseInsensitivityFromNonStringComparison(left, right, schema);

        if (left is PropertyReference property && IsCoercibleComparisonValue(right))
        {
            return (left, CoerceComparisonValue(property, right, schema));
        }

        if (right is PropertyReference propertyRight && IsCoercibleComparisonValue(left))
        {
            return (CoerceComparisonValue(propertyRight, left, schema), right);
        }

        FilterParserGuard.EnsureCompatibleLiteralComparison(left, right);
        return (left, right);
    }

    private static bool IsCoercibleComparisonValue(FilterExpression expression)
        => expression is Literal
           || expression is UnaryExpression
           {
               Operator: UnaryOperator.Negate,
               Operand: Literal { Type: LiteralType.Number, RawNumericText: { Length: > 0 } }
           };

    private static FilterExpression CoerceComparisonValue(
        PropertyReference property,
        FilterExpression value,
        FilterFieldSchema schema)
    {
        if (value is Literal literal)
        {
            return CoerceLiteral(property, literal, schema);
        }

        if (value is UnaryExpression
            {
                Operator: UnaryOperator.Negate,
                Operand: Literal { Type: LiteralType.Number, RawNumericText: { Length: > 0 } raw }
            } &&
            schema.TryGetFieldType(property.PropertyName, out var fieldType) &&
            fieldType == MetadataV2FieldType.Decimal)
        {
            var negatedRaw = raw.StartsWith('-') ? raw[1..] : "-" + raw;
            return CoerceDecimalLiteral(
                property.PropertyName,
                new Literal(null, LiteralType.Number) { RawNumericText = negatedRaw });
        }

        return value;
    }

    // Case has no meaning for numbers, dates or booleans, and LOWER() on such a column fails in SQL.
    private static (FilterExpression Left, FilterExpression Right) RemoveCaseInsensitivityFromNonStringComparison(
        FilterExpression left,
        FilterExpression right,
        FilterFieldSchema schema)
    {
        if (CaseInsensitiveOperand(left) is PropertyReference property
            && CaseInsensitiveOperand(right) is Literal literal
            && IsNonStringField(property, schema))
        {
            return (property, literal);
        }

        if (CaseInsensitiveOperand(left) is Literal literalLeft
            && CaseInsensitiveOperand(right) is PropertyReference propertyRight
            && IsNonStringField(propertyRight, schema))
        {
            return (literalLeft, propertyRight);
        }

        return (left, right);
    }

    private static FilterExpression? CaseInsensitiveOperand(FilterExpression expression)
        => expression is FunctionCall { Arguments: [var operand] } function
            && function.FunctionName.Equals("CASEI", StringComparison.OrdinalIgnoreCase)
                ? operand
                : null;

    private static bool IsNonStringField(PropertyReference property, FilterFieldSchema schema)
        => schema.TryGetFieldType(property.PropertyName, out var fieldType)
            && fieldType != MetadataV2FieldType.String;

    private static void ValidateBetweenBounds(BinaryOperator op, FilterExpression left, FilterExpression right)
    {
        if (left is not BinaryExpression { Left: PropertyReference lowerProp } lowerExpr
            || right is not BinaryExpression { Left: PropertyReference upperProp } upperExpr
            || !string.Equals(lowerProp.PropertyName, upperProp.PropertyName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var isBetweenPair = (op == BinaryOperator.And
                && lowerExpr.Operator == BinaryOperator.GreaterThanOrEqual
                && upperExpr.Operator == BinaryOperator.LessThanOrEqual)
            || (op == BinaryOperator.Or
                && lowerExpr.Operator == BinaryOperator.LessThan
                && upperExpr.Operator == BinaryOperator.GreaterThan);

        if (isBetweenPair)
        {
            FilterParserGuard.EnsureCompatibleLiteralComparison(lowerExpr.Right, upperExpr.Right);
        }
    }

    private static void ValidateLikeOperands(FilterExpression left, FilterExpression right)
    {
        if (left is Literal { Type: not (LiteralType.Text or LiteralType.Null) })
        {
            throw new ArgumentException("LIKE requires a string operand.");
        }

        if (right is Literal { Type: not (LiteralType.Text or LiteralType.Null) })
        {
            throw new ArgumentException("LIKE pattern must be a string literal.");
        }
    }

    private static TemporalPredicate NormalizeTemporalPredicate(TemporalPredicate temporal, FilterFieldSchema schema)
    {
        EnsureTemporalOperand(temporal.Left, temporal.Right, schema);
        EnsureTemporalOperand(temporal.Right, temporal.Left, schema);
        return new TemporalPredicate(
            temporal.Operator,
            NormalizeCore(temporal.Left, schema),
            NormalizeCore(temporal.Right, schema));
    }

    // Against a literal the property is compared with a timestamp parameter, which only date and
    // time columns support. Property-to-property comparisons are cast by the provider and stay open.
    private static void EnsureTemporalOperand(FilterExpression operand, FilterExpression other, FilterFieldSchema schema)
    {
        if (other is Literal or IntervalLiteral &&
            operand is PropertyReference property &&
            schema.TryGetFieldType(property.PropertyName, out var fieldType) &&
            fieldType is not (MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset
                or MetadataV2FieldType.Date or MetadataV2FieldType.Time))
        {
            throw new ArgumentException(
                $"Field '{property.PropertyName}' is not a date or time field and cannot be used with temporal predicates.");
        }
    }

    private static void EnsureWithinMaxDepth(FilterExpression expression)
        => EnsureWithinBounds(expression, maxNodes: int.MaxValue);

    internal static void EnsureWithinBounds(FilterExpression expression, int maxNodes)
    {
        var stack = new Stack<(FilterExpression Expression, int Depth)>();
        stack.Push((expression, 1));
        var visited = 0;

        while (stack.Count > 0)
        {
            var (current, depth) = stack.Pop();
            if (depth > MaxExpressionDepth)
            {
                throw new ArgumentException(
                    $"Filter expression exceeds the maximum nesting depth of {MaxExpressionDepth}.");
            }

            visited++;

            foreach (var child in EnumerateChildren(current))
            {
                stack.Push((child, depth + 1));

                // Every queued node will be visited, so visited + queued is already a lower
                // bound on the tree size. Checking while queuing keeps the work list itself
                // within the cap when a single node has a very large number of children.
                if ((long)visited + stack.Count > maxNodes)
                {
                    throw new ArgumentException(
                        $"Filter expression exceeds the maximum size of {maxNodes} nodes.");
                }
            }
        }
    }

    internal static FilterChildren EnumerateChildren(FilterExpression expression) => expression switch
    {
        BinaryExpression binary => new(binary.Left, binary.Right),
        UnaryExpression unary => new(unary.Operand),
        SpatialPredicate spatial => new(spatial.Left, spatial.Right),
        SpatialDistancePredicate distance => new(distance.Left, distance.Right, distance.Distance),
        TemporalPredicate temporal => new(temporal.Left, temporal.Right),
        ArrayPredicate array => new(array.Left, array.Right),
        FunctionCall function => new(function.Arguments),
        ArrayLiteral literal => new(literal.Elements),
        ValueList values => new(values.Values),
        IntervalLiteral { Start: { } start, End: { } end } => new(start, end),
        IntervalLiteral { Start: { } start } => new(start),
        IntervalLiteral { End: { } end } => new(end),
        _ => default
    };

    // Multiple independent guards walk each tree. Keep fixed operands inline and read lists
    // one element at a time so the node budget still stops a wide expression immediately.
    internal readonly struct FilterChildren
    {
        private readonly FilterExpression? _first;
        private readonly FilterExpression? _second;
        private readonly FilterExpression? _third;
        private readonly IReadOnlyList<FilterExpression>? _list;
        private readonly int _count;

        internal FilterChildren(FilterExpression first)
            => (_first, _count) = (first, 1);

        internal FilterChildren(FilterExpression first, FilterExpression second)
            => (_first, _second, _count) = (first, second, 2);

        internal FilterChildren(FilterExpression first, FilterExpression second, FilterExpression third)
            => (_first, _second, _third, _count) = (first, second, third, 3);

        internal FilterChildren(IReadOnlyList<FilterExpression> list)
            => (_list, _count) = (list, list.Count);

        public Enumerator GetEnumerator() => new(this);

        internal struct Enumerator(FilterChildren children)
        {
            private int _position;

            public bool MoveNext() => ++_position <= children._count;

            public FilterExpression Current => children._list is { } list
                ? list[_position - 1]
                : _position switch
                {
                    1 => children._first!,
                    2 => children._second!,
                    3 => children._third!,
                    _ => throw new InvalidOperationException()
                };
        }
    }

    private static Literal CoerceLiteral(PropertyReference property, Literal literal, FilterFieldSchema schema)
    {
        if (!schema.TryGetFieldType(property.PropertyName, out var fieldType))
        {
            // Typed so a caller fanning one filter across several resources (STAC item
            // search over multiple collections) can tell an unresolvable property apart
            // from an invalid filter. Message is unchanged; UnknownFilterFieldException
            // derives from ArgumentException so existing handlers still map it to a 400.
            throw UnknownFilterFieldException.ForProperty(property.PropertyName);
        }

        if (literal.Type == LiteralType.Null)
        {
            return literal;
        }

        return fieldType switch
        {
            MetadataV2FieldType.String => CoerceStringLiteral(literal),
            MetadataV2FieldType.Uuid => CoerceUuidLiteral(property.PropertyName, literal),
            MetadataV2FieldType.DateTime => CoerceDateTimeLiteral(property.PropertyName, literal),
            MetadataV2FieldType.TimestampOffset => CoerceDateTimeLiteral(property.PropertyName, literal),
            MetadataV2FieldType.Decimal => CoerceDecimalLiteral(property.PropertyName, literal),
            MetadataV2FieldType.Date => CoerceDateLiteral(property.PropertyName, literal),
            MetadataV2FieldType.Time => CoerceTimeLiteral(property.PropertyName, literal),
            MetadataV2FieldType.Boolean => CoerceBooleanLiteral(property.PropertyName, literal),
            MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger or MetadataV2FieldType.Float or MetadataV2FieldType.Double
                => CoerceNumericLiteral(property.PropertyName, literal),
            _ => literal
        };
    }

    private static Literal CoerceStringLiteral(Literal literal)
        => literal.Type is LiteralType.Text or LiteralType.Null
            ? literal
            : new Literal(Convert.ToString(literal.Value, CultureInfo.InvariantCulture), LiteralType.Text);

    private static Literal CoerceUuidLiteral(string propertyName, Literal literal)
    {
        if (literal.Type == LiteralType.Null)
        {
            return literal;
        }

        if (literal.Value is Guid)
        {
            return literal;
        }

        if (literal.Value is string text && Guid.TryParse(text, out var value))
        {
            return new Literal(value, LiteralType.Text);
        }

        throw new ArgumentException($"Field '{propertyName}' expects a UUID value.");
    }

    private static Literal CoerceTimeLiteral(string propertyName, Literal literal)
    {
        if (literal.Type == LiteralType.Null)
        {
            return literal;
        }

        if (literal.Value is TimeOnly)
        {
            return literal;
        }

        if (literal.Value is string text && TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
        {
            return new Literal(value, LiteralType.Text);
        }

        throw new ArgumentException($"Field '{propertyName}' expects a time value.");
    }

    private static Literal CoerceDateTimeLiteral(string propertyName, Literal literal)
    {
        if (literal.Type == LiteralType.DateTime)
        {
            return literal;
        }

        if (literal.Type == LiteralType.Date && literal.Value is DateOnly dateOnly)
        {
            var timestamp = dateOnly.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            return new Literal(new DateTimeOffset(timestamp), LiteralType.DateTime);
        }

        if (literal.Type == LiteralType.Text && literal.Value is string text &&
            IsoDateTimePattern().IsMatch(text) &&
            DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return new Literal(parsed, LiteralType.DateTime);
        }

        throw new ArgumentException($"Field '{propertyName}' expects a datetime value.");
    }

    private static Literal CoerceDateLiteral(string propertyName, Literal literal)
    {
        if (literal.Type == LiteralType.Date)
        {
            return literal;
        }

        if (literal.Type == LiteralType.DateTime && literal.Value is DateTimeOffset dto)
        {
            return new Literal(DateOnly.FromDateTime(dto.UtcDateTime), LiteralType.Date);
        }

        if (literal.Type == LiteralType.Text && literal.Value is string text &&
            DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return new Literal(parsed, LiteralType.Date);
        }

        throw new ArgumentException($"Field '{propertyName}' expects a date value.");
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(?:[Tt ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:[Zz]|[+-]\d{2}:?\d{2})?)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDateTimePattern();

    private static Literal CoerceBooleanLiteral(string propertyName, Literal literal)
    {
        if (literal.Type == LiteralType.Boolean)
        {
            return literal;
        }

        if (literal.Type == LiteralType.Number)
        {
            bool? value = literal.Value switch
            {
                0 or 0L or 0d or 0f or 0m => false,
                1 or 1L or 1d or 1f or 1m => true,
                _ => null
            };
            if (value.HasValue)
            {
                return new Literal(value.Value, LiteralType.Boolean);
            }
        }

        if (literal.Type == LiteralType.Text && literal.Value is string text &&
            bool.TryParse(text, out var parsed))
        {
            return new Literal(parsed, LiteralType.Boolean);
        }

        throw new ArgumentException($"Field '{propertyName}' expects a boolean value.");
    }

    private static Literal CoerceDecimalLiteral(string propertyName, Literal literal)
    {
        if (literal.Type == LiteralType.Null || literal.Type == LiteralType.Number && literal.Value is int or long or decimal)
        {
            return literal;
        }
        // Parse unquoted numeric literals from their original lexical text so base-10 decimals
        // are not rejected after the parser also boxed them as double for untyped fields.
        if (literal.Type == LiteralType.Number && literal.RawNumericText is { Length: > 0 } rawNumericText)
        {
            var normalizedRaw = NormalizeUnquotedDecimalText(rawNumericText);
            try
            {
                return new Literal(ExactAttributeValues.ParseDecimal(normalizedRaw), LiteralType.Number);
            }
            catch (Exception exception) when (exception is ArgumentException or ExactValueRangeException)
            {
                // Reject malformed or rounded values using the field-specific diagnostic below.
            }
        }
        // Quote exact decimal literals: untyped parsers can already have rounded a floating point number.
        if (literal.Type == LiteralType.Text && literal.Value is string text)
        {
            try
            {
                return new Literal(ExactAttributeValues.ParseDecimal(text), LiteralType.Number);
            }
            catch (Exception exception) when (exception is ArgumentException or ExactValueRangeException)
            {
                // Reject malformed or rounded values using the field-specific diagnostic below.
            }
        }
        throw new ArgumentException($"Field '{propertyName}' expects an exact decimal value; use a quoted decimal literal.");
    }

    private static string NormalizeUnquotedDecimalText(string raw)
    {
        if (raw.StartsWith('.'))
        {
            return "0" + raw;
        }

        if (raw.StartsWith("-.", StringComparison.Ordinal))
        {
            return "-0" + raw[1..];
        }

        return raw;
    }

    private static Literal CoerceNumericLiteral(string propertyName, Literal literal)
    {
        if (literal.Type == LiteralType.Number)
        {
            return literal;
        }

        // Untyped FES literals (and CQL2 string literals) arrive as Text so a string
        // field keeps their lexical form; a numeric field takes their numeric value.
        if (literal.Type == LiteralType.Text && literal.Value is string text)
        {
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
            {
                return integer is >= int.MinValue and <= int.MaxValue
                    ? new Literal((int)integer, LiteralType.Number)
                    : new Literal(integer, LiteralType.Number);
            }

            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) &&
                double.IsFinite(real))
            {
                return new Literal(real, LiteralType.Number);
            }
        }

        throw new ArgumentException($"Field '{propertyName}' expects a numeric value.");
    }

}
