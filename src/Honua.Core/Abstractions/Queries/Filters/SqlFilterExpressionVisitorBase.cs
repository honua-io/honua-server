// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Queries.Filters;

// Concurrent translations must not share this visitor because its parameter state is mutable.
public abstract class SqlFilterExpressionVisitorBase
{
    // The depth cap is duplicated because this assembly cannot reference Core, and it stops a deep filter from overflowing the stack.
    public const int MaxExpressionDepth = 50;
    public const int MaxParameterCount = 2000;

    private readonly List<object?> _parameters = [];
    private int _paramIndex;
    private int _depth;

    protected SqlFilterExpressionVisitorBase(ISqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        Dialect = dialect;
    }

    protected ISqlDialect Dialect { get; }

    public SqlFragment Translate(FilterExpression filter, FilterTranslationContext context)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ValidateFilterBeforeTranslate(filter);
        _paramIndex = 0;
        _depth = 0;
        _parameters.Clear();

        var sql = TranslateExpression(filter, context);
        // The scoped translator can translate more than one independent fragment in a
        // request (for example enforced and caller filters). Snapshot the parameters so
        // resetting this visitor for the next translation cannot mutate an earlier result.
        return new SqlFragment(sql, _parameters.ToArray())
        {
            Dialect = Dialect.Name,
            SourceExpression = filter
        };
    }

    protected virtual void ValidateFilterBeforeTranslate(FilterExpression filter)
    {
    }

    protected string TranslateExpression(FilterExpression filter, FilterTranslationContext context)
    {
        try
        {
            if (++_depth > MaxExpressionDepth)
            {
                throw new ArgumentException(
                    $"Filter expression exceeds the maximum nesting depth of {MaxExpressionDepth}.");
            }

            return filter switch
            {
                BinaryExpression bin => TranslateBinary(bin, context),
                UnaryExpression un => TranslateUnary(un, context),
                PropertyReference prop => TranslateProperty(prop, context),
                Literal lit => TranslateLiteral(lit),
                SpatialPredicate spatial => TranslateSpatial(spatial, context),
                SpatialDistancePredicate spatialDistance => TranslateSpatialDistance(spatialDistance, context),
                TemporalPredicate temporal => TranslateTemporal(temporal, context),
                ArrayPredicate array => TranslateArrayPredicate(array, context),
                FunctionCall func => TranslateFunction(func, context),
                IntervalLiteral interval => TranslateIntervalLiteral(interval),
                ArrayLiteral arrayLiteral => TranslateArrayLiteral(arrayLiteral),
                ValueList list => TranslateValueList(list, context),
                _ => TranslateUnknown(filter)
            };
        }
        finally
        {
            _depth--;
        }
    }

    protected string AddParameter(object? value)
    {
        if (_parameters.Count >= MaxParameterCount)
        {
            throw new ArgumentException(
                $"Filter expression exceeds the maximum parameter count of {MaxParameterCount}.");
        }

        _parameters.Add(value);
        var prefix = Dialect.ParameterPrefix;
        var placeholder = prefix == "$"
            // DuckDB positional parameters are 1-based.
            ? $"${_paramIndex + 1}"
            : $"{prefix}p{_paramIndex}";

        _paramIndex++;
        return placeholder;
    }

    protected virtual string TranslateLiteral(Literal literal)
    {
        ArgumentNullException.ThrowIfNull(literal);
        return literal.Type == LiteralType.Null ? "NULL" : AddParameter(literal.Value);
    }

    protected virtual string TranslateValueList(ValueList valueList, FilterTranslationContext context)
    {
        ArgumentNullException.ThrowIfNull(valueList);
        if (valueList.Values.Count == 0)
        {
            throw new ArgumentException("Value list must contain at least one value.");
        }

        var values = valueList.Values.Select(v => TranslateExpression(v, context));
        return $"({string.Join(", ", values)})";
    }

    protected static string? TryMapStandardBinaryOperator(BinaryOperator op) => op switch
    {
        BinaryOperator.And => "AND",
        BinaryOperator.Or => "OR",
        BinaryOperator.Equal => "=",
        BinaryOperator.NotEqual => "<>",
        BinaryOperator.LessThan => "<",
        BinaryOperator.LessThanOrEqual => "<=",
        BinaryOperator.GreaterThan => ">",
        BinaryOperator.GreaterThanOrEqual => ">=",
        BinaryOperator.Like => "LIKE",
        BinaryOperator.NotLike => "NOT LIKE",
        BinaryOperator.In => "IN",
        BinaryOperator.NotIn => "NOT IN",
        BinaryOperator.Add => "+",
        BinaryOperator.Subtract => "-",
        BinaryOperator.Multiply => "*",
        BinaryOperator.Divide => "/",
        BinaryOperator.Modulo => "%",
        _ => null
    };

    protected static bool IsComparisonOperator(BinaryOperator op) => op is
        BinaryOperator.Equal or BinaryOperator.NotEqual or
        BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual or
        BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual or
        BinaryOperator.Like or BinaryOperator.NotLike or
        BinaryOperator.In or BinaryOperator.NotIn;

    protected static string WrapComparisonOperand(FilterExpression expression, string sql) => expression switch
    {
        BinaryExpression { Operator: var op } when IsComparisonOperator(op) => $"({sql})",
        UnaryExpression { Operator: UnaryOperator.IsNull or UnaryOperator.IsNotNull or UnaryOperator.Not } => $"({sql})",
        SpatialDistancePredicate or TemporalPredicate or ArrayPredicate => $"({sql})",
        _ => sql
    };

    protected static string WrapNullTestOperand(FilterExpression expression, string sql) => expression switch
    {
        UnaryExpression { Operator: UnaryOperator.Not } => $"({sql})",
        BinaryExpression { Operator: var op } when IsComparisonOperator(op) => $"({sql})",
        SpatialDistancePredicate or TemporalPredicate or ArrayPredicate => $"({sql})",
        _ => sql
    };

    protected abstract string TranslateBinary(BinaryExpression binary, FilterTranslationContext context);

    protected abstract string TranslateUnary(UnaryExpression unary, FilterTranslationContext context);

    protected abstract string TranslateProperty(PropertyReference property, FilterTranslationContext context);

    protected abstract string TranslateSpatial(SpatialPredicate spatial, FilterTranslationContext context);

    protected abstract string TranslateSpatialDistance(SpatialDistancePredicate spatial, FilterTranslationContext context);

    protected virtual string TranslateTemporal(TemporalPredicate temporal, FilterTranslationContext context)
        => throw UnsupportedExpression(temporal);

    protected virtual string TranslateArrayPredicate(ArrayPredicate array, FilterTranslationContext context)
        => throw UnsupportedExpression(array);

    // LOWER is standard SQL, so every provider can evaluate case-insensitive comparisons
    // (CQL2 CASEI, FES matchCase="false") without its own function translation.
    protected virtual string TranslateFunction(FunctionCall function, FilterTranslationContext context)
        => function is { Arguments: [var operand] } && IsCaseFoldingFunction(function.FunctionName)
            ? $"LOWER({TranslateExpression(operand, context)})"
            : throw UnsupportedExpression(function);

    private static bool IsCaseFoldingFunction(string name)
        => name.Equals("LOWER", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CASEI", StringComparison.OrdinalIgnoreCase);

    protected virtual string TranslateIntervalLiteral(IntervalLiteral interval)
        => throw UnsupportedExpression(interval);

    protected virtual string TranslateArrayLiteral(ArrayLiteral arrayLiteral)
        => throw UnsupportedExpression(arrayLiteral);

    protected virtual string TranslateUnknown(FilterExpression filter)
        => throw UnsupportedExpression(filter);

    private NotSupportedException UnsupportedExpression(FilterExpression filter)
        => new($"Filter expression '{filter.GetType().Name}' is not supported by the {Dialect.Name} provider.");
}
