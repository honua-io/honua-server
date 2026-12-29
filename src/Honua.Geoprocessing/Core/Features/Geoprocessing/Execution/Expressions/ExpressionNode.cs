// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Geoprocessing.Execution.Expressions;

internal abstract class ExpressionNode
{
    public abstract object? Evaluate(IExpressionContext context);
}

internal sealed class LiteralNode(object? value) : ExpressionNode
{
    public object? Value { get; } = value;

    public override object? Evaluate(IExpressionContext context) => Value;
}

internal sealed class FieldNode(string name) : ExpressionNode
{
    public string Name { get; } = name;

    public override object? Evaluate(IExpressionContext context)
        => context.TryGetField(Name, out var value) ? value : null;
}

internal sealed class UnaryNode(ExpressionTokenKind op, ExpressionNode operand) : ExpressionNode
{
    public override object? Evaluate(IExpressionContext context)
    {
        var value = operand.Evaluate(context);
        return op switch
        {
            ExpressionTokenKind.Minus => -ExpressionValues.ToNumber(value),
            ExpressionTokenKind.Not => !ExpressionValues.ToBool(value),
            _ => throw new ExpressionEvaluationException($"unsupported unary operator '{op}'"),
        };
    }
}

internal sealed class BinaryNode(ExpressionTokenKind op, ExpressionNode left, ExpressionNode right) : ExpressionNode
{
    public ExpressionTokenKind Op { get; } = op;

    public ExpressionNode Left { get; } = left;

    public ExpressionNode Right { get; } = right;

    public override object? Evaluate(IExpressionContext context)
    {
        // Unwind left-skewed binary chains iteratively so flat expressions never overflow the stack.
        var tail = new Stack<BinaryNode>();
        ExpressionNode current = this;
        while (current is BinaryNode binary)
        {
            tail.Push(binary);
            current = binary.Left;
        }

        var acc = current.Evaluate(context);
        while (tail.Count > 0)
        {
            var binary = tail.Pop();
            acc = binary.EvaluateStep(acc, context);
        }

        return acc;
    }

    private object? EvaluateStep(object? leftValue, IExpressionContext context)
        => Op switch
        {
            ExpressionTokenKind.AndAnd => ExpressionValues.ToBool(leftValue) && ExpressionValues.ToBool(Right.Evaluate(context)),
            ExpressionTokenKind.OrOr => ExpressionValues.ToBool(leftValue) || ExpressionValues.ToBool(Right.Evaluate(context)),
            ExpressionTokenKind.EqualEqual or ExpressionTokenKind.NotEqual
                or ExpressionTokenKind.LessThan or ExpressionTokenKind.LessEqual
                or ExpressionTokenKind.GreaterThan or ExpressionTokenKind.GreaterEqual =>
                ApplyComparison(Op, leftValue, Right.Evaluate(context)),
            _ => ApplyArithmetic(Op, leftValue, Right.Evaluate(context)),
        };

    private static object ApplyArithmetic(ExpressionTokenKind op, object? l, object? r)
    {
        switch (op)
        {
            case ExpressionTokenKind.Plus:
                // '+' is overloaded: string concatenation when either side is a
                // string, numeric addition otherwise.
                if (l is string || r is string)
                {
                    var leftStr = ExpressionEngine.ToInvariantString(l);
                    var rightStr = ExpressionEngine.ToInvariantString(r);
                    if ((long)leftStr.Length + rightStr.Length > ExpressionFunctions.MaxOutputStringLength)
                    {
                        throw new ExpressionEvaluationException(
                            $"String concatenation exceeds maximum output length of {ExpressionFunctions.MaxOutputStringLength} characters.");
                    }

                    return leftStr + rightStr;
                }

                return ExpressionValues.ToNumber(l) + ExpressionValues.ToNumber(r);
            case ExpressionTokenKind.Minus:
                return ExpressionValues.ToNumber(l) - ExpressionValues.ToNumber(r);
            case ExpressionTokenKind.Star:
                return ExpressionValues.ToNumber(l) * ExpressionValues.ToNumber(r);
            case ExpressionTokenKind.Slash:
                {
                    var divisor = ExpressionValues.ToNumber(r);
                    if (divisor == 0d)
                    {
                        throw new ExpressionEvaluationException("division by zero");
                    }

                    return ExpressionValues.ToNumber(l) / divisor;
                }
            case ExpressionTokenKind.Percent:
                {
                    var divisor = ExpressionValues.ToNumber(r);
                    if (divisor == 0d)
                    {
                        throw new ExpressionEvaluationException("modulo by zero");
                    }

                    return ExpressionValues.ToNumber(l) % divisor;
                }
            default:
                throw new ExpressionEvaluationException($"unsupported binary operator '{op}'");
        }
    }

