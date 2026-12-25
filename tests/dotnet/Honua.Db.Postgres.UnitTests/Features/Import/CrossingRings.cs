// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.UnitTests.Features.Import;

// One ring whose vertical strokes cross all of its horizontal strokes.
internal static class CrossingRings
{
    public static (double X, double Y)[] Weave(int strokes)
    {
        var ring = new List<(double X, double Y)>();
        for (var stroke = 0; stroke < strokes; stroke++)
        {
            var isUpward = stroke % 2 == 0;
            ring.Add((stroke, isUpward ? -1 : strokes));
            ring.Add((stroke + 0.4, isUpward ? strokes : -1));
        }

        for (var stroke = 0; stroke < strokes; stroke++)
        {
            var isLeftward = stroke % 2 == 0;
            ring.Add((isLeftward ? strokes : -1, stroke + 0.3));
            ring.Add((isLeftward ? -1 : strokes, stroke + 0.6));
        }

        ring.Add(ring[0]);
        return [.. ring];
    }
}
