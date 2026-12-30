// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.AttributeRules;

public readonly record struct AttributeRuleExpressionResult(
    AttributeRuleExpressionStatus Status,
    object? Value)
{
    public static AttributeRuleExpressionResult Computed(object? value)
        => new(AttributeRuleExpressionStatus.Computed, value);

    public static AttributeRuleExpressionResult Satisfied { get; } =
        new(AttributeRuleExpressionStatus.Satisfied, true);

    public static AttributeRuleExpressionResult Violated { get; } =
        new(AttributeRuleExpressionStatus.Violated, false);

    public static AttributeRuleExpressionResult Unsupported { get; } =
        new(AttributeRuleExpressionStatus.Unsupported, null);

    public static AttributeRuleExpressionResult EvaluationError { get; } =
        new(AttributeRuleExpressionStatus.EvaluationError, null);
}

public enum AttributeRuleExpressionStatus
{
    Computed,

    Satisfied,

    Violated,

    Unsupported,

    EvaluationError
}

// Expressions outside the allow-list do no I/O and are skipped rather than executed or failing the edit.
public static class AttributeRuleExpression
{
    public static AttributeRuleExpressionResult Evaluate(
        string? expression,
        IReadOnlyDictionary<string, object?> attributes,
        bool expectBoolean)
    {
        var result = EvaluateValue(expression, attributes, StoredNumberForm.AsStored);
        if (result.Status != AttributeRuleExpressionStatus.Computed)
        {
            return result;
        }

        if (!expectBoolean)
        {
            return result.Value is ExactRuleNumber number
                ? AttributeRuleExpressionResult.Computed(number.ToDouble())
                : result;
        }

        return result.Value is bool boolean
            ? (boolean ? AttributeRuleExpressionResult.Satisfied : AttributeRuleExpressionResult.Violated)
            : AttributeRuleExpressionResult.Unsupported;
    }

    // For exact-decimal targets: stored doubles take part as their shortest decimal text, and the
    // result is a decimal unless it has no exact decimal form.
    internal static AttributeRuleExpressionResult EvaluateDecimal(
        string? expression,
        IReadOnlyDictionary<string, object?> attributes)
    {
        var result = EvaluateValue(expression, attributes, StoredNumberForm.ExactDecimal);
        return result.Value is ExactRuleNumber number
            ? AttributeRuleExpressionResult.Computed(number.Value)
            : result;
    }

    private static AttributeRuleExpressionResult EvaluateValue(
        string? expression,
        IReadOnlyDictionary<string, object?> attributes,
        StoredNumberForm storedNumbers)
    {
        ArgumentNullException.ThrowIfNull(attributes);

        if (string.IsNullOrWhiteSpace(expression))
        {
            return AttributeRuleExpressionResult.Unsupported;
        }

        var normalized = Normalize(expression);
        if (normalized is null)
        {
            return AttributeRuleExpressionResult.Unsupported;
        }

        var parser = new Parser(normalized, AttributeRuleEngine.EnsureCaseInsensitive(attributes), storedNumbers);
        var outcome = parser.TryEvaluate(out var value);
        if (outcome != ParseOutcome.Success)
        {
            return outcome == ParseOutcome.EvaluationError
                ? AttributeRuleExpressionResult.EvaluationError
                : AttributeRuleExpressionResult.Unsupported;
        }

        return AttributeRuleExpressionResult.Computed(value);
    }

    // Strips an optional leading 'return' and a single trailing ';'. Rejects (returns null)
    // anything that still contains a ';' afterwards (multi-statement script) or other
    // tokens we don't support, leaving fine-grained rejection to the parser.
    private static string? Normalize(string expression)
    {
        var trimmed = expression.Trim();
        if (trimmed.StartsWith("return ", StringComparison.Ordinal) ||
            trimmed.StartsWith("return\t", StringComparison.Ordinal))
        {
            trimmed = trimmed["return".Length..].TrimStart();
        }

        if (trimmed.EndsWith(';'))
        {
            trimmed = trimmed[..^1].TrimEnd();
        }

        if (trimmed.Length == 0 || trimmed.Contains(';', StringComparison.Ordinal))
        {
            return null;
        }

        return trimmed;
    }