    private static bool ApplyComparison(ExpressionTokenKind op, object? l, object? r)
        => op switch
        {
            ExpressionTokenKind.EqualEqual => ExpressionValues.AreEqual(l, r),
            ExpressionTokenKind.NotEqual => !ExpressionValues.AreEqual(l, r),
            ExpressionTokenKind.LessThan => ExpressionValues.TryCompare(l, r) < 0,
            ExpressionTokenKind.LessEqual => ExpressionValues.TryCompare(l, r) <= 0,
            ExpressionTokenKind.GreaterThan => ExpressionValues.TryCompare(l, r) > 0,
            ExpressionTokenKind.GreaterEqual => ExpressionValues.TryCompare(l, r) >= 0,
            _ => throw new ExpressionEvaluationException($"unsupported binary operator '{op}'"),
        };
}

internal sealed class ConditionalNode(ExpressionNode condition, ExpressionNode whenTrue, ExpressionNode whenFalse) : ExpressionNode
{
    public override object? Evaluate(IExpressionContext context)
        => ExpressionValues.ToBool(condition.Evaluate(context))
            ? whenTrue.Evaluate(context)
            : whenFalse.Evaluate(context);
}

internal sealed class FunctionNode(string name, IReadOnlyList<ExpressionNode> arguments) : ExpressionNode
{
    public string Name { get; } = name;

    public IReadOnlyList<ExpressionNode> Arguments { get; } = arguments;

    public override object? Evaluate(IExpressionContext context)
        => ExpressionFunctions.Invoke(Name, Arguments, context);
}

internal static class ExpressionValues
{
    public static double ToNumber(object? value)
    {
        if (TryToNumber(value, out var number))
        {
            return number;
        }

        return value switch
        {
            null => throw new ExpressionEvaluationException("cannot use null in an arithmetic/numeric context"),
            string s => throw new ExpressionEvaluationException($"value '{s}' is not numeric"),
            _ => throw new ExpressionEvaluationException($"value of type {value.GetType().Name} is not numeric"),
        };
    }

    public static bool TryToNumber(object? value, out double result)
    {
        switch (value)
        {
            case double d: result = d; return true;
            case float f: result = f; return true;
            case int i: result = i; return true;
            case long l: result = l; return true;
            case short sh: result = sh; return true;
            case byte by: result = by; return true;
            case decimal m: result = (double)m; return true;
            case bool b: result = b ? 1d : 0d; return true;
            case DateTimeOffset dto: result = dto.ToUnixTimeMilliseconds(); return true;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                && double.IsFinite(parsed):
                result = parsed; return true;
            default:
                result = 0d; return false;
        }
    }

    public static bool ToBool(object? value) => value switch
    {
        null => false,
        bool b => b,
        double d => d != 0d,
        float f => f != 0f,
        int i => i != 0,
        long l => l != 0,
        short sh => sh != 0,
        byte by => by != 0,
        decimal m => m != 0m,
        string s => s.Length > 0 && !string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) && s != "0",
        _ => true,
    };

    public static bool AreEqual(object? left, object? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (TryToNumber(left, out var ln) && TryToNumber(right, out var rn))
        {
            // Intentional exact equality: this backs the expression language's `==`/`!=`
            // operators, which follow the same exact-numeric-equality semantics as the
            // CQL2/OData `=` filter operators elsewhere in this codebase (pushed down to
            // SQL `=`, see Cql2Parser/ODataFilterParser) rather than a tolerance compare.
            // A tolerance here would make identical-looking field values compare unequal
            // to their own literal, which is the opposite of what "==" means to a caller.
            return ln <= rn && ln >= rn;
        }

        return string.Equals(
            ExpressionEngine.ToInvariantString(left),
            ExpressionEngine.ToInvariantString(right),
            StringComparison.Ordinal);
    }

    public static int? TryCompare(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return null;
        }

        if (TryToNumber(left, out var ln) && TryToNumber(right, out var rn))
        {
            if (double.IsNaN(ln) || double.IsNaN(rn))
            {
                return null;
            }

            return ln.CompareTo(rn);
        }

        return string.CompareOrdinal(
            ExpressionEngine.ToInvariantString(left),
            ExpressionEngine.ToInvariantString(right));
    }

    public static int Compare(object? left, object? right)
        => TryCompare(left, right) ?? throw new ExpressionEvaluationException("cannot order NaN values");
}
