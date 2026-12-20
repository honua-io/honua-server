// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Rendering;

public static class RasterExpressionEvaluator
{
    private const double DivisionZeroEpsilon = 1e-12;

    public static double[] EvaluatePixel(
        RasterExpression expression,
        Func<string?, int, double> readBand)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(readBand);
        var output = new double[expression.Outputs.Count];
        for (var i = 0; i < output.Length; i++)
        {
            var value = EvaluateNode(expression.Outputs[i], readBand);
            output[i] = double.IsFinite(value) ? value : double.NaN;
        }

        return output;
    }

    public static double EvaluateNode(RasterExpressionNode node, Func<string?, int, double> readBand)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(readBand);
        var result = node switch
        {
            RasterLiteralNode lit => lit.Value,
            RasterBandNode band => readBand(null, band.Band),
            RasterAssetBandNode asset => readBand(asset.Asset, asset.Band),
            RasterUnaryNode unary => EvaluateUnary(unary, readBand),
            RasterBinaryNode binary => EvaluateBinary(binary, readBand),
            RasterCallNode call => EvaluateCall(call, readBand),
            _ => double.NaN,
        };
        return double.IsFinite(result) ? result : double.NaN;
    }

    private static double EvaluateUnary(RasterUnaryNode unary, Func<string?, int, double> readBand)
    {
        var operand = EvaluateNode(unary.Operand, readBand);
        if (!double.IsFinite(operand))
        {
            return double.NaN;
        }

        return unary.Operator switch
        {
            "-" => -operand,
            "~" => operand.CompareTo(0.0) == 0 ? 1.0 : 0.0,
            _ => double.NaN,
        };
    }

    private static double EvaluateBinary(RasterBinaryNode binary, Func<string?, int, double> readBand)
    {
        var left = EvaluateNode(binary.Left, readBand);
        var right = EvaluateNode(binary.Right, readBand);
        if (!double.IsFinite(left) || !double.IsFinite(right))
        {
            return double.NaN;
        }

        return binary.Operator switch
        {
            "+" => left + right,
            "-" => left - right,
            "*" => left * right,
            "/" => Math.Abs(right) < DivisionZeroEpsilon ? double.NaN : left / right,
            "%" => Math.Abs(right) < DivisionZeroEpsilon ? double.NaN : left % right,
            "**" => Math.Pow(left, right),
            "<" => left < right ? 1.0 : 0.0,
            "<=" => left <= right ? 1.0 : 0.0,
            ">" => left > right ? 1.0 : 0.0,
            ">=" => left >= right ? 1.0 : 0.0,
            "==" => left.CompareTo(right) == 0 ? 1.0 : 0.0,
            "!=" => left.CompareTo(right) != 0 ? 1.0 : 0.0,
            "&" => (left.CompareTo(0.0) != 0 && right.CompareTo(0.0) != 0) ? 1.0 : 0.0,
            "|" => (left.CompareTo(0.0) != 0 || right.CompareTo(0.0) != 0) ? 1.0 : 0.0,
            _ => double.NaN,
        };
    }

    private static double EvaluateCall(RasterCallNode call, Func<string?, int, double> readBand)
    {
        if (call.Function == "where")
        {
            var condition = EvaluateNode(call.Arguments[0], readBand);
            if (!double.IsFinite(condition))
            {
                return double.NaN;
            }

            return EvaluateNode(condition.CompareTo(0.0) != 0 ? call.Arguments[1] : call.Arguments[2], readBand);
        }

        var args = new double[call.Arguments.Count];
        for (var i = 0; i < args.Length; i++)
        {
            args[i] = EvaluateNode(call.Arguments[i], readBand);
            if (!double.IsFinite(args[i]))
            {
                return double.NaN;
            }
        }

        return ApplyFunction(call.Function, args);
    }

    private static double ApplyFunction(string name, double[] args) => name switch
    {
        "abs" => Math.Abs(args[0]),
        "sqrt" => args[0] < 0 ? double.NaN : Math.Sqrt(args[0]),
        "log" => args[0] <= 0 ? double.NaN : Math.Log(args[0]),
        "log10" => args[0] <= 0 ? double.NaN : Math.Log10(args[0]),
        "exp" => Math.Exp(args[0]),
        "sin" => Math.Sin(args[0]),
        "cos" => Math.Cos(args[0]),
        "tan" => Math.Tan(args[0]),
        "arcsin" => Math.Asin(args[0]),
        "arccos" => Math.Acos(args[0]),
        "arctan" => Math.Atan(args[0]),
        "floor" => Math.Floor(args[0]),
        "ceil" => Math.Ceiling(args[0]),
        "round" => Math.Round(args[0]),
        "arctan2" => Math.Atan2(args[0], args[1]),
        "min" => Math.Min(args[0], args[1]),
        "max" => Math.Max(args[0], args[1]),
        "clip" => args[1] > args[2] ? double.NaN : Math.Clamp(args[0], args[1], args[2]),
        _ => double.NaN,
    };
}
