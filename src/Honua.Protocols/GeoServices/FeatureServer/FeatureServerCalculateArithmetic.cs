// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private sealed partial class CalcSqlExpressionParser
    {
        // Decimal arithmetic always throws on overflow; report it as an expression error instead of a 500.
        private static decimal? ComputeWithinRange(TokenKind operation, decimal left, decimal right)
        {
            try
            {
                return operation switch
                {
                    TokenKind.Plus => left + right,
                    TokenKind.Minus => left - right,
                    TokenKind.Star => left * right,
                    TokenKind.Slash => left / right,
                    TokenKind.Percent => left % right,
                    _ => throw new ArgumentOutOfRangeException(nameof(operation))
                };
            }
            catch (OverflowException)
            {
                return null;
            }
        }

        private readonly record struct CalcEvalResult(object? Value, string? Error)
        {
            public bool Succeeded => Error is null;
            public static CalcEvalResult Ok(object? value) => new(value, null);
            public static CalcEvalResult Fail(string? error) => new(null, error ?? "Expression evaluation failed.");
        }

        private static string? AppendConcatOperand(
            System.Text.StringBuilder builder,
            object? operand,
            string context)
        {
            var text = operand?.ToString() ?? string.Empty;
            if (text.Length > MaxOutputStringLength || builder.Length > MaxOutputStringLength - text.Length)
            {
                return $"{context} exceeds the maximum length of {MaxOutputStringLength} characters.";
            }

            builder.Append(text);
            return null;
        }

        private CalcEvalResult ConsumeConcatChain(object? initialValue)
        {
            System.Text.StringBuilder? builder = null;
            if (!_validationOnly)
            {
                builder = new System.Text.StringBuilder();
                if (AppendConcatOperand(builder, initialValue, "String concatenation") is { } initialError)
                {
                    return CalcEvalResult.Fail(initialError);
                }
            }

            while (_current.Kind == TokenKind.Concat)
            {
                Advance();
                if (!TryParseAdditive(out var right, out var rightError))
                {
                    return CalcEvalResult.Fail(rightError);
                }

                if (builder is not null && AppendConcatOperand(builder, right, "String concatenation") is { } concatError)
                {
                    return CalcEvalResult.Fail(concatError);
                }
            }

            return CalcEvalResult.Ok(builder?.ToString());
        }

        private CalcEvalResult ApplyConcatFunction(List<object?> arguments)
        {
            if (_validationOnly)
            {
                return CalcEvalResult.Ok(null);
            }

            var builder = new System.Text.StringBuilder();
            foreach (var argument in arguments)
            {
                if (AppendConcatOperand(builder, argument, "CONCAT result") is { } concatError)
                {
                    return CalcEvalResult.Fail(concatError);
                }
            }

            return CalcEvalResult.Ok(builder.ToString());
        }
    }
}
