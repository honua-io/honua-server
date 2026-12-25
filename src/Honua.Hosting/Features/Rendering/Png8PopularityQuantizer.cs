// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.ObjectPool;

namespace Honua.Infrastructure.Rendering;

// Palette for images with more than 256 distinct RGBA values. Pixels are binned at
// 4 bits per colour channel and 3 bits of alpha, the 255 most used bins become the
// palette (their mean colours), and index 0 stays fully transparent. Alpha is binned
// like colour, so semi-transparent fills and anti-aliased edges keep their opacity.
internal static class Png8PopularityQuantizer
{
    private const int BinCount = 1 << 15;
    private const int MaxOpaqueOrPartialEntries = 255;

    // Limit idle scratch storage to 2.31 MiB. Concurrent renders never wait for a rental.
    private static readonly ObjectPool<BinStats> StatsPool =
        new DefaultObjectPoolProvider { MaximumRetained = 2 }.Create<BinStats>();

    internal static (uint[] Palette, byte[] Indices) Quantize(ReadOnlySpan<byte> rgba, byte[] indices)
    {
        var bins = StatsPool.Get();
        try
        {
            bins.Accumulate(rgba);
            return MapToPalette(rgba, indices, bins);
        }
        finally
        {
            StatsPool.Return(bins);
        }
    }

    private static (uint[] Palette, byte[] Indices) MapToPalette(ReadOnlySpan<byte> rgba, byte[] indices, BinStats bins)
    {
        var palette = SelectPalette(bins);
        var binToIndex = bins.BinToIndex;
        for (var i = 0; i < indices.Length; i++)
        {
            var offset = i * 4;
            if (rgba[offset + 3] == 0)
            {
                indices[i] = 0;
                continue;
            }

            var bin = BinOf(rgba, offset);
            // Only nontransparent pixels reach this cache, so valid indices are 1..255.
            if (binToIndex[bin] == 0)
            {
                binToIndex[bin] = (byte)NearestIndex(palette, bins.MeanColor(bin));
            }

            indices[i] = binToIndex[bin];
        }

        return (palette, indices);
    }

    private static int BinOf(ReadOnlySpan<byte> rgba, int offset)
        => ((rgba[offset] >> 4) << 11)
            | ((rgba[offset + 1] >> 4) << 7)
            | ((rgba[offset + 2] >> 4) << 3)
            | (rgba[offset + 3] >> 5);

    private static uint[] SelectPalette(BinStats bins)
    {
        var chosen = Enumerable.Range(0, BinCount)
            .Where(bin => bins.Counts[bin] > 0)
            .OrderByDescending(bin => bins.Counts[bin])
            .ThenBy(bin => bin)
            .Take(MaxOpaqueOrPartialEntries)
            .Select(bins.MeanColor);
        return [0u, .. chosen];
    }

    private static int NearestIndex(uint[] palette, uint color)
    {
        // Index 0 is reserved for fully transparent pixels (handled before calling NearestIndex).
        if (palette.Length <= 1)
        {
            return 0;
        }

        var best = 1;
        var bestDistance = long.MaxValue;
        for (var i = 1; i < palette.Length; i++)
        {
            var distance = Distance(palette[i], color);
            if (distance < bestDistance)
            {
                best = i;
                bestDistance = distance;
            }
        }

        return best;
    }

    private static long Distance(uint left, uint right)
    {
        long Channel(int shift) => ((left >> shift) & 0xFF) - (long)((right >> shift) & 0xFF);
        var (r, g, b, a) = (Channel(0), Channel(8), Channel(16), Channel(24));

        // Alpha errors are weighted double: a wrong opacity is more visible on a map than a small hue shift.
        return (r * r) + (g * g) + (b * b) + (2 * a * a);
    }

    private sealed class BinStats : IResettable
    {
        internal int[] Counts { get; } = new int[BinCount];

        internal byte[] BinToIndex { get; } = new byte[BinCount];

        private long[] Sums { get; } = new long[BinCount * 4];

        public bool TryReset()
        {
            Array.Clear(Counts);
            Array.Clear(Sums);
            Array.Clear(BinToIndex);
            return true;
        }

        internal void Accumulate(ReadOnlySpan<byte> rgba)
        {
            for (var offset = 0; offset < rgba.Length; offset += 4)
            {
                if (rgba[offset + 3] == 0)
                {
                    continue;
                }

                var bin = BinOf(rgba, offset);
                Counts[bin]++;
                for (var channel = 0; channel < 4; channel++)
                {
                    Sums[(bin * 4) + channel] += rgba[offset + channel];
                }
            }
        }

        internal uint MeanColor(int bin)
        {
            var count = Math.Max(1, Counts[bin]);
            uint Mean(int channel) => (uint)((Sums[(bin * 4) + channel] + (count / 2)) / count);
            return Mean(0) | (Mean(1) << 8) | (Mean(2) << 16) | (Mean(3) << 24);
        }
    }
}
