// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.Raster.Rendering;

internal static partial class RasterExpressionParser
{
    internal static readonly IReadOnlyDictionary<string, int> FunctionArities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["abs"] = 1,
        ["sqrt"] = 1,
        ["log"] = 1,
        ["log10"] = 1,
        ["exp"] = 1,
        ["sin"] = 1,
        ["cos"] = 1,
        ["tan"] = 1,
        ["arcsin"] = 1,
        ["arccos"] = 1,
        ["arctan"] = 1,
        ["floor"] = 1,
        ["ceil"] = 1,
        ["round"] = 1,
        ["arctan2"] = 2,
        ["min"] = 2,
        ["max"] = 2,
        ["clip"] = 3,
        ["where"] = 3,
    };

    public static RasterExpression Parse(string? infix)
    {
        if (string.IsNullOrWhiteSpace(infix))
        {
            throw new RasterExpressionException("Expression must not be empty.", position: 0);
        }

        if (infix.Length > RasterExpressionLimits.MaxInfixLength)
        {
            throw new RasterExpressionException(
                $"Expression exceeds maximum length of {RasterExpressionLimits.MaxInfixLength} characters.",
                position: RasterExpressionLimits.MaxInfixLength);
        }

        var state = new ParseState(infix);
        var outputs = state.ParseOutputs();
        return new RasterExpression(outputs);
    }

    private sealed partial class ParseState(string text)
    {
        private readonly HashSet<string> _distinctBands = new(StringComparer.OrdinalIgnoreCase);
        private int _pos;
        private int _nodeCount;

        public List<RasterExpressionNode> ParseOutputs()
        {
            var outputs = new List<RasterExpressionNode>(1);
            while (true)
            {
                SkipWhitespace();
                if (_pos >= text.Length)
                {
                    throw Fail("Expected expression.", _pos);
                }

                outputs.Add(ParseOr(depth: 0));
                if (outputs.Count > RasterExpressionLimits.MaxOutputBands)
                {
                    throw Fail($"Expression exceeds maximum of {RasterExpressionLimits.MaxOutputBands} output bands.", _pos);
                }

                SkipWhitespace();
                if (_pos >= text.Length)
                {
                    return outputs;
                }

                if (text[_pos] != ';')
                {
                    throw Fail($"Unexpected character '{text[_pos]}'.", _pos);
                }

                _pos++;
            }
        }

        private RasterExpressionNode ParseOr(int depth)
        {
            CheckDepth(depth);
            var left = ParseAnd(depth);
            while (TryMatchSingle('|'))
            {
                var right = ParseAnd(depth);
                left = CountNode(new RasterBinaryNode("|", left, right));
            }

            return left;
        }

        private RasterExpressionNode ParseAnd(int depth)
        {
            CheckDepth(depth);
            var left = ParseComparison(depth);
            while (TryMatchSingle('&'))
            {
                var right = ParseComparison(depth);
                left = CountNode(new RasterBinaryNode("&", left, right));
            }

            return left;
        }

        private RasterExpressionNode ParseComparison(int depth)
        {
            CheckDepth(depth);
            var left = ParseAdditive(depth);
            var op = TryMatchComparison();
            if (op is null)
            {
                return left;
            }

            var right = ParseAdditive(depth);
            if (TryMatchComparison() is not null)
            {
                throw Fail("Chained comparisons are not supported.", _pos);
            }

            return CountNode(new RasterBinaryNode(op, left, right));
        }

        private RasterExpressionNode ParseAdditive(int depth)
        {
            CheckDepth(depth);
            var left = ParseMultiplicative(depth);
            while (true)
            {
                if (TryMatchSingle('+'))
                {
                    left = CountNode(new RasterBinaryNode("+", left, ParseMultiplicative(depth)));
                }
                else if (TryMatchSingle('-'))
                {
                    left = CountNode(new RasterBinaryNode("-", left, ParseMultiplicative(depth)));
                }
                else
                {
                    return left;
                }
            }
        }

        private RasterExpressionNode ParseMultiplicative(int depth)
        {
            CheckDepth(depth);
            var left = ParseUnary(depth);
            while (true)
            {
                if (TryMatchSingle('*') && !Peek('*'))
                {
                    left = CountNode(new RasterBinaryNode("*", left, ParseUnary(depth)));
                }
                else if (TryMatchSingle('/'))
                {
                    left = CountNode(new RasterBinaryNode("/", left, ParseUnary(depth)));
                }
                else if (TryMatchSingle('%'))
                {
                    left = CountNode(new RasterBinaryNode("%", left, ParseUnary(depth)));
                }
                else
                {
                    return left;
                }
            }
        }

        private RasterExpressionNode ParseUnary(int depth)
        {
            CheckDepth(depth);
            SkipWhitespace();
            if (_pos < text.Length && text[_pos] is '-' or '~')
            {
                var op = text[_pos++].ToString();
                return CountNode(new RasterUnaryNode(op, ParseUnary(depth + 1)));
            }

            return ParsePower(depth);
        }

        private RasterExpressionNode ParsePower(int depth)
        {
            CheckDepth(depth);
            var left = ParsePrimary(depth);
            if (TryMatchToken("**"))
            {
                var right = ParseUnary(depth + 1);
                return CountNode(new RasterBinaryNode("**", left, right));
            }

            return left;
        }

        private RasterExpressionNode ParsePrimary(int depth)
        {
            CheckDepth(depth);
            SkipWhitespace();
            if (_pos >= text.Length)
            {
                throw Fail("Unexpected end of expression.", _pos);
            }

            var ch = text[_pos];
            if (ch == '(')
            {
                return ParseGrouped(depth);
            }

            if (char.IsDigit(ch) || ch == '.')
            {
                return ParseNumber();
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                return ParseIdentifierOrCall(depth);
            }

            throw Fail($"Unexpected character '{ch}'.", _pos);
        }

        private RasterExpressionNode ParseGrouped(int depth)
        {
            var openPos = _pos++;
            var inner = ParseOr(depth + 1);
            SkipWhitespace();
            if (_pos >= text.Length || text[_pos] != ')')
            {
                throw Fail("Expected closing ')'.", openPos);
            }

            _pos++;
            return inner;
        }
    }
}
