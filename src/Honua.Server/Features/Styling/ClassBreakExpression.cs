// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Styling;

// One class of a classBreaks renderer: values above ExclusiveLowerBound (when set) up to and including MaxValue.
internal readonly record struct ClassRange(double? ExclusiveLowerBound, double MaxValue, string Color);

internal sealed record ClassBreakLayout
{
    public required string Field { get; init; }

    public required IReadOnlyList<ClassRange> Classes { get; init; }

    public double? MinValue { get; init; }

    public required string FallbackColor { get; init; }
}

// Builds the MapLibre colour for a classBreaks renderer as GeoServices clients draw it: only native
// numbers from minValue to the last classMaxValue reach the step, and a value outside every class
// (below, above, or in a gap between two classes) takes the default symbol.
internal static class ClassBreakExpression
{
    public static List<object?> Build(ClassBreakLayout layout)
    {
        var classes = layout.Classes;
        var fieldValue = new object?[] { "get", layout.Field };

        // to-number keeps parity with StyleSuggestionGenerator for tiles that encode numbers as text.
        var step = new List<object?> { "step", new object?[] { "to-number", fieldValue }, classes[0].Color };
        for (var i = 1; i < classes.Count; i++)
        {
            var previousMax = classes[i - 1].MaxValue;
            step.Add(ClassBreakBoundary.ToStepStop(previousMax));
            if (classes[i].ExclusiveLowerBound is { } lowerBound && lowerBound > previousMax)
            {
                step.Add(layout.FallbackColor);
                step.Add(ClassBreakBoundary.ToStepStop(lowerBound));
            }

            step.Add(classes[i].Color);
        }

        var guard = new List<object?>(StyleDefaults.BuildNumericFieldGuard(layout.Field));
        if (layout.MinValue is { } minValue)
        {
            guard.Add(new object?[] { ">=", fieldValue, minValue });
        }

        guard.Add(new object?[] { "<=", fieldValue, classes[^1].MaxValue });
        return ["case", guard, step, layout.FallbackColor];
    }
}
