// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Styling;

// One class of a classBreaks renderer: values above ExclusiveLowerBound (when set) up to and including MaxValue.
internal readonly record struct ClassRange(double? ExclusiveLowerBound, double MaxValue, object Value);

internal sealed record ClassBreakLayout
{
    public required string Field { get; init; }

    public required IReadOnlyList<ClassRange> Classes { get; init; }

    public double? MinValue { get; init; }

    public required object FallbackValue { get; init; }
}

// Builds the MapLibre expression for a classBreaks renderer as GeoServices clients draw it: only native
// numbers from minValue to the last classMaxValue reach the step, and a value outside every class
// (below, above, or in a gap between two classes) takes the fallback value.
internal static class ClassBreakExpression
{
    // True for a feature some class draws: a native number in the renderer range and outside every gap.
    public static List<object?> BuildMembership(ClassBreakLayout layout)
    {
        var membership = BuildRangeGuard(layout);
        var fieldValue = new object?[] { "get", layout.Field };
        var classes = layout.Classes;
        for (var i = 1; i < classes.Count; i++)
        {
            if (classes[i].ExclusiveLowerBound is { } lowerBound && lowerBound > classes[i - 1].MaxValue)
            {
                membership.Add(new object?[]
                {
                    "!", new object?[] { "all", new object?[] { ">", fieldValue, classes[i - 1].MaxValue }, new object?[] { "<=", fieldValue, lowerBound } }
                });
            }
        }

        return membership;
    }

    public static List<object?> Build(ClassBreakLayout layout)
    {
        var classes = layout.Classes;
        if (classes.Count == 1)
        {
            return ["case", BuildRangeGuard(layout), classes[0].Value, layout.FallbackValue];
        }

        var fieldValue = new object?[] { "get", layout.Field };

        // to-number keeps parity with StyleSuggestionGenerator for tiles that encode numbers as text.
        var step = new List<object?> { "step", new object?[] { "to-number", fieldValue }, classes[0].Value };
        for (var i = 1; i < classes.Count; i++)
        {
            var previousMax = classes[i - 1].MaxValue;
            step.Add(ClassBreakBoundary.ToStepStop(previousMax));
            if (classes[i].ExclusiveLowerBound is { } lowerBound && lowerBound > previousMax)
            {
                step.Add(layout.FallbackValue);
                step.Add(ClassBreakBoundary.ToStepStop(lowerBound));
            }

            step.Add(classes[i].Value);
        }

        return ["case", BuildRangeGuard(layout), step, layout.FallbackValue];
    }

    private static List<object?> BuildRangeGuard(ClassBreakLayout layout)
    {
        var fieldValue = new object?[] { "get", layout.Field };
        var guard = new List<object?>(StyleDefaults.BuildNumericFieldGuard(layout.Field));
        if (layout.MinValue is { } minValue)
        {
            guard.Add(new object?[] { ">=", fieldValue, minValue });
        }

        guard.Add(new object?[] { "<=", fieldValue, layout.Classes[^1].MaxValue });
        return guard;
    }
}
