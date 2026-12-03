// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Styling;

// An Esri class includes its classMaxValue, while a MapLibre step stop starts the next class at the
// stop itself. The adjacent representable double separates the two, so a value equal to a class
// maximum draws, and reads back, in the class it closes.
internal static class ClassBreakBoundary
{
    internal static double ToStepStop(double classMaxValue) => Math.BitIncrement(classMaxValue);

    internal static double ToClassMaxValue(double stepStop) => Math.BitDecrement(stepStop);
}
