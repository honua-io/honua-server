// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Rasters.Warp;

namespace Honua.Core.Features.Raster.Rendering;

public readonly record struct RasterRenderInput(RasterBlock Block, RasterRenderSpec Spec, RasterBandSelection Held);

// Draws a block of source samples as unpremultiplied RGBA. Every raster tile route with render parameters uses it,
// whether its samples were stored on the tile grid, reprojected, exported by the database or sliced from an array.
public static class RasterBlockRenderer
{
    private const int BytesPerPixel = 4;
    private const int CancellationCheckMask = 63;

    public static byte[] RenderRgba(RasterBlock block, RasterRenderSpec spec, RasterBandSelection held)
        => RenderRgba(new RasterRenderInput(block, spec, held), CancellationToken.None);

    public static byte[] RenderRgba(RasterRenderInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input.Block);
        ArgumentNullException.ThrowIfNull(input.Spec);
        cancellationToken.ThrowIfCancellationRequested();
        var (block, spec, held) = input;
        var planes = RasterBandEvaluator.Evaluate(input, cancellationToken);
        var rgba = new byte[checked(block.Mask.Length * BytesPerPixel)];
        var writer = SelectWriter(spec, planes);
        for (var pixel = 0; pixel < block.Mask.Length; pixel++)
        {
            if ((pixel & CancellationCheckMask) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var target = rgba.AsSpan(pixel * BytesPerPixel, BytesPerPixel);
            if (planes.IsVisible[pixel])
            {
                writer(pixel, target);
            }

            if (!spec.ReturnMask)
            {
                target[3] = byte.MaxValue;
            }
        }

        return rgba;
    }

    private delegate void PixelWriter(int pixel, Span<byte> target);

    private static PixelWriter SelectWriter(RasterRenderSpec spec, RasterOutputPlanes planes)
    {
        var bands = planes.Bands;
        if (spec.ColormapIntervals is { } intervals)
        {
            var ordered = intervals.OrderBy(static interval => interval.Min).ThenBy(static interval => interval.Max)
                .Select(interval => interval with { Min = planes.AtSamplePrecision(interval.Min), Max = planes.AtSamplePrecision(interval.Max) })
                .ToArray();
            return (pixel, target) => WriteInterval(ordered, Rescale(spec, bands[0][pixel], 0), target);
        }

        if (spec.Colormap is { } colormap)
        {
            var colors = colormap.Entries.OrderBy(static entry => entry.Value).GroupBy(entry => planes.AtSamplePrecision(entry.Value)).ToDictionary(static group => group.Key, static group => group.Last());
            return (pixel, target) => WriteEntry(colors, planes.AtSamplePrecision(Rescale(spec, bands[0][pixel], 0)), target);
        }

        if (RasterColormapCatalog.Find(spec.ColormapName) is { } table)
        {
            return (pixel, target) => table.Span.Slice(ToByte(spec, bands[0][pixel], 0) * BytesPerPixel, BytesPerPixel).CopyTo(target);
        }

        return bands.Length == 1
            ? (pixel, target) => WriteGrey(ToByte(spec, bands[0][pixel], 0), target)
            : ChannelWriter(spec, bands);
    }

    // Three bands are red, green and blue; a fourth is the opacity.
    private static PixelWriter ChannelWriter(RasterRenderSpec spec, double[][] bands)
        => (pixel, target) =>
        {
            target[3] = byte.MaxValue;
            for (var band = 0; band < bands.Length; band++)
            {
                target[band] = ToByte(spec, bands[band][pixel], band);
            }
        };

    private static void WriteGrey(byte grey, Span<byte> target)
    {
        target[..3].Fill(grey);
        target[3] = byte.MaxValue;
    }

    private static void WriteEntry(Dictionary<double, RasterColormapEntry> colors, double value, Span<byte> target)
    {
        if (colors.TryGetValue(value, out var color))
        {
            (target[0], target[1], target[2], target[3]) = (color.Red, color.Green, color.Blue, color.Alpha);
        }
    }

    // Intervals include their lower bound and exclude their upper one; where two overlap, the one that starts later wins.
    private static void WriteInterval(RasterColormapInterval[] intervals, double value, Span<byte> target)
    {
        for (var i = intervals.Length - 1; i >= 0; i--)
        {
            var interval = intervals[i];
            if (value >= interval.Min && value < interval.Max)
            {
                (target[0], target[1], target[2], target[3]) = (interval.Red, interval.Green, interval.Blue, interval.Alpha);
                return;
            }
        }
    }

    // A colormap reads the rescaled value as the whole display level it is drawn with.
    private static double Rescale(RasterRenderSpec spec, double value, int band)
        => spec.Rescale is { Count: > 0 } ? ToByte(spec, value, band) : value;

    // One range serves every band; with fewer ranges than bands the last one covers the rest. Rescaled values drop their
    // fraction, as the pictures the database stretches do.
    private static byte ToByte(RasterRenderSpec spec, double value, int band)
    {
        if (spec.Rescale is not { Count: > 0 } ranges)
        {
            return (byte)Math.Clamp(Math.Round(value), byte.MinValue, byte.MaxValue);
        }

        var range = ranges[Math.Min(band, ranges.Count - 1)];
        var span = range.Max - range.Min;
        var level = Math.Abs(span) < double.Epsilon ? 0 : (value - range.Min) * byte.MaxValue / span;
        return (byte)Math.Clamp(level, byte.MinValue, byte.MaxValue);
    }
}
