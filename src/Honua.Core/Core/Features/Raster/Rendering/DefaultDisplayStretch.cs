// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Rendering;

public readonly record struct StretchBounds(double Lo, double Hi)
{
    public static readonly StretchBounds Byte = new(0, byte.MaxValue);

    public static StretchBounds Normalize(double lo, double hi)
        => !double.IsFinite(lo) || !double.IsFinite(hi)
            ? Byte
            : new StretchBounds(lo, hi <= lo ? lo + 1 : hi);

    public byte ToDisplayByte(double sample)
        => (byte)Math.Clamp(Math.Round((sample - Lo) * byte.MaxValue / (Hi - Lo)), byte.MinValue, byte.MaxValue);
}

// How a picture with no rendering rule turns samples into 8-bit display values.
public static class DefaultDisplayStretch
{
    public const int ColorBands = 3;

    // Samples inside the 8-bit range are drawn unchanged, so null means no stretch. Elevation,
    // analytic and reflectance rasters fall outside it and would otherwise render near-black.
    public static IReadOnlyList<StretchBounds>? Resolve(IReadOnlyList<RasterStatistics> bands)
        => bands.Any(static band => band.MinValue < byte.MinValue || band.MaxValue > byte.MaxValue)
            ? [.. bands.Select(static band => StretchBounds.Normalize(band.MinValue ?? 0, band.MaxValue ?? byte.MaxValue))]
            : null;
}
