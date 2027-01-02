// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.AttributeRules;

internal enum RuleNumberMode
{
    AsStored,
    ExactDecimal
}

// A base-10 number held in CLR decimal. Inputs that decimal would overflow, flush to zero,
// or round past its 28-digit scale fall back to binary double.
internal readonly record struct ExactRuleNumber
{
    private const int MaxDecimalScale = 28;

    // A quotient with more decimals than a double can show is treated as non-terminating.
    private const int MaxTerminatingQuotientScale = 15;

    // A value below this, cut off at 28 decimals, keeps fewer significant digits than a double does.
    private const decimal SmallestPreciseRoundedValue = 0.000000000001m;

    // Dividing by one at full scale drops trailing fractional zeros.
    private const decimal OneAtFullScale = 1.0000000000000000000000000000m;

    public ExactRuleNumber(decimal value) => Value = value == 0m ? 0m : value / OneAtFullScale;

    public decimal Value { get; }

    // Binary field values keep binary arithmetic unless the target needs exact digits.
    public static ExactRuleNumber? FromOperand(object? value) => value switch
    {
        ExactRuleNumber exact => exact,
        double or float => null,
        _ when AttributeRuleExpression.TryParseDecimal(value) is { } parsed && KeepsSourceDigits(parsed, value) => new(parsed),
        _ => null
    };

    public static ExactRuleNumber? FromStoredNumber(object? value) => value switch
    {
        double number => FromBinary(number),
        float number => FromBinary(double.Parse(number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)),
        short number => new(number),
        byte number => new(number),
        _ => null
    };

    public static ExactRuleNumber? FromBinary(double value)
        => decimal.TryParse(
               value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
           && ToDouble(parsed).CompareTo(value) == 0
            ? new(parsed)
            : null;

    public ExactRuleNumber? Calculate(char op, ExactRuleNumber right, RuleNumberMode mode)
    {
        try
        {
            return op switch
            {
                '+' => new(Value + right.Value),
                '-' => new(Value - right.Value),
                '*' => Product(right, mode),
                '/' => Quotient(right, mode),
                _ => null
            };
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    public double ToDouble() => ToDouble(Value);

    public override string ToString() => ToDouble().ToString(CultureInfo.InvariantCulture);

    private ExactRuleNumber? Product(ExactRuleNumber right, RuleNumberMode mode)
    {
        if (Value.Scale + right.Value.Scale <= MaxDecimalScale)
        {
            return new(Value * right.Value);
        }

        var product = Value * right.Value;
        return mode == RuleNumberMode.ExactDecimal && IsPreciseWhenRounded(product) ? new(product) : null;
    }

    private ExactRuleNumber? Quotient(ExactRuleNumber right, RuleNumberMode mode)
    {
        var quotient = new ExactRuleNumber(Value / right.Value);
        if (mode == RuleNumberMode.ExactDecimal)
        {
            return IsPreciseWhenRounded(quotient.Value) || quotient.Value * right.Value == Value ? quotient : null;
        }

        return quotient.Value.Scale <= MaxTerminatingQuotientScale && quotient.Value * right.Value == Value
            ? quotient
            : null;
    }

    private static bool IsPreciseWhenRounded(decimal rounded) => Math.Abs(rounded) >= SmallestPreciseRoundedValue;

    private static bool KeepsSourceDigits(decimal parsed, object? source)
        => (parsed != 0m && parsed.Scale < MaxDecimalScale)
           || (AttributeRuleExpression.TryToDouble(source, out var binary) && ToDouble(parsed).CompareTo(binary) == 0);

    // The built-in decimal to double cast is not correctly rounded for long significands.
    private static double ToDouble(decimal value)
        => double.Parse(value.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
