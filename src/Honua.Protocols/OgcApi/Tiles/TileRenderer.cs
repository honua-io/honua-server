// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Rendering;
using Microsoft.AspNetCore.Http;
using SkiaSharp;

namespace Honua.Protocols.Ogc.Api.Tiles;

internal static class TileRenderer
{
    internal const int TileSize = 256;

    // Features drawn near a tile edge (a point symbol, a stroke) spill over the seam, so the
    // query reaches this many pixels past the tile on every side.
    private const int QueryBufferPixels = 16;
    private const int GeographicSrid = 4326;

    internal readonly record struct TileRenderLayer(
        ImmutableArray<Feature> Features,
        MetadataV2GeometryType GeometryType,
        MapLibreStyleLayer[] StyleLayers)
    {
        public int? SourceSrid { get; init; }

        public int? TargetSrid { get; init; }
    }

    internal readonly record struct TileCanvas(TileBounds Bounds, RenderZoom Zoom);

    internal static async Task<TileCanvas> CreateCanvasAsync(
        HttpContext context,
        (TileBounds Bounds, int Srid) tile,
        CancellationToken cancellationToken)
    {
        var bounds = tile.Bounds;
        var zoom = await RasterMapRenderingPipeline.DeriveRenderZoomAsync(
            context,
            new SkiaMapRenderer.RenderExtent(bounds.XMin, bounds.YMin, bounds.XMax, bounds.YMax),
            tile.Srid,
            TileSize,
            TileSize,
            cancellationToken).ConfigureAwait(false);
        return new TileCanvas(bounds, zoom);
    }

    // A geographic buffer stays inside the valid range: a latitude past 90 degrees makes the
    // database transform into another storage CRS fail.
    internal static TileBounds BufferForQuery(TileBounds bounds, int srid)
    {
        var marginX = (bounds.XMax - bounds.XMin) * QueryBufferPixels / TileSize;
        var marginY = (bounds.YMax - bounds.YMin) * QueryBufferPixels / TileSize;
        var buffered = new TileBounds(
            bounds.XMin - marginX,
            bounds.YMin - marginY,
            bounds.XMax + marginX,
            bounds.YMax + marginY);
        return srid == GeographicSrid
            ? new TileBounds(
                Math.Max(buffered.XMin, -180),
                Math.Max(buffered.YMin, -90),
                Math.Min(buffered.XMax, 180),
                Math.Min(buffered.YMax, 90))
            : buffered;
    }

    internal static byte[] RenderTilePng(IReadOnlyList<TileRenderLayer> layers, TileCanvas tile)
    {
        using var surface = SKSurface.Create(
            new SKImageInfo(TileSize, TileSize, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        var bounds = tile.Bounds;
        var extentWidth = bounds.XMax - bounds.XMin;
        var extentHeight = bounds.YMax - bounds.YMin;
        if (layers.Count == 0 || extentWidth <= 0 || extentHeight <= 0)
        {
            return EncodePng(surface);
        }

        var scaleX = TileSize / extentWidth;
        var scaleY = TileSize / extentHeight;
        var zoom = tile.Zoom;
        foreach (var layer in layers)
        {
            SKPoint Transform(double x, double y)
            {
                if (layer.SourceSrid is { } sourceSrid &&
                    layer.TargetSrid is { } targetSrid)
                {
                    (x, y) = CoordinateTransformer.TransformPoint(x, y, sourceSrid, targetSrid);
                }

                return new SKPoint(
                    (float)((x - bounds.XMin) * scaleX),
                    (float)((bounds.YMax - y) * scaleY));
            }

            RasterMapRenderingPipeline.RenderLayerToCanvas(
                canvas,
                layer.Features,
                layer.StyleLayers,
                Transform,
                layer.GeometryType,
                zoom);
        }

        return EncodePng(surface);
    }

    private static byte[] EncodePng(SKSurface surface)
    {
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