    internal static decimal? TryParseDecimal(object? value) => value switch
    {
        decimal m => m,
        long l => l,
        int i => i,
        short s => s,
        byte b => b,
        string str when decimal.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } el
            when el.TryGetDecimal(out var parsed) => parsed,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } el
            when decimal.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    internal static bool TryToDouble(object? value, out double result)
    {
        var parsed = value switch
        {
            ExactRuleNumber exact => exact.ToDouble(),
            double d => d,
            float f => f,
            decimal m => (double)m,
            long l => l,
            int i => i,
            short s => s,
            byte b => b,
            System.Text.Json.JsonElement el => ParseJsonDouble(el),
            string str when double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => (double?)null
        };
        result = parsed.GetValueOrDefault();
        return parsed.HasValue;
    }

    private static double? ParseJsonDouble(System.Text.Json.JsonElement element) => element.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Number when element.TryGetDouble(out var parsed) => parsed,
        System.Text.Json.JsonValueKind.String
            when double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    private enum StoredNumberForm
    {
        AsStored,
        ExactDecimal
    }

    private enum ParseOutcome
    {
        Success,
        Unsupported,
        EvaluationError
    }

    // Recursive-descent parser/evaluator for the supported subset. Returns Unsupported for
    // constructs outside the grammar and EvaluationError for runtime operand failures.
    private ref struct Parser(string text, IReadOnlyDictionary<string, object?> attributes, StoredNumberForm storedNumbers)
    {
        // Each '(' recurses ~6 frames deep (ParseOr -> ... -> ParsePrimary); without a cap a
        // pathological expression of a few thousand nested parens overflows the stack, which is
        // an uncatchable process crash. 32 levels is far beyond any legitimate rule expression.
        // Mirrors FilterParserGuard.EnsureExpressionDepth on the filter parsers.
        private const int MaxGroupingDepth = 32;

        // Threshold for treating a division's right-hand operand as zero.
        // Deliberately far tighter than any realistic user-supplied divisor
        // (which legitimately spans everything down to very small fractions)
        // so real calculations keep working; it only catches an exact zero or
        // a near-zero result of upstream floating-point cancellation, which
        // would otherwise silently produce Infinity/NaN instead of Fail().
        private const double DivisionByZeroEpsilon = 1e-12;

        private readonly string _text = text;
        private readonly IReadOnlyDictionary<string, object?> _attributes = attributes;
        private readonly StoredNumberForm _storedNumbers = storedNumbers;
        private int _pos;
        private int _depth;
        private int _skipEvaluation;
        private bool _failed;
        private bool _runtimeError;

        public ParseOutcome TryEvaluate(out object? value)
        {
            value = ParseOr();
            SkipWhitespace();
            if (_runtimeError)
            {
                value = null;
                return ParseOutcome.EvaluationError;
            }

            if (_failed || _pos != _text.Length)
            {
                value = null;
                return ParseOutcome.Unsupported;
            }

            return ParseOutcome.Success;
        }

        private object? ParseOr()
        {
            var left = ParseAnd();
            while (!_failed && Match("||"))
            {
                if (_skipEvaluation > 0)
                {
                    _ = ParseAnd();
                    continue;
                }

                var leftBool = AsBool(left);
                if (_failed)
                {
                    return null;
                }

                if (leftBool)
                {
                    _skipEvaluation++;
                    try
                    {
                        _ = ParseAnd();
                    }
                    finally
                    {
                        _skipEvaluation--;
                    }

                    left = true;
                }
                else
                {
                    var right = ParseAnd();
                    if (_failed)
                    {
                        return null;
                    }

                    left = AsBool(right);
                }
            }

            return left;
        }

        private object? ParseAnd()
        {
            var left = ParseComparison();
            while (!_failed && Match("&&"))
            {
                if (_skipEvaluation > 0)
                {
                    _ = ParseComparison();
                    continue;
                }

                var leftBool = AsBool(left);
                if (_failed)
                {
                    return null;
                }

                if (!leftBool)
                {
                    _skipEvaluation++;
                    try
                    {
                        _ = ParseComparison();
                    }
                    finally
                    {
                        _skipEvaluation--;
                    }

                    left = false;
                }
                else
                {
                    var right = ParseComparison();
                    if (_failed)
                    {
                        return null;
                    }

                    left = AsBool(right);
                }
            }

            return left;
        }

        private object? ParseComparison()
        {
            var left = ParseAdditive();
            SkipWhitespace();
            if (TryMatchComparisonOperator(out var op))
            {
                var right = ParseAdditive();
                return Compare(left, right, op);
            }

            return left;
        }

        private bool TryMatchComparisonOperator(out string op)
        {
            // Match two-character operators before their one-character prefixes.
            if (Match("==")) { op = "=="; return true; }
            if (Match("!=")) { op = "!="; return true; }
            if (Match("<=")) { op = "<="; return true; }
            if (Match(">=")) { op = ">="; return true; }
            if (Match("<")) { op = "<"; return true; }
            if (Match(">")) { op = ">"; return true; }

            op = string.Empty;
            return false;
        }

        private object? ParseAdditive()
        {
            var left = ParseMultiplicative();
            while (!_failed)
            {
                SkipWhitespace();
                if (Match("+"))
                {
                    left = Arithmetic(left, ParseMultiplicative(), '+');
                }
                else if (Match("-"))
                {
                    left = Arithmetic(left, ParseMultiplicative(), '-');
                }
                else
                {
                    break;
                }
            }

            return left;
        }

        private object? ParseMultiplicative()
        {
            var left = ParsePrimary();
            while (!_failed)
            {
                SkipWhitespace();
                if (Match("*"))
                {
                    left = Arithmetic(left, ParsePrimary(), '*');
                }
                else if (Match("/"))
                {
                    left = Arithmetic(left, ParsePrimary(), '/');
                }
                else
                {
                    break;
                }
            }

            return left;
        }

        private object? ParsePrimary()
        {
            SkipWhitespace();
            if (_pos >= _text.Length)
            {
                return Fail();
            }

            var c = _text[_pos];
            if (c == '(')
            {
                if (++_depth > MaxGroupingDepth)
                {
                    return Fail();
                }

                _pos++;
                var inner = ParseOr();
                _depth--;
                SkipWhitespace();
                if (!Match(")"))
                {
                    return Fail();
                }

                return inner;
            }

            if (c is '\'' or '"')
            {
                return ParseString(c);
            }

            if (char.IsDigit(c) || (c == '-' && _pos + 1 < _text.Length && char.IsDigit(_text[_pos + 1])))
            {
                return ParseNumber();
            }

            if (c == '$')
            {
                return ParseFeatureReference();
            }

            if (char.IsLetter(c))
            {
                return ParseIdentifierOrCall();
            }

            return Fail();
        }

        private object? ParseIdentifierOrCall()
        {
            var start = _pos;
            while (_pos < _text.Length && (char.IsLetterOrDigit(_text[_pos]) || _text[_pos] == '_'))
            {
                _pos++;
            }

            var word = _text[start.._pos];

            // A bare identifier is only a literal keyword; anything else is a function call
            // (handled below) or unsupported.
            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == '(')
            {
                return ParseCall(word);
            }

            return word switch
            {
                "true" => true,
                "false" => false,
                "null" => null,
                _ => Fail()
            };
        }

        private object? ParseCall(string name)
        {
            if (_depth >= MaxGroupingDepth)
            {
                return Fail();
            }

            _depth++;
            try
            {
                // Consume '('
                _pos++;
                var args = new List<object?>();
                SkipWhitespace();
                if (_pos < _text.Length && _text[_pos] == ')')
                {
                    _pos++;
                }
                else
                {
                    while (true)
                    {
                        var arg = ParseOr();
                        if (_failed)
                        {
                            return null;
                        }

                        args.Add(arg);
                        SkipWhitespace();
                        if (Match(","))
                        {
                            continue;
                        }

                        if (Match(")"))
                        {
                            break;
                        }

                        return Fail();
                    }
                }

                return InvokeFunction(name, args);
            }
            finally
            {
                _depth--;
            }
        }

        // Pure, allocation-light function allow-list. Unknown names or wrong argument shapes
        // route the whole expression out of scope (Fail) rather than throwing.
        private object? InvokeFunction(string name, List<object?> args)
        {
            var lowerName = name.ToLowerInvariant();
            if (_skipEvaluation > 0)
            {
                return lowerName switch
                {
                    "upper" or "lower" or "trim" or "text" or "isempty" or "abs" or "floor" or "ceil"
                        when args.Count == 1 => null,
                    "concatenate" when args.Count > 0 => null,
                    "round" when args.Count is 1 or 2 => null,
                    _ => Fail()
                };
            }

            switch (lowerName)
            {
                case "upper":
                    return args.Count == 1 ? AsString(args[0]).ToUpperInvariant() : Fail();
                case "lower":
                    return args.Count == 1 ? AsString(args[0]).ToLowerInvariant() : Fail();
                case "trim":
                    return args.Count == 1 ? AsString(args[0]).Trim() : Fail();
                case "text":
                    return args.Count == 1 ? AsString(args[0]) : Fail();
                case "concatenate":
                    {
                        if (args.Count == 0)
                        {
                            return Fail();
                        }

                        var sb = new System.Text.StringBuilder();
                        foreach (var arg in args)
                        {
                            sb.Append(AsString(arg));
                        }

                        return sb.ToString();
                    }

                case "isempty":
                    return args.Count == 1
                        ? args[0] is null || (args[0] is string s && s.Length == 0)
                        : Fail();
                case "abs":
                    return EvaluateUnary(args, Math.Abs, Math.Abs);
                case "floor":
                    return EvaluateUnary(args, Math.Floor, Math.Floor);
                case "ceil":
                    return EvaluateUnary(args, Math.Ceiling, Math.Ceiling);
                case "round":
                    return EvaluateRound(args);

                default:
                    return Fail();
            }
        }

        private object? EvaluateUnary(
            List<object?> args, Func<decimal, decimal> exactOperation, Func<double, double> binaryOperation)
        {
            if (args.Count != 1)
            {
                return Fail();
            }

            if (ExactRuleNumber.FromOperand(args[0]) is { } exact)
            {
                return new ExactRuleNumber(exactOperation(exact.Value));
            }

            return TryToDouble(args[0], out var number) ? binaryOperation(number) : RuntimeFail();
        }

        private object? EvaluateRound(List<object?> args)
        {
            if (args.Count is not (1 or 2))
            {
                return Fail();
            }

            var digits = 0d;
            if (!TryToDouble(args[0], out var number)
                || (args.Count == 2 && !TryToDouble(args[1], out digits))
                || (int)digits is < 0 or > 15)
            {
                return RuntimeFail();
            }

            if (ExactRuleNumber.FromOperand(args[0]) is { } exact)
            {
                return new ExactRuleNumber(Math.Round(exact.Value, (int)digits, MidpointRounding.AwayFromZero));
            }

            var rounded = Math.Round(number, (int)digits, MidpointRounding.AwayFromZero);
            return ExactRuleNumber.FromBinary(rounded) is { } exactRounded ? exactRounded : rounded;
        }

        private static string AsString(object? value)
            => value switch
            {
                null => string.Empty,
                string s => s,
                bool b => b ? "true" : "false",
                double d => d.ToString(CultureInfo.InvariantCulture),
                System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } el => el.GetRawText(),
                System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } el => el.GetString() ?? string.Empty,
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
            };

        private object? ParseFeatureReference()
        {
            // Consume "$feature"
            const string FeatureToken = "$feature";
            if (!Match(FeatureToken))
            {
                return Fail();
            }

            SkipWhitespace();
            string fieldName;
            if (_pos < _text.Length && _text[_pos] == '.')
            {
                _pos++;
                var start = _pos;
                while (_pos < _text.Length && (char.IsLetterOrDigit(_text[_pos]) || _text[_pos] == '_'))
                {
                    _pos++;
                }

                if (_pos == start)
                {
                    return Fail();
                }

                fieldName = _text[start.._pos];
            }
            else if (_pos < _text.Length && _text[_pos] == '[')
            {
                _pos++;
                SkipWhitespace();
                if (_pos >= _text.Length || (_text[_pos] != '\'' && _text[_pos] != '"'))
                {
                    return Fail();
                }

                var quote = _text[_pos];
                var name = ParseString(quote);
                if (_failed || name is not string nameString)
                {
                    return Fail();
                }

                SkipWhitespace();
                if (!Match("]"))
                {
                    return Fail();
                }

                fieldName = nameString;
            }
            else
            {
                return Fail();
            }

            var fieldValue = _attributes.GetValueOrDefault(fieldName);
            return _storedNumbers == StoredNumberForm.ExactDecimal && ExactRuleNumber.FromStoredNumber(fieldValue) is { } exact ? exact : fieldValue;
        }

        private object? ParseString(char quote)
        {
            _pos++; // opening quote
            var sb = new System.Text.StringBuilder();
            while (_pos < _text.Length)
            {
                var c = _text[_pos];
                if (c == quote)
                {
                    _pos++;
                    return sb.ToString();
                }

                // No escape-sequence support — a backslash means an unsupported expression.
                if (c == '\\')
                {
                    return Fail();
                }

                sb.Append(c);
                _pos++;
            }

            return Fail();
        }

        private object? ParseNumber()
        {
            var start = _pos;
            if (_text[_pos] == '-')
            {
                _pos++;
            }

            var hasDot = false;
            while (_pos < _text.Length)
            {
                var c = _text[_pos];
                if (char.IsDigit(c))
                {
                    _pos++;
                }
                else if (c == '.' && !hasDot)
                {
                    hasDot = true;
                    _pos++;
                }
                else
                {
                    break;
                }
            }

            var slice = _text[start.._pos];
            if (!double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                return Fail();
            }

            return ExactRuleNumber.FromOperand(slice) is { } exact ? exact : number;
        }

        private object? Fail()
        {
            _failed = true;
            return null;
        }

        private object? RuntimeFail()
        {
            _runtimeError = true;
            _failed = true;
            return null;
        }

        private bool Match(string token)
        {
            SkipWhitespace();
            if (_pos + token.Length > _text.Length)
            {
                return false;
            }

            if (string.CompareOrdinal(_text, _pos, token, 0, token.Length) != 0)
            {
                return false;
            }

            _pos += token.Length;
            return true;
        }

        private void SkipWhitespace()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos]))
            {
                _pos++;
            }
        }

        private bool AsBool(object? value)
        {
            if (value is bool b)
            {
                return b;
            }

            // Non-bool operand: record the parse failure. The returned value is never
            // observed as a real result — TryParse() checks _failed first and discards
            // whatever ParseOr()/ParseAnd() computed — so any placeholder is fine here.
            Fail();
            return false;
        }

        private object? Arithmetic(object? left, object? right, char op)
        {
            if (_failed)
            {
                return null;
            }

            if (_skipEvaluation > 0)
            {
                return null;
            }

            // String concatenation: '+' with a string operand joins their textual forms,
            // matching Arcade's overloaded '+'. Other operators require numeric operands.
            if (op == '+' && (left is string || right is string))
            {
                return AsString(left) + AsString(right);
            }

            if (!TryToDouble(left, out var l) || !TryToDouble(right, out var r))
            {
                return RuntimeFail();
            }

            if (op == '/' && Math.Abs(r) <= DivisionByZeroEpsilon)
            {
                return RuntimeFail();
            }

            if (ExactRuleNumber.FromOperand(left) is { } exactLeft
                && ExactRuleNumber.FromOperand(right) is { } exactRight
                && ExactRuleNumber.Calculate(exactLeft, exactRight, op) is { } exact)
            {
                return exact;
            }

            return op switch
            {
                '+' => l + r,
                '-' => l - r,
                '*' => l * r,
                '/' => l / r,
                _ => Fail()
            };
        }

        private object? Compare(object? left, object? right, string op)
        {
            if (_failed)
            {
                return null;
            }

            if (_skipEvaluation > 0)
            {
                return false;
            }

            if (op is "==" or "!=")
            {
                var equal = ValuesEqual(left, right);
                return op == "==" ? equal : !equal;
            }

            if (ExactRuleNumber.FromOperand(left) is { } ld && ExactRuleNumber.FromOperand(right) is { } rd)
            {
                return EvaluateOrder(ld.Value.CompareTo(rd.Value), op);
            }

            if (!TryToDouble(left, out var l) || !TryToDouble(right, out var r))
            {
                return RuntimeFail();
            }

            if (double.IsNaN(l) || double.IsNaN(r))
            {
                return op is "<" or "<=" or ">" or ">=" ? false : Fail();
            }

            return EvaluateOrder(l.CompareTo(r), op);
        }

        private object? EvaluateOrder(int comparison, string op) => op switch
        {
            "<" => comparison < 0,
            "<=" => comparison <= 0,
            ">" => comparison > 0,
            ">=" => comparison >= 0,
            _ => Fail()
        };

        private static bool IsTextValue(object? value)
            => value is string or System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String };

        private static bool ValuesEqual(object? left, object? right)
        {
            if (left is null || right is null)
            {
                return left is null && right is null;
            }

            if (IsTextValue(left) && IsTextValue(right))
            {
                return string.Equals(AsString(left), AsString(right), StringComparison.Ordinal);
            }

            if (ExactRuleNumber.FromOperand(left) is { } ld && ExactRuleNumber.FromOperand(right) is { } rd)
            {
                return ld.Value == rd.Value;
            }

            if (TryToDouble(left, out var l) && TryToDouble(right, out var r))
            {
                return l.Equals(r);
            }

            if (left is bool lb && right is bool rb)
            {
                return lb == rb;
            }

            return string.Equals(
                Convert.ToString(left, CultureInfo.InvariantCulture),
                Convert.ToString(right, CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        }
    }
}
