// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
// Portions ported from Skia (SkEdge.cpp, SkEdge.h, SkFDot6.h), Copyright 2006 The Android Open Source Project.
// Those portions are under the BSD 3-Clause license in THIRD-PARTY-NOTICES.md.

namespace Honua.Infrastructure.Rendering;

// Skia antialiases a small circle from four quadratic arcs, sampled on a grid of 4 x 4 samples per
// pixel in fixed-point arithmetic. The arcs keep their shape when a circle moves by whole subpixel
// units, so the edge positions depend only on the radius and on the vertical phase within a sample row.
internal sealed class CircleCoverageTable
{
    internal const int SamplesPerPixel = 4;
    internal const int UnitsPerPixel = SamplesPerPixel * UnitsPerSample;
    internal const int UnitsPerSample = 64;

    // Skia splits each quarter circle into two arcs from a radius of about 4.1 pixels.
    internal const int MaxRadius = 4;

    private readonly (int Left, int Right)[] _edges;

    internal CircleCoverageTable(int radius)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(radius, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(radius, MaxRadius);
        Radius = radius;
        SampleRows = 2 * radius * SamplesPerPixel;
        _edges = new (int, int)[UnitsPerSample * SampleRows];
        for (var phase = 0; phase < UnitsPerSample; phase++)
        {
            TraceCircle(phase);
        }
    }

    internal int Radius { get; }

    internal int SampleRows { get; }

    // Edge positions are 16.16 sample coordinates relative to the center.
    internal ReadOnlySpan<(int Left, int Right)> Edges(int phase) => _edges.AsSpan(phase * SampleRows, SampleRows);

    internal static int RoundToSample(int units) => (units + UnitsPerSample / 2) >> 6;

    private void TraceCircle(int phase)
    {
        var radius = Radius * UnitsPerPixel;
        var (top, middle, bottom) = (phase, phase + radius, phase + 2 * radius);
        var edges = _edges.AsSpan(phase * SampleRows, SampleRows);
        var firstRow = RoundToSample(top);
        foreach (var side in (ReadOnlySpan<int>)[-radius, radius])
        {
            StoreEdges(new Arc((0, top), (side, top), (side, middle)), edges, firstRow);
            StoreEdges(new Arc((side, middle), (side, bottom), (0, bottom)), edges, firstRow);
        }
    }

    private static void StoreEdges(Arc arc, Span<(int Left, int Right)> edges, int firstRow)
    {
        foreach (var (row, x) in arc.Trace())
        {
            ref var edge = ref edges[row - firstRow];
            edge = arc.Control.X < 0 ? (x, edge.Right) : (edge.Left, x);
        }
    }

    private readonly record struct Arc((int X, int Y) From, (int X, int Y) Control, (int X, int Y) To)
    {
        private const int FixedShift = 10;

        internal List<(int Row, int X)> Trace()
        {
            var shift = SubdivisionShift();
            var (x, y) = (Differences(From.X, Control.X, To.X), Differences(From.Y, Control.Y, To.Y));
            var rows = new List<(int, int)>();
            var start = From;
            for (var remaining = (1 << shift) - 1; remaining >= 0; remaining--)
            {
                var end = remaining == 0 ? To : (x.Next(shift), y.Next(shift));
                TraceLine(rows, start, end);
                start = end;
            }

            return rows;
        }

        private int SubdivisionShift()
        {
            var dx = Math.Abs((2 * Control.X - From.X - To.X) >> 2);
            var dy = Math.Abs((2 * Control.Y - From.Y - To.Y) >> 2);
            var distance = Math.Max(dx, dy) + (Math.Min(dx, dy) >> 1);
            var error = (distance + 16) >> 5;
            return Math.Max(1, (32 - int.LeadingZeroCount(error)) >> 1);
        }

        private ForwardDifference Differences(int from, int control, int to)
        {
            var shift = SubdivisionShift();
            var acceleration = (from - 2 * control + to) << (FixedShift - 1);
            return new ForwardDifference
            {
                Position = from << FixedShift,
                Step = ((control - from) << FixedShift) + (acceleration >> shift),
                StepChange = acceleration >> (shift - 1)
            };
        }

        private static void TraceLine(List<(int Row, int X)> rows, (int X, int Y) start, (int X, int Y) end)
        {
            var (top, bottom) = (RoundToSample(start.Y), RoundToSample(end.Y));
            if (top == bottom)
            {
                return;
            }

            var slope = ((end.X - start.X) << 16) / (end.Y - start.Y);
            var toRowCenter = top * UnitsPerSample + UnitsPerSample / 2 - start.Y;
            var x = (start.X + (int)(((long)slope * toRowCenter) >> 16)) << FixedShift;
            for (var row = top; row < bottom; row++)
            {
                rows.Add((row, x));
                x += slope;
            }
        }

        private struct ForwardDifference
        {
            internal int Position;
            internal int Step;
            internal int StepChange;

            internal int Next(int shift)
            {
                Position += Step >> (shift - 1);
                Step += StepChange;
                return Position >> FixedShift;
            }
        }
    }
}
