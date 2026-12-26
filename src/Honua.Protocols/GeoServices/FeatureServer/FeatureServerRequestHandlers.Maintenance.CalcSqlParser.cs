// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    // The calculate evaluator accepts only value-producing SQL, so the operation cannot become a general SQL execution surface.
    private sealed partial class CalcSqlExpressionParser
    {
        internal const int MaxNestingDepth = 64;
        internal const int MaxExpressionLength = 64 * 1024;
        internal const int MaxFunctionArguments = 256;
        internal const int MaxOutputStringLength = 64 * 1024;

        private readonly string _expression;
        private readonly IReadOnlyDictionary<string, object?> _attributes;
        private readonly bool _validationOnly;
        private readonly HashSet<string> _sourceFields = new(StringComparer.OrdinalIgnoreCase);
        private int _position;
        private int _depth;
        private Token _current;

        public IReadOnlyCollection<string> SourceFields => _sourceFields;

        public CalcSqlExpressionParser(
            string expression,
            IReadOnlyDictionary<string, object?> attributes,
            bool validationOnly = false)
        {
            _expression = expression;
            _attributes = attributes;
            _validationOnly = validationOnly;
            _current = _expression.Length > MaxExpressionLength ? new(TokenKind.End, null) : NextToken();
        }

        public bool TryParse(out object? value, out string? error)
        {
            value = null;
            error = null;
            if (_expression.Length > MaxExpressionLength)
            {
                error = $"Expression exceeds the maximum length of {MaxExpressionLength} characters.";
                return false;
            }

            if (!TryParseConcat(out value, out error) || _current.Kind != TokenKind.End)
            {
                error ??= $"Expression '{_expression.Trim()}' is not a valid SQL scalar expression.";
                return false;
            }

            return true;
        }

        private bool TryParseConcat(out object? value, out string? error)
        {
            // Every nested level (top level, parentheses, function arguments) passes through here.
            if (_depth >= MaxNestingDepth)
            {
                value = null;
                error = $"Expression nesting exceeds the maximum depth of {MaxNestingDepth}.";
                return false;
            }

            _depth++;
            try
            {
                if (!TryParseAdditive(out value, out error)) return false;
                if (_current.Kind != TokenKind.Concat) return true;
                var result = ConsumeConcatChain(value);
                value = result.Value;
                error = result.Error;
                return result.Succeeded;
            }
            finally
            {
                _depth--;
            }
        }

        private bool TryParseAdditive(out object? value, out string? error)
        {
            if (!TryParseMultiplicative(out value, out error)) return false;
            while (_current.Kind is TokenKind.Plus or TokenKind.Minus)
            {
                var operation = _current.Kind;
                Advance();
                if (!TryParseMultiplicative(out var right, out error) ||
                    !TryApplyNumeric(operation, value, right, out value, out error)) return false;
            }
            return true;
        }

        private bool TryParseMultiplicative(out object? value, out string? error)
        {
            if (!TryParseUnary(out value, out error)) return false;
            while (_current.Kind is TokenKind.Star or TokenKind.Slash or TokenKind.Percent)
            {
                var operation = _current.Kind;
                Advance();
                if (!TryParseUnary(out var right, out error) ||
                    !TryApplyNumeric(operation, value, right, out value, out error)) return false;
            }
            return true;
        }

        private bool TryParseUnary(out object? value, out string? error)
        {
            // Consecutive unary minus signs are folded iteratively, so they add no nesting.
            var negations = 0;
            while (_current.Kind == TokenKind.Minus)
            {
                negations++;
                Advance();
            }

            var parsed = TryParsePrimary(out var inner, out error);
            if (!parsed || negations == 0 || inner is null)
            {
                // SQL semantics: negating NULL yields NULL rather than failing the row.
                value = parsed ? inner : null;
                return parsed;
            }

            if (!TryGetDecimal(inner, out var number))
            {
                value = null;
                error = "Unary minus requires a numeric value.";
                return false;
            }

            value = negations % 2 == 0 ? number : -number;
            return true;
        }

        private bool TryParsePrimary(out object? value, out string? error)
        {
            value = null;
            error = null;
            if (_current.Kind == TokenKind.Number || _current.Kind == TokenKind.String)
            {
                value = _current.Value;
                Advance();
                return true;
            }

            if (_current.Kind != TokenKind.Identifier)
            {
                if (_current.Kind == TokenKind.LeftParen)
                {
                    Advance();
                    if (!TryParseConcat(out value, out error) || !Expect(TokenKind.RightParen, out error)) return false;
                    return true;
                }

                error = $"Unexpected token in expression '{_expression.Trim()}'.";
                return false;
            }

            var name = _current.Value as string ?? string.Empty;
            Advance();
            if (_current.Kind == TokenKind.LeftParen)
            {
                Advance();
                var arguments = new List<object?>();
                if (_current.Kind != TokenKind.RightParen)
                {
                    do
                    {
                        if (arguments.Count >= MaxFunctionArguments)
                        {
                            error = $"Function '{name}' exceeds the maximum of {MaxFunctionArguments} arguments.";
                            return false;
                        }

                        if (!TryParseConcat(out var argument, out error)) return false;
                        arguments.Add(argument);
                        if (_current.Kind != TokenKind.Comma) break;
                        Advance();
                    } while (true);
                }

                if (!Expect(TokenKind.RightParen, out error)) return false;
                return TryApplyFunction(name, arguments, out value, out error);
            }

            if (name.Equals("NULL", StringComparison.OrdinalIgnoreCase))
            {
                value = null;
                return true;
            }
            if (name.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
            {
                value = true;
                return true;
            }
            if (name.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
            {
                value = false;
                return true;
            }

            // Record the identifier before lookup so validation can reject hidden sources.
            _sourceFields.Add(name);
            value = _attributes.TryGetValue(name, out var attribute) ? attribute : null;
            return true;
        }

        private bool TryApplyFunction(string name, List<object?> arguments, out object? value, out string? error)
        {
            value = null;
            error = null;
            var isTextFunction = name.Equals("UPPER", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals("LOWER", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals("TRIM", StringComparison.OrdinalIgnoreCase);
            var isLengthFunction = name.Equals("LENGTH", StringComparison.OrdinalIgnoreCase);
            var isCoalesceFunction = name.Equals("COALESCE", StringComparison.OrdinalIgnoreCase) ||
                                     name.Equals("NVL", StringComparison.OrdinalIgnoreCase);
            var isConcatFunction = name.Equals("CONCAT", StringComparison.OrdinalIgnoreCase);

            // SQL semantics: UPPER/LOWER/TRIM/LENGTH of NULL is NULL, so a partially populated
            // source field leaves those rows NULL instead of failing the whole calculate.
            if ((isTextFunction || isLengthFunction) &&
                arguments.Count == 1 && arguments[0] is null)
            {
                return true;
            }

            if (isTextFunction)
            {
                var text = arguments.Count == 1
                    ? Convert.ToString(arguments[0], CultureInfo.InvariantCulture)
                    : null;
                if (text is null)
                {
                    error = $"{name} requires one text argument.";
                    return false;
                }
                value = name.Equals("UPPER", StringComparison.OrdinalIgnoreCase) ? text.ToUpperInvariant() :
                    name.Equals("LOWER", StringComparison.OrdinalIgnoreCase) ? text.ToLowerInvariant() : text.Trim();
                return true;
            }

            if (isLengthFunction)
            {
                var text = arguments.Count == 1
                    ? Convert.ToString(arguments[0], CultureInfo.InvariantCulture)
                    : null;
                if (text is null)
                {
                    error = "LENGTH requires one text argument.";
                    return false;
                }
                value = (long)text.Length;
                return true;
            }

            if (isCoalesceFunction)
            {
                if (arguments.Count < 2)
                {
                    error = $"{name} requires at least two arguments.";
                    return false;
                }
                value = arguments.FirstOrDefault(static argument => argument is not null);
                return true;
            }

            if (isConcatFunction)
            {
                var result = ApplyConcatFunction(arguments);
                value = result.Value;
                error = result.Error;
                return result.Succeeded;
            }

            error = $"Function '{name}' is not supported by calculate.";
            return false;
        }

        private bool TryApplyNumeric(TokenKind operation, object? left, object? right, out object? value, out string? error)
        {
            value = null;
            error = null;
            if (_validationOnly)
            {
                value = null;
                return true;
            }

            decimal leftNumber = 0;
            decimal rightNumber = 0;
            if ((left is not null && !TryGetDecimal(left, out leftNumber)) ||
                (right is not null && !TryGetDecimal(right, out rightNumber)))
            {
                error = "Arithmetic operators require numeric values.";
                return false;
            }

            if (left is null || right is null)
            {
                return true;
            }

            if ((operation == TokenKind.Slash || operation == TokenKind.Percent) && rightNumber == 0)
            {
                error = "Division by zero is not allowed.";
                return false;
            }

            var result = ComputeWithinRange(operation, leftNumber, rightNumber);
            if (!result.HasValue)
            {
                error = "Arithmetic result is outside the supported numeric range.";
                return false;
            }

            value = result.Value;
            return true;
        }

        private static bool TryGetDecimal(object? value, out decimal number)
        {
            number = 0;
            return value is not null && decimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out number);
        }

        private bool Expect(TokenKind kind, out string? error)
        {
            if (_current.Kind == kind)
            {
                Advance();
                error = null;
                return true;
            }
            error = $"Expected {kind} in expression '{_expression.Trim()}'.";
            return false;
        }

        private void Advance() => _current = NextToken();

        private Token NextToken()
        {
            while (_position < _expression.Length && char.IsWhiteSpace(_expression[_position])) _position++;
            if (_position >= _expression.Length) return new(TokenKind.End, null);
            var character = _expression[_position++];
            if (char.IsDigit(character) || character == '.')
            {
                var start = _position - 1;
                while (_position < _expression.Length && (char.IsDigit(_expression[_position]) || _expression[_position] == '.')) _position++;
                var raw = _expression[start.._position];
                return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                    ? new(TokenKind.Number, number)
                    : new(TokenKind.Invalid, raw);
            }
            if (char.IsLetter(character) || character == '_')
            {
                var start = _position - 1;
                while (_position < _expression.Length && (char.IsLetterOrDigit(_expression[_position]) || _expression[_position] == '_')) _position++;
                return new(TokenKind.Identifier, _expression[start.._position]);
            }
            if (character == '\'')
            {
                var builder = new System.Text.StringBuilder();
                while (_position < _expression.Length)
                {
                    var next = _expression[_position++];
                    if (next == '\'' && _position < _expression.Length && _expression[_position] == '\'')
                    {
                        builder.Append('\'');
                        _position++;
                    }
                    else if (next == '\'')
                    {
                        return new(TokenKind.String, builder.ToString());
                    }
                    else builder.Append(next);
                }
                return new(TokenKind.Invalid, builder.ToString());
            }

            return character switch
            {
                '+' => new(TokenKind.Plus, null),
                '-' => new(TokenKind.Minus, null),
                '*' => new(TokenKind.Star, null),
                '/' => new(TokenKind.Slash, null),
                '%' => new(TokenKind.Percent, null),
                '(' => new(TokenKind.LeftParen, null),
                ')' => new(TokenKind.RightParen, null),
                ',' => new(TokenKind.Comma, null),
                '|' when _position < _expression.Length && _expression[_position] == '|' => ConsumeConcat(),
                _ => new(TokenKind.Invalid, character.ToString())
            };
        }

        private Token ConsumeConcat()
        {
            _position++;
            return new(TokenKind.Concat, null);
        }

        private enum TokenKind { End, Invalid, Identifier, Number, String, Plus, Minus, Star, Slash, Percent, Concat, LeftParen, RightParen, Comma }
        private readonly record struct Token(TokenKind Kind, object? Value);
    }
}
