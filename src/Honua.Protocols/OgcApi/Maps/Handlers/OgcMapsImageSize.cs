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

    // The image is drawn in the output CRS, so its aspect ratio follows the bbox reprojected there.
    // Pairs the in-memory transform cannot reproject keep the bbox's own aspect ratio.
    internal static SkiaMapRenderer.RenderExtent ToOutputExtent(double[] bbox, int? bboxSrid, int? outputSrid)
    {
        var extent = new SkiaMapRenderer.RenderExtent(bbox[0], bbox[1], bbox[2], bbox[3]);
        if (bboxSrid is not { } from || outputSrid is not { } to || from == to ||
            CoordinateTransformer.IsWrappedGeographicExtent(extent))
        {
            return extent;
        }

        try
        {
            var (minX, minY) = CoordinateTransformer.TransformPoint(bbox[0], bbox[1], from, to);
            var (maxX, maxY) = CoordinateTransformer.TransformPoint(bbox[2], bbox[3], from, to);
            return new SkiaMapRenderer.RenderExtent(minX, minY, maxX, maxY);
        }
        catch (NotSupportedException)
        {
            return extent;
        }
    }

    private static int ScaleDimension(double pixels)
        => (int)Math.Clamp(Math.Round(pixels, MidpointRounding.AwayFromZero), 1, MaxDimension);
}
