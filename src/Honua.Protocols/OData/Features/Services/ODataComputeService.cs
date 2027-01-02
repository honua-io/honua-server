// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Protocols.OData.Services;

internal enum ODataComputeOperator
{
    Add,
    Subtract,
    Multiply,
    Divide,
    Modulo
}

internal enum ODataComputeFunction
{
    None,
    Floor,
    Ceiling,
    Round
}

internal readonly record struct ODataComputeExpression(
    string LeftOperand,
    bool HasOperator,
    ODataComputeOperator Operator,
    string RightOperand,
    bool RightIsLiteral,
    double RightLiteral,
    ODataComputeFunction Function,
    string Alias);

internal static partial class ODataComputeService
{
    public static bool TryParse(
        string? compute,
        out ImmutableArray<ODataComputeExpression> expressions,
        out string? errorMessage)
    {
        expressions = ImmutableArray<ODataComputeExpression>.Empty;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(compute))
        {
            return true;
        }

        if (ODataParsingUtilities.HasEmptyCommaSeparatedToken(compute))
        {
            errorMessage = "$compute contains an empty expression segment.";
            return false;
        }

        var parts = compute.Split(',', StringSplitOptions.TrimEntries);
        var parsed = new List<ODataComputeExpression>(parts.Length);
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawPart in parts)
        {
            if (!TryParseSegment(rawPart, out var expression, out errorMessage))
            {
                return false;
            }

            if (!aliases.Add(expression.Alias))
            {
                errorMessage = $"Duplicate $compute alias '{expression.Alias}'.";
                return false;
            }

            parsed.Add(expression);
        }

        expressions = parsed.ToImmutableArray();
        return true;
    }

    public static string? ValidateAliasesAgainstResource(
        ImmutableArray<ODataComputeExpression> expressions,
        MetadataV2Object resource)
    {
        if (expressions.IsDefaultOrEmpty)
        {
            return null;
        }

        var existingNames = resource.VisibleSchemaFields()
            .Select(static field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var expression in expressions)
        {
            if (IsReservedComputeAlias(expression.Alias) || existingNames.Contains(expression.Alias))
            {
                return $"$compute alias '{expression.Alias}' conflicts with an existing field or reserved property.";
            }
        }

        return null;
    }

    private static bool IsReservedComputeAlias(string alias)
        => alias.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase)
            || alias.Equals(ODataApplyFieldRules.LayerIdPseudoField, StringComparison.OrdinalIgnoreCase)
            || alias.Equals("Geometry", StringComparison.OrdinalIgnoreCase);

    public static bool TryParseSegment(
        string segment,
        out ODataComputeExpression expression,
        out string? errorMessage)
    {
        expression = default;
        var match = ComputeExpressionRegex().Match(segment);
        if (!match.Success)
        {
            errorMessage = $"Invalid $compute expression segment '{segment}'.";
            return false;
        }

        var (func, funcError) = ParseFunction(match);
        if (funcError is not null)
        {
            errorMessage = funcError;
            return false;
        }

        var (tail, tailError) = ParseBinaryTail(match);
        if (tail is not { } parsedTail)
        {
            errorMessage = tailError;
            return false;
        }

        var left = match.Groups["left"].Value;
        errorMessage = IsFiniteLiteralOrField(left)
            ? null
            : $"Non-finite numeric literal '{left}' is not supported in $compute.";
        if (errorMessage is not null)
        {
            return false;
        }

        expression = new ODataComputeExpression(
            left, parsedTail.Operator.HasValue, parsedTail.Operator ?? ODataComputeOperator.Add,
            parsedTail.RightOperand, parsedTail.RightLiteral.HasValue, parsedTail.RightLiteral ?? 0d,
            func, match.Groups["alias"].Value);
        return true;
    }

    private static (ODataComputeFunction Function, string? ErrorMessage) ParseFunction(Match match)
    {
        if (!match.Groups["func"].Success || match.Groups["func"].Value.Length == 0)
        {
            return (ODataComputeFunction.None, null);
        }

        return TryMapFunction(match.Groups["func"].Value, out var func)
            ? (func, null)
            : (ODataComputeFunction.None, $"Unsupported $compute function '{match.Groups["func"].Value}'.");
    }

    private static (ComputeBinaryTail? Tail, string? ErrorMessage) ParseBinaryTail(Match match)
    {
        if (!match.Groups["op"].Success || match.Groups["op"].Value.Length == 0)
        {
            return (ComputeBinaryTail.None, null);
        }

        if (!TryMapOperator(match.Groups["op"].Value, out var op))
        {
            return (null, $"Unsupported $compute operator '{match.Groups["op"].Value}'.");
        }

        var right = match.Groups["right"].Value;
        var rightIsLiteral = double.TryParse(
            right,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var rightLiteral);
        if (rightIsLiteral && !double.IsFinite(rightLiteral))
        {
            return (null, $"Non-finite numeric literal '{right}' is not supported in $compute.");
        }

        return (new ComputeBinaryTail(op, right, rightIsLiteral ? rightLiteral : null), null);
    }

    private readonly record struct ComputeBinaryTail(
        ODataComputeOperator? Operator,
        string RightOperand,
        double? RightLiteral)
    {
        public static ComputeBinaryTail None => new(null, string.Empty, null);
    }

    public static void ApplyCompute(
        Dictionary<string, object?> payload,
        ImmutableArray<ODataComputeExpression> expressions)
    {
        if (expressions.IsDefaultOrEmpty)
        {
            return;
        }

        foreach (var expression in expressions)
        {
            payload[expression.Alias] = Evaluate(payload, expression);
        }
    }

    public static double? Evaluate(
        IReadOnlyDictionary<string, object?> values,
        ODataComputeExpression expression)
    {
        if (ResolveOperand(values, expression.LeftOperand) is not { } left)
        {
            return null;
        }

        double result;
        if (!expression.HasOperator)
        {
            result = left;
        }
        else
        {
            var resolvedRight = expression.RightIsLiteral
                ? expression.RightLiteral
                : ResolveOperand(values, expression.RightOperand);
            if (resolvedRight is not { } right)
            {
                return null;
            }

            switch (expression.Operator)
            {
                case ODataComputeOperator.Add:
                    result = left + right;
                    break;
                case ODataComputeOperator.Subtract:
                    result = left - right;
                    break;
                case ODataComputeOperator.Multiply:
                    result = left * right;
                    break;
                // Intentional exact-zero check: an epsilon comparison would treat a
                // legitimate small scientific-notation divisor (e.g. 1e-10) as zero and
                // silently drop the $compute expression's actual division/modulo result.
                case ODataComputeOperator.Divide when !right.Equals(0d):
                    result = left / right;
                    break;
                case ODataComputeOperator.Modulo when !right.Equals(0d):
                    result = left % right;
                    break;
                default:
                    return null;
            }
        }

        var evaluated = expression.Function switch
        {
            ODataComputeFunction.Floor => Math.Floor(result),
            ODataComputeFunction.Ceiling => Math.Ceiling(result),
            ODataComputeFunction.Round => Math.Round(result, MidpointRounding.AwayFromZero),
            _ => result
        };
        return double.IsFinite(evaluated) ? evaluated : null;
    }

    private static bool IsFiniteLiteralOrField(string operand)
        => !double.TryParse(operand, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
           || double.IsFinite(parsed);

    private static double? ResolveOperand(
        IReadOnlyDictionary<string, object?> values,
        string operand)
    {
        if (double.TryParse(operand, NumberStyles.Float, CultureInfo.InvariantCulture, out var literal))
        {
            return double.IsFinite(literal) ? literal : null;
        }

        if (!values.TryGetValue(operand, out var raw) || raw == null)
        {
            return null;
        }

        return ConvertRawOperand(raw) is { } converted && double.IsFinite(converted)
            ? converted
            : null;
    }

    private static double? ConvertRawOperand(object raw)
    {
        // byte/short/int always round-trip through double exactly (double's 53-bit mantissa
        // covers the full int32 range), so those arms can return unconditionally. long and
        // decimal can lose precision converting to double; round-trip back to the source type
        // and compare there (not on the double itself) to detect that loss.
        switch (raw)
        {
            case byte b:
                return b;
            case short s:
                return s;
            case int i:
                return i;
            case long l:
                var fromLong = (double)l;
                return (long)fromLong == l ? fromLong : null;
            case float f:
                return f;
            case double d:
                return d;
            case decimal dec:
                var fromDecimal = (double)dec;
                try
                {
                    // A double that round-trips outside decimal's representable range is just
                    // another way the conversion lost precision, not an exceptional condition.
                    return (decimal)fromDecimal == dec ? fromDecimal : null;
                }
                catch (OverflowException)
                {
                    return null;
                }
            case string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                return parsed;
            case System.Text.Json.JsonElement json when json.ValueKind == System.Text.Json.JsonValueKind.Number && json.TryGetDouble(out var parsed):
                return parsed;
            default:
                return null;
        }
    }

    private static bool TryMapOperator(string token, out ODataComputeOperator op)
    {
        var normalized = token.ToLowerInvariant();
        op = normalized switch
        {
            "add" => ODataComputeOperator.Add,
            "sub" => ODataComputeOperator.Subtract,
            "mul" => ODataComputeOperator.Multiply,
            "div" => ODataComputeOperator.Divide,
            "mod" => ODataComputeOperator.Modulo,
            _ => default
        };

        return normalized is "add" or "sub" or "mul" or "div" or "mod";
    }

    private static bool TryMapFunction(string token, out ODataComputeFunction function)
    {
        var normalized = token.ToLowerInvariant();
        function = normalized switch
        {
            "floor" => ODataComputeFunction.Floor,
            "ceiling" => ODataComputeFunction.Ceiling,
            "round" => ODataComputeFunction.Round,
            _ => default
        };

        return normalized is "floor" or "ceiling" or "round";
    }

    // Matches: [func(] left [ op right ] [)] as alias
    // - func: optional canonical numeric function (floor|ceiling|round) wrapping the value.
    // - op:   optional arithmetic operator; when absent the segment is a bare field/literal copy
    //         (useful as floor(field) for binning a single column).
    [GeneratedRegex(
        @"^(?:(?<func>floor|ceiling|round)\s*\(\s*)?(?<left>[-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?|[A-Za-z_][A-Za-z0-9_]*)(?:\s+(?<op>add|sub|mul|div|mod)\s+(?<right>[-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?|[A-Za-z_][A-Za-z0-9_]*))?(?(func)\s*\))\s+as\s+(?<alias>[A-Za-z_][A-Za-z0-9_]*)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ComputeExpressionRegex();
}
