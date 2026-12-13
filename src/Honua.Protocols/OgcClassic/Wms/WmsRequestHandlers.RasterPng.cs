// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Rendering;
using SkiaSharp;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    // A transparent raster exported onto the request grid is already the final map.
    // Inspect the encoded image before skipping the canvas. Empty or differently
    // sized results still need the ordinary transparent frame and scaling.
    // SkiaSharp native factories can return null for malformed input or an allocation failure.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1508:Avoid dead conditional code",
        Justification = "The native codec and surface factories can return null despite their managed annotations.")]
    private static byte[]? RenderSingleRasterPng(byte[]? bytes, int width, int height)
    {
        ReadOnlySpan<byte> pngEnd = [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130];
        if (bytes is { Length: > 12 } && bytes.AsSpan().EndsWith(pngEnd))
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var codec = SKCodec.Create(stream);
            if (codec?.EncodedFormat == SKEncodedImageFormat.Png && codec.Info.Width == width && codec.Info.Height == height)
            {
                return bytes;
            }
        }

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null)
        {
            return null;
        }

        surface.Canvas.Clear(SKColors.Transparent);
        if (bytes is { Length: > 0 })
        {
            OgcClassicRasterSupport.DrawEncodedRaster(surface.Canvas, bytes, new SKRect(0, 0, width, height));
        }

        return SkiaMapRenderer.EncodeInteractiveSurface(surface, "png");
    }
}
