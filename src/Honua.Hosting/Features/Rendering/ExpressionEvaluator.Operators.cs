// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Honua.Infrastructure.Rendering;

internal static partial class ExpressionEvaluator
{
    private delegate object? OperatorEvaluator(
        MapLibreExpression[] array,
        ImmutableDictionary<string, object?> properties,
        RenderZoom zoom);

    private static readonly FrozenDictionary<string, OperatorEvaluator> OperatorEvaluators =
        new Dictionary<string, OperatorEvaluator>(StringComparer.Ordinal)
        {
            ["get"] = static (array, properties, _) => EvaluateGet(array, properties),
            ["has"] = static (array, properties, _) => EvaluateHas(array, properties),
            ["zoom"] = static (_, _, zoom) => EvaluateZoom(zoom),
            ["!"] = static (array, properties, zoom) => EvaluateNot(array, properties, zoom),
            ["case"] = EvaluateCase,
            ["match"] = EvaluateMatch,
            ["step"] = EvaluateStep,
            ["interpolate"] = EvaluateInterpolate,
            ["literal"] = static (array, _, _) => array.Length > 1 ? EvaluateLiteral(array[1]) : null,
            ["to-string"] = EvaluateToString,
            ["to-number"] = static (array, properties, zoom) => EvaluateToNumber(array, properties, zoom),
            ["typeof"] = EvaluateTypeof,
            ["concat"] = EvaluateConcat,
            ["downcase"] = EvaluateDowncase,
            ["in"] = static (array, properties, zoom) => EvaluateIn(array, properties, zoom),
            ["index-of"] = static (array, properties, zoom) => EvaluateIndexOf(array, properties, zoom),
            ["length"] = static (array, properties, zoom) => EvaluateLength(array, properties, zoom),
            ["slice"] = EvaluateSlice,
            ["=="] = static (array, properties, zoom) => EvaluateComparison(array, properties, zoom, CompareEqual),
            ["!="] = static (array, properties, zoom) => EvaluateComparison(array, properties, zoom, CompareNotEqual),
            ["<"] = static (array, properties, zoom) => EvaluateComparison(array, properties, zoom, CompareLessThan),
            [">"] = static (array, properties, zoom) => EvaluateComparison(array, properties, zoom, CompareGreaterThan),
            ["<="] = static (array, properties, zoom) => EvaluateComparison(array, properties, zoom, CompareLessThanOrEqual),
            [">="] = static (array, properties, zoom) => EvaluateComparison(array, properties, zoom, CompareGreaterThanOrEqual),
            ["all"] = static (array, properties, zoom) => EvaluateAll(array, properties, zoom),
            ["any"] = static (array, properties, zoom) => EvaluateAny(array, properties, zoom),
            ["coalesce"] = EvaluateCoalesce,
            ["+"] = static (array, properties, zoom) => EvaluateArithmetic(array, properties, zoom, static (a, b) => a + b),
            ["-"] = static (array, properties, zoom) => EvaluateArithmetic(array, properties, zoom, static (a, b) => a - b),
            ["*"] = static (array, properties, zoom) => EvaluateArithmetic(array, properties, zoom, static (a, b) => a * b),
            ["/"] = static (array, properties, zoom) => EvaluateArithmetic(array, properties, zoom, static (a, b) => Math.Abs(b) > NumericEpsilon ? a / b : 0),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static readonly FrozenSet<string> SupportedOperators =
        OperatorEvaluators.Keys.ToFrozenSet(StringComparer.Ordinal);

    internal static readonly FrozenSet<string> SupportedInterpolationTypes = new[]
    {
        "linear",
        "exponential",
        "cubic-bezier",
    }.ToFrozenSet(StringComparer.Ordinal);
}
