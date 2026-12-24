// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
// Portions follow Skia (SkScan_SAAPath.cpp), Copyright 2023 Google LLC.
// Those portions are under the BSD 3-Clause license in THIRD-PARTY-NOTICES.md.

using System.Runtime.Intrinsics;

namespace Honua.Infrastructure.Rendering;

// Coverage that one row of samples adds to sixteen adjacent pixels. Each sample adds 16.
internal static class SampleRowCoverage
{
    private const int PixelLanes = 16;
    private const int SamplesPerPixel = CircleCoverageTable.SamplesPerPixel;
    private const byte FullPixel = 64;
    private static readonly Vector128<byte>[] From = Build(static (pixel, sample) => 16 * Math.Clamp((pixel + 1) * SamplesPerPixel - sample, 0, 4));
    private static readonly Vector128<byte>[] Until = Build(static (pixel, sample) => 16 * Math.Clamp(sample - pixel * SamplesPerPixel, 0, 4));
    private static readonly Vector128<byte>[] After = Build(static (pixel, sample) => pixel > sample / SamplesPerPixel ? 1 : 0);
    private static readonly Vector128<byte>[] Before = Build(static (pixel, sample) => pixel < sample / SamplesPerPixel ? 1 : 0);

    internal static Vector128<byte> Between(int start, int end, int sampleRow)
    {
        var coverage = Vector128.SubtractSaturate(From[start] + Until[end], Vector128.Create(FullPixel));
        // Four full rows add up to 255, not 256. The last row gives up one unit between the edge pixels.
        return sampleRow == SamplesPerPixel - 1 ? coverage - (After[start] & Before[end]) : coverage;
    }

    private static Vector128<byte>[] Build(Func<int, int, int> coverage)
    {
        var rows = new Vector128<byte>[PixelLanes * SamplesPerPixel + 1];
        Span<byte> lanes = stackalloc byte[PixelLanes];
        for (var sample = 0; sample < rows.Length; sample++)
        {
            for (var pixel = 0; pixel < PixelLanes; pixel++)
            {
                lanes[pixel] = (byte)coverage(pixel, sample);
            }

            rows[sample] = Vector128.Create<byte>(lanes);
        }

        return rows;
    }
}
