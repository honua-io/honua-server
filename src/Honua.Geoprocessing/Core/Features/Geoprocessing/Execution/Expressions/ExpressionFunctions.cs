// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Geoprocessing.Execution.Expressions;

internal static class ExpressionFunctions
{
    // Min/max arity per function (inclusive). -1 max means variadic.
    private static readonly IReadOnlyDictionary<string, (int Min, int Max)> Arities =
        new Dictionary<string, (int, int)>(StringComparer.Ordinal)
        {
            ["concat"] = (1, -1),
            ["substr"] = (2, 3),
            ["upper"] = (1, 1),
            ["lower"] = (1, 1),
            ["trim"] = (1, 1),
            ["replace"] = (3, 3),
            ["length"] = (1, 1),
            ["if"] = (3, 3),
            ["coalesce"] = (1, -1),
            ["abs"] = (1, 1),
            ["round"] = (1, 2),
            ["floor"] = (1, 1),
            ["ceil"] = (1, 1),
            ["sqrt"] = (1, 1),
            ["pow"] = (2, 2),
            ["min"] = (2, -1),
            ["max"] = (2, -1),
            ["cast"] = (2, 2),
            ["number"] = (1, 1),
            ["string"] = (1, 1),
            ["now"] = (0, 0),
            ["year"] = (1, 1),
            ["month"] = (1, 1),
            ["day"] = (1, 1),
            ["parsedate"] = (1, 1),
        };

    internal const int MaxOutputStringLength = 65_536;

    public static string AllowedFunctionList { get; } =
        string.Join(", ", Arities.Keys.OrderBy(k => k, StringComparer.Ordinal));

    public static bool IsKnown(string name, out string lowered)
    {
        lowered = name.ToLowerInvariant();
        return Arities.ContainsKey(lowered);
    }

    public static void ValidateArity(string loweredName, int count)
    {
        var (min, max) = Arities[loweredName];
        if (count < min || (max >= 0 && count > max))
        {
            var expected = max < 0 ? $"at least {min}" : min == max ? $"{min}" : $"{min}–{max}";
            throw new ExpressionParseException(
                $"function '{loweredName}' expects {expected} argument(s) but got {count}");
        }
    }

    public static object? Invoke(string loweredName, IReadOnlyList<ExpressionNode> args, IExpressionContext context)
    {
        switch (loweredName)
        {
            // ---- String -------------------------------------------------------
            case "concat":
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var arg in args)
                    {
                        var part = ExpressionEngine.ToInvariantString(arg.Evaluate(context));
                        if ((long)sb.Length + part.Length > MaxOutputStringLength)
                        {
                            throw new ExpressionEvaluationException(
                                $"String concatenation exceeds maximum output length of {MaxOutputStringLength} characters.");
                        }

                        sb.Append(part);
                    }

                    return sb.ToString();
                }
            case "substr":
                {
                    var s = ExpressionEngine.ToInvariantString(args[0].Evaluate(context));
                    var start = ClampDoubleToInt(ExpressionValues.ToNumber(args[1].Evaluate(context)), 0, s.Length);
                    if (args.Count == 3)
                    {
                        var len = ClampDoubleToInt(ExpressionValues.ToNumber(args[2].Evaluate(context)), 0, s.Length - start);
                        return s.Substring(start, len);
                    }

                    return s[start..];
                }
            case "upper":
                return ExpressionEngine.ToInvariantString(args[0].Evaluate(context)).ToUpperInvariant();
            case "lower":
                return ExpressionEngine.ToInvariantString(args[0].Evaluate(context)).ToLowerInvariant();
            case "trim":
                return ExpressionEngine.ToInvariantString(args[0].Evaluate(context)).Trim();
            case "replace":
                {
                    var s = ExpressionEngine.ToInvariantString(args[0].Evaluate(context));
                    var from = ExpressionEngine.ToInvariantString(args[1].Evaluate(context));
                    var to = ExpressionEngine.ToInvariantString(args[2].Evaluate(context));
                    if (from.Length == 0)
                    {
                        if (s.Length > MaxOutputStringLength)
                        {
                            throw new ExpressionEvaluationException(
                                $"String result exceeds maximum output length of {MaxOutputStringLength} characters.");
                        }

                        return s;
                    }

                    if (to.Length > from.Length)
                    {
                        var occurrences = CountOccurrences(s, from);
                        var delta = (long)(to.Length - from.Length);
                        if (s.Length + (occurrences * delta) > MaxOutputStringLength)
                        {
                            throw new ExpressionEvaluationException(
                                $"String replacement exceeds maximum output length of {MaxOutputStringLength} characters.");
                        }
                    }

                    var replaced = s.Replace(from, to, StringComparison.Ordinal);
                    if (replaced.Length > MaxOutputStringLength)
                    {
                        throw new ExpressionEvaluationException(
                            $"String replacement exceeds maximum output length of {MaxOutputStringLength} characters.");
                    }

                    return replaced;
                }
            case "length":
                return (double)ExpressionEngine.ToInvariantString(args[0].Evaluate(context)).Length;

