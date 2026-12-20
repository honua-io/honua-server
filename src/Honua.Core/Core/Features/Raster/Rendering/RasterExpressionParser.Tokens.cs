// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.Raster.Rendering;

internal static partial class RasterExpressionParser
{
    private sealed partial class ParseState
    {
        private RasterExpressionNode ParseNumber()
        {
            var start = _pos;
            while (_pos < text.Length && (char.IsDigit(text[_pos]) || text[_pos] == '.'))
            {
                _pos++;
            }

            if (_pos < text.Length && text[_pos] is 'e' or 'E')
            {
                _pos++;
                if (_pos < text.Length && text[_pos] is '+' or '-')
                {
                    _pos++;
                }

                while (_pos < text.Length && char.IsDigit(text[_pos]))
                {
                    _pos++;
                }
            }

            var raw = text[start.._pos];
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            {
                throw Fail($"Invalid numeric literal '{raw}'.", start);
            }

            return CountNode(new RasterLiteralNode(value));
        }

        private RasterExpressionNode ParseIdentifierOrCall(int depth)
        {
            var start = _pos;
            while (_pos < text.Length && (char.IsLetterOrDigit(text[_pos]) || text[_pos] == '_'))
            {
                _pos++;
            }

            var name = text[start.._pos];
            SkipWhitespace();
            return _pos < text.Length && text[_pos] == '('
                ? ParseCall(name, start, depth)
                : ParseOperandIdentifier(name, start);
        }

        private RasterExpressionNode ParseCall(string name, int namePos, int depth)
        {
            if (!FunctionArities.TryGetValue(name, out var expectedArity))
            {
                throw Fail($"Unknown function '{name}'.", namePos);
            }

            _pos++;
            var args = ParseArguments(depth);
            if (args.Count != expectedArity)
            {
                throw Fail($"Function '{name}' expects {expectedArity} argument(s), got {args.Count}.", namePos);
            }

            return CountNode(new RasterCallNode(name.ToLowerInvariant(), args));
        }

        private List<RasterExpressionNode> ParseArguments(int depth)
        {
            var args = new List<RasterExpressionNode>(2);
            SkipWhitespace();
            if (_pos < text.Length && text[_pos] == ')')
            {
                _pos++;
                return args;
            }

            while (true)
            {
                args.Add(ParseOr(depth + 1));
                SkipWhitespace();
                if (_pos < text.Length && text[_pos] == ',')
                {
                    _pos++;
                    continue;
                }

                if (_pos < text.Length && text[_pos] == ')')
                {
                    _pos++;
                    return args;
                }

                throw Fail("Expected ',' or ')' in function call.", _pos);
            }
        }

        private RasterExpressionNode ParseOperandIdentifier(string name, int start)
        {
            if (string.Equals(name, "pi", StringComparison.OrdinalIgnoreCase))
            {
                return CountNode(new RasterLiteralNode(Math.PI));
            }

            if (string.Equals(name, "e", StringComparison.OrdinalIgnoreCase))
            {
                return CountNode(new RasterLiteralNode(Math.E));
            }

            if ((name[0] is 'b' or 'B') && ParsePositiveBand(name[1..]) is { } band)
            {
                RegisterBand(name, start);
                return CountNode(new RasterBandNode(band));
            }

            var marker = name.LastIndexOf("_b", StringComparison.OrdinalIgnoreCase);
            if (marker > 0 && ParsePositiveBand(name[(marker + 2)..]) is { } assetBand)
            {
                RegisterBand(name, start);
                return CountNode(new RasterAssetBandNode(name[..marker], assetBand));
            }

            throw Fail($"Unknown identifier '{name}'.", start);
        }

        private void RegisterBand(string key, int pos)
        {
            _distinctBands.Add(key);
            if (_distinctBands.Count > RasterExpressionLimits.MaxDistinctBands)
            {
                throw Fail($"Expression exceeds maximum of {RasterExpressionLimits.MaxDistinctBands} distinct band references.", pos);
            }
        }

        private static int? ParsePositiveBand(string suffix)
            => int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var band) && band >= 1
                ? band
                : null;

        private RasterExpressionNode CountNode(RasterExpressionNode node)
        {
            if (++_nodeCount > RasterExpressionLimits.MaxNodes)
            {
                throw Fail($"Expression exceeds maximum of {RasterExpressionLimits.MaxNodes} AST nodes.", _pos);
            }

            return node;
        }

        private void CheckDepth(int depth)
        {
            if (depth > RasterExpressionLimits.MaxDepth)
            {
                throw Fail($"Expression exceeds maximum depth of {RasterExpressionLimits.MaxDepth}.", _pos);
            }
        }

        private void SkipWhitespace()
        {
            while (_pos < text.Length && char.IsWhiteSpace(text[_pos]))
            {
                _pos++;
            }
        }

        private bool Peek(char ch) => _pos < text.Length && text[_pos] == ch;

        private bool TryMatchSingle(char ch)
        {
            SkipWhitespace();
            if (_pos < text.Length && text[_pos] == ch)
            {
                _pos++;
                return true;
            }

            return false;
        }

        private bool TryMatchToken(string token)
        {
            SkipWhitespace();
            if (text.AsSpan(_pos).StartsWith(token, StringComparison.Ordinal))
            {
                _pos += token.Length;
                return true;
            }

            return false;
        }

        private string? TryMatchComparison()
        {
            SkipWhitespace();
            foreach (var op in new[] { "<=", ">=", "==", "!=", "<", ">" })
            {
                if (text.AsSpan(_pos).StartsWith(op, StringComparison.Ordinal))
                {
                    _pos += op.Length;
                    return op;
                }
            }

            return null;
        }

        private static RasterExpressionException Fail(string message, int pos) => new(message, position: pos);
    }
}
