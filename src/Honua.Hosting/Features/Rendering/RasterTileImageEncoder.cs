// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.InteropServices;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.ZarrParser;
using SkiaSharp;

namespace Honua.Infrastructure.Rendering;

internal static class RasterTileImageEncoder
{
    private const int LossyQuality = 85;

    // Null when the format is not a display image. Transparent pixels become black in JPEG.
    internal static (byte[] Data, string ContentType)? Encode(byte[] rgba, (int Width, int Height) size, CogTileOutputFormat format) => format switch
    {
        CogTileOutputFormat.Png => (PngEncoder.Encode(rgba, size.Width, size.Height), "image/png"),
        CogTileOutputFormat.Jpeg => EncodeLossy(rgba, size, SKEncodedImageFormat.Jpeg) is { } jpeg ? (jpeg, "image/jpeg") : null,
        CogTileOutputFormat.WebP => EncodeLossy(rgba, size, SKEncodedImageFormat.Webp) is { } webp ? (webp, "image/webp") : null,
        _ => null,
    };

    private static byte[]? EncodeLossy(byte[] rgba, (int Width, int Height) size, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(format, LossyQuality);
        return encoded?.ToArray();
    }
}
