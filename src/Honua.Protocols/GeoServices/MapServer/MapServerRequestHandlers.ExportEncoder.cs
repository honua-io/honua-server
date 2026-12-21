// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Rendering;
using Honua.Protocols.GeoServices.MapServer.Models;
using SkiaSharp;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    private readonly struct ExportEncoder(ExportParameters parameters, RasterRenderTrace trace)
    {
        internal byte[]? EncodeBlank(int width, int height, SKColor clearColor)
        {
            using var blank = CreateRenderSurface(width, height);
            if (blank is null)
            {
                return null;
            }

            blank.Canvas.Clear(clearColor);
            return Encode(blank);
        }

        internal byte[] Encode(SKSurface surface, RasterStylePlan? pointLayer = null)
        {
            var started = trace.Start();
            var imageBytes = parameters.Transparent && parameters.Format == "png"
                ? SkiaMapRenderer.EncodeInteractivePng(surface, SelectFilter(pointLayer))
                : SkiaMapRenderer.EncodeSurface(surface, parameters.Format);
            trace.Record(RasterRenderTrace.Encode, started);
            return imageBytes;
        }

        // Only direct images of small markers opt into point encoding. Keep full
        // compression for dense temporary exports and when the point encoder declines.
        private SKPngEncoderFilterFlags? SelectFilter(RasterStylePlan? pointLayer)
            => IsBinaryImageExportResponse(parameters.F) &&
               pointLayer?.SimpleCircleStyle is { StrokeWidth: 0, FillColor.Alpha: byte.MaxValue, Radius: > 0 and <= 8 }
                ? SKPngEncoderFilterFlags.None
                : null;
    }
}