            // ---- Conditional --------------------------------------------------
            case "if":
                return ExpressionValues.ToBool(args[0].Evaluate(context))
                    ? args[1].Evaluate(context)
                    : args[2].Evaluate(context);
            case "coalesce":
                // Treat an empty string as "absent" so coalesce skips blank fields. Select
                // stays lazy through FirstOrDefault, so later args are only evaluated when
                // an earlier one is null/blank — matching the original loop's short circuit.
                return args
                    .Select(arg => arg.Evaluate(context))
                    .FirstOrDefault(value => value is not (null or string { Length: 0 }));

            // ---- Math ---------------------------------------------------------
            case "abs":
                return Math.Abs(ExpressionValues.ToNumber(args[0].Evaluate(context)));
            case "round":
                {
                    var value = ExpressionValues.ToNumber(args[0].Evaluate(context));
                    var digits = args.Count == 2
                        ? ClampDoubleToInt(ExpressionValues.ToNumber(args[1].Evaluate(context)), 0, 15)
                        : 0;
                    return Math.Round(value, digits, MidpointRounding.AwayFromZero);
                }
            case "floor":
                return Math.Floor(ExpressionValues.ToNumber(args[0].Evaluate(context)));
            case "ceil":
                return Math.Ceiling(ExpressionValues.ToNumber(args[0].Evaluate(context)));
            case "sqrt":
                {
                    var value = ExpressionValues.ToNumber(args[0].Evaluate(context));
                    if (value < 0)
                    {
                        throw new ExpressionEvaluationException("sqrt of a negative number");
                    }

                    return Math.Sqrt(value);
                }
            case "pow":
                return Math.Pow(
                    ExpressionValues.ToNumber(args[0].Evaluate(context)),
                    ExpressionValues.ToNumber(args[1].Evaluate(context)));
            case "min":
                {
                    var result = ExpressionValues.ToNumber(args[0].Evaluate(context));
                    for (var i = 1; i < args.Count; i++)
                    {
                        result = Math.Min(result, ExpressionValues.ToNumber(args[i].Evaluate(context)));
                    }

                    return result;
                }
            case "max":
                {
                    var result = ExpressionValues.ToNumber(args[0].Evaluate(context));
                    for (var i = 1; i < args.Count; i++)
                    {
                        result = Math.Max(result, ExpressionValues.ToNumber(args[i].Evaluate(context)));
                    }

                    return result;
                }

            // ---- Cast / parse -------------------------------------------------
            case "cast":
                {
                    var value = args[0].Evaluate(context);

                    // The target type may be written as a bare keyword — cast(year, string)
                    // — in which case the parser produced a FieldNode for the second
                    // argument. Use that identifier as the type name directly rather than
                    // resolving it as a (typically absent) field. A quoted string literal
                    // — cast(year, "string") — still works through normal evaluation.
                    var targetType = args[1] is FieldNode typeField
                        ? typeField.Name.Trim().ToLowerInvariant()
                        : ExpressionEngine.ToInvariantString(args[1].Evaluate(context)).Trim().ToLowerInvariant();
                    return Cast(value, targetType);
                }
            case "number":
                return ExpressionValues.ToNumber(args[0].Evaluate(context));
            case "string":
                return ExpressionEngine.ToInvariantString(args[0].Evaluate(context));

            // ---- Date ---------------------------------------------------------
            case "now":
                return DateTimeOffset.UtcNow;
            case "year":
                return (double)ToDate(args[0].Evaluate(context)).Year;
            case "month":
                return (double)ToDate(args[0].Evaluate(context)).Month;
            case "day":
                return (double)ToDate(args[0].Evaluate(context)).Day;
            case "parsedate":
                return ToDate(args[0].Evaluate(context));

            default:
                // Unreachable: parse-time validation rejects unknown names.
                throw new ExpressionEvaluationException($"function '{loweredName}' is not implemented");
        }
    }

    private static object? Cast(object? value, string targetType) => targetType switch
    {
        "int" or "integer" or "long" => Math.Truncate(ExpressionValues.ToNumber(value)),
        "double" or "float" or "number" or "decimal" => ExpressionValues.ToNumber(value),
        "string" or "text" => ExpressionEngine.ToInvariantString(value),
        "bool" or "boolean" => ExpressionValues.ToBool(value),
        _ => throw new ExpressionEvaluationException(
            $"cast target type '{targetType}' is not supported (allowed: int, long, double, string, bool)"),
    };

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static int ClampDoubleToInt(double value, int min, int max)
        => double.IsNaN(value) ? min : (int)Math.Clamp(value, min, max);

    private static DateTimeOffset ToDate(object? value) => value switch
    {
        DateTimeOffset dto => dto,
        DateTime dt when dt.Kind == DateTimeKind.Local => new DateTimeOffset(dt).ToUniversalTime(),
        DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
        long ms when ms is >= ExactAttributeValues.MinEpochMilliseconds and <= ExactAttributeValues.MaxUtcEpochMilliseconds
            => DateTimeOffset.FromUnixTimeMilliseconds(ms),
        int ms => DateTimeOffset.FromUnixTimeMilliseconds(ms),
        double ms when double.IsFinite(ms)
            && ms is >= ExactAttributeValues.MinEpochMilliseconds and <= ExactAttributeValues.MaxUtcEpochMilliseconds
            => DateTimeOffset.FromUnixTimeMilliseconds((long)ms),
        string s when DateTimeOffset.TryParse(
            s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) => parsed,
        _ => throw new ExpressionEvaluationException($"value '{ExpressionEngine.ToInvariantString(value)}' is not a date"),
    };
}
