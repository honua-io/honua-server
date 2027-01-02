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

    public static bool IsFloatingPointPixelType(string? pixelType)
        => string.Equals(pixelType, "32BF", StringComparison.OrdinalIgnoreCase)
            || string.Equals(pixelType, "64BF", StringComparison.OrdinalIgnoreCase);

    // Integer samples inside the 8-bit range are drawn unchanged, so null means no stretch.
    // Floating-point rasters (such as 0..1 reflectance or indices) and values outside 0..255
    // are stretched to their observed range so they do not render near-black.
    public static IReadOnlyList<StretchBounds>? Resolve(IReadOnlyList<RasterStatistics> bands)
        => ExceedsByteRange(bands) || bands.Any(static band => IsFloatingPointPixelType(band.PixelType))
            ? [.. bands.Select(static band => StretchBounds.Normalize(band.MinValue ?? 0, band.MaxValue ?? byte.MaxValue))]
            : null;

    public static bool ExceedsByteRange(IReadOnlyList<RasterStatistics> bands)
        => bands.Any(static band => band.MinValue < byte.MinValue || band.MaxValue > byte.MaxValue);
}
