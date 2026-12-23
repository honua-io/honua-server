// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using SkiaSharp;

namespace Honua.Server.Tests.Features.Security;

internal static class DrawnPixels
{
    public static int Count(byte[] png)
    {
        using var image = SKBitmap.Decode(png);
        return Count(image, 0, image.Width);
    }

    public static int Count(SKBitmap image, int fromColumn, int toColumn)
        => Enumerable.Range(0, image.Height)
            .SelectMany(y => Enumerable.Range(fromColumn, toColumn - fromColumn).Select(x => image.GetPixel(x, y)))
            .Count(static pixel => pixel.Alpha > 0 && (pixel.Red < 250 || pixel.Green < 250 || pixel.Blue < 250));
}
