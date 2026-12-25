// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.TestKit.Infrastructure;

// Parallel diagonal bands, each with one hole. The bands do not touch, but the envelope of each overlaps those of
// most others, so only the shapes tell which band a hole lies in.
public static class DiagonalBandRings
{
    private const int PointsPerSide = 45;
    private const int Step = 2_000;
    private const int BandSpacing = 20;

    // The clockwise shells first, then the counter-clockwise holes in the opposite order.
    public static IEnumerable<(int X, int Y)[]> Create(int bands)
        => Enumerable.Range(0, bands).Select(band => Shell(band * BandSpacing))
            .Concat(Enumerable.Range(0, bands).Reverse().Select(band => Hole(band * BandSpacing)));

    private static (int X, int Y)[] Shell(int offset)
        => [.. Band([.. Enumerable.Range(0, PointsPerSide).Select(index => (index * Step, (index * Step) + offset))], height: 12).Reverse()];

    private static (int X, int Y)[] Hole(int offset)
        => Band([.. Enumerable.Range(0, PointsPerSide - 1).Select(index => ((index * Step) + 10, (index * Step) + 14 + offset))], height: 4);

    private static (int X, int Y)[] Band((int X, int Y)[] bottom, int height)
        => [.. bottom, .. bottom.Reverse().Select(point => (point.X, point.Y + height)), bottom[0]];
}
