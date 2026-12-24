// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Rendering;

public static class RasterColormapInterpolator
{
    // Interpolates between the two entries around the value and clamps outside them; entries are ordered by value.
    public static (byte R, byte G, byte B, byte A) At(RasterColormap colormap, double value)
    {
        ArgumentNullException.ThrowIfNull(colormap);
        var entries = colormap.Entries;
        if (entries.Count == 0)
        {
            return (0, 0, 0, 0);
        }

        if (value <= entries[0].Value)
        {
            return ColorOf(entries[0]);
        }

        // Stops may be unsorted, so the last one is checked before the search.
        if (value >= entries[^1].Value)
        {
            return ColorOf(entries[^1]);
        }

        for (var i = 1; i < entries.Count; i++)
        {
            if (value <= entries[i].Value)
            {
                return Blend(entries[i - 1], entries[i], value);
            }
        }

        return ColorOf(entries[^1]);
    }

    // One RGBA entry for each 8-bit display value.
    public static byte[] Sample(RasterColormap colormap)
    {
        var table = new byte[RasterColormapCatalog.EntryCount * 4];
        for (var value = 0; value < RasterColormapCatalog.EntryCount; value++)
        {
            (table[value * 4], table[(value * 4) + 1], table[(value * 4) + 2], table[(value * 4) + 3]) = At(colormap, value);
        }

        return table;
    }

    private static (byte R, byte G, byte B, byte A) ColorOf(RasterColormapEntry entry)
        => (entry.Red, entry.Green, entry.Blue, entry.Alpha);

    private static (byte R, byte G, byte B, byte A) Blend(RasterColormapEntry low, RasterColormapEntry high, double value)
    {
        var span = high.Value - low.Value;
        var t = span <= 0 ? 0 : (value - low.Value) / span;
        return (Lerp(low.Red, high.Red, t), Lerp(low.Green, high.Green, t), Lerp(low.Blue, high.Blue, t), Lerp(low.Alpha, high.Alpha, t));
    }

    private static byte Lerp(byte a, byte b, double t)
        => (byte)Math.Clamp((int)Math.Round(a + ((b - a) * t)), 0, 255);
}
