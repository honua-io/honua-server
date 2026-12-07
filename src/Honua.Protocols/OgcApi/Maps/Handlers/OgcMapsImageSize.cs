// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Rendering;

namespace Honua.Protocols.Ogc.Api.Maps.Handlers;

internal static class OgcMapsImageSize
{
    internal const int DefaultDimension = 256;
    internal const int MaxDimension = 4096;

    // conf/scaling: a missing width or height follows the bbox aspect ratio so the map is not
    // stretched; with neither, the longer side gets the default size.
    internal static (int Width, int Height) Resolve(
        int? width,
        int? height,
        SkiaMapRenderer.RenderExtent outputExtent)
    {
        if (width.HasValue && height.HasValue)
        {
            return (width.Value, height.Value);
        }

        var spanX = CoordinateTransformer.GetEffectiveWidth(outputExtent);
        var spanY = outputExtent.MaxY - outputExtent.MinY;
        if (!(spanX > 0 && spanY > 0))
        {
            return (width ?? DefaultDimension, height ?? DefaultDimension);
        }

        var aspect = spanX / spanY;
        return (width, height) switch
        {
            ({ } fixedWidth, null) => (fixedWidth, ScaleDimension(fixedWidth / aspect)),
            (null, { } fixedHeight) => (ScaleDimension(fixedHeight * aspect), fixedHeight),
            _ => aspect >= 1
                ? (DefaultDimension, ScaleDimension(DefaultDimension / aspect))
                : (ScaleDimension(DefaultDimension * aspect), DefaultDimension)
        };
    }

    private static int ScaleDimension(double pixels)
        => (int)Math.Clamp(Math.Round(pixels, MidpointRounding.AwayFromZero), 1, MaxDimension);
}
