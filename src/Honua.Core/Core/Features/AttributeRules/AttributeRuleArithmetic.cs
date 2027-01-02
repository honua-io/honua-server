// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.AttributeRules;

// Exact base-10 arithmetic where both operands allow it, binary double otherwise.
// Every operation returns null when an operand is not a usable number.
internal readonly record struct AttributeRuleArithmetic(RuleNumberMode Mode)
{
    private const int MaxRoundingDigits = 15;

    // Deliberately far tighter than any realistic divisor: it only catches an exact zero or what
    // is left of one after binary cancellation, which would otherwise produce Infinity or NaN.
    private const double DivisionByZeroEpsilon = 1e-12;

    public object? Calculate(object? left, object? right, char op)
    {
        if (!AttributeRuleExpression.TryToDouble(left, out var l) || !AttributeRuleExpression.TryToDouble(right, out var r)
            || (op == '/' && Math.Abs(r) <= DivisionByZeroEpsilon))
        {
            return null;
        }

        if (ExactRuleNumber.FromOperand(left) is { } exactLeft
            && ExactRuleNumber.FromOperand(right) is { } exactRight
            && exactLeft.Calculate(op, exactRight, Mode) is { } exact)
        {
            return exact;
        }

        return op switch
        {
            '+' => l + r,
            '-' => l - r,
            '*' => l * r,
            _ => l / r
        };
    }

    public static object? Transform(
        object? value, Func<decimal, decimal> exactOperation, Func<double, double> binaryOperation)
    {
        if (ExactRuleNumber.FromOperand(value) is { } exact)
        {
            return new ExactRuleNumber(exactOperation(exact.Value));
        }

        return AttributeRuleExpression.TryToDouble(value, out var number) ? binaryOperation(number) : null;
    }

    public static object? Round(object? value, object? digits)
    {
        if (!AttributeRuleExpression.TryToDouble(digits, out var requested) || (int)requested is < 0 or > MaxRoundingDigits)
        {
            return null;
        }

        var rounded = Transform(
            value,
            number => Math.Round(number, (int)requested, MidpointRounding.AwayFromZero),
            number => Math.Round(number, (int)requested, MidpointRounding.AwayFromZero));
        return rounded is double binary && ExactRuleNumber.FromBinary(binary) is { } exact ? exact : rounded;
    }
}
