// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.PrintingTools.Layout;

// Map-frame geometry shared by the rendered frame and the scale bar, so both describe the same map.
internal static class PrintFrameGeometry
{
    // Symbol sizes in styles are screen pixels at this density, as in WMS rendering.
    internal const double ReferenceDpi = 96.0;
    private const double WebMercatorRadius = 6378137.0;

    // The extent grows along its short side so the frame shows it at one scale in both axes.
    internal static SkiaMapRenderer.RenderExtent FitToFrame(SkiaMapRenderer.RenderExtent extent, int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0 || extent.Width <= 0 || extent.Height <= 0)
        {
            return extent;
        }

        var frameAspect = (double)frameWidth / frameHeight;
        var centerX = (extent.MinX + extent.MaxX) / 2.0;
        var centerY = (extent.MinY + extent.MaxY) / 2.0;
        if (extent.Width / extent.Height > frameAspect)
        {
            var halfHeight = extent.Width / frameAspect / 2.0;
            return extent with { MinY = centerY - halfHeight, MaxY = centerY + halfHeight };
        }

        var halfWidth = extent.Height * frameAspect / 2.0;
        return extent with { MinX = centerX - halfWidth, MaxX = centerX + halfWidth };
    }

    // Web Mercator stretches ground distance by 1/cos(latitude); the scale bar measures ground at the frame centre.
    internal static double GroundScaleDenominator(double mapScaleDenominator, SkiaMapRenderer.RenderExtent extent, int srid)
    {
        if (!SpatialReferenceExtensions.IsWebMercatorSrid(srid))
        {
            return mapScaleDenominator;
        }

        var centerY = (extent.MinY + extent.MaxY) / 2.0;
        var latitude = Math.Atan(Math.Sinh(centerY / WebMercatorRadius));
        return mapScaleDenominator * Math.Cos(latitude);
    }

    // The frame is drawn in reference-density units scaled up to the output density, so symbols keep
    // their printed size and zoom-gated styles see the same zoom at every dpi.
    internal static LogicalFrame Logical(int frameWidth, int frameHeight, int dpi)
    {
        var scale = dpi / ReferenceDpi;
        return new LogicalFrame(frameWidth / scale, frameHeight / scale, (float)scale);
    }

    internal readonly record struct LogicalFrame(double Width, double Height, float CanvasScale)
    {
        public int ZoomWidth => Math.Max(1, (int)Math.Round(Width));

        public int ZoomHeight => Math.Max(1, (int)Math.Round(Height));
    }
}
