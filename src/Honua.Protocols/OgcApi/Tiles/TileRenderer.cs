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

internal sealed class TileRenderer : IDisposable
{
    internal const int TileSize = 256;
    internal static readonly SKSizeI DefaultSize = new(TileSize, TileSize);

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

    internal readonly record struct TileCanvas(TileBounds Bounds, RenderZoom Zoom)
    {
        public SKSizeI Size { get; init; } = DefaultSize;
    }

    private readonly TileCanvas _tile;
    private readonly SKSurface _surface;

    internal TileRenderer(TileCanvas tile)
    {
        _tile = tile;
        _surface = SKSurface.Create(
            new SKImageInfo(tile.Size.Width, tile.Size.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        _surface.Canvas.Clear(SKColors.Transparent);
    }

    internal RenderZoom Zoom => _tile.Zoom;

    internal int FeatureCount { get; private set; }

    internal static async Task<TileCanvas> CreateCanvasAsync(
        HttpContext context,
        (TileBounds Bounds, int Srid, SKSizeI Size) tile,
        CancellationToken cancellationToken)
    {
        var bounds = tile.Bounds;
        var zoom = await RasterMapRenderingPipeline.DeriveRenderZoomAsync(
            context,
            new SkiaMapRenderer.RenderExtent(bounds.XMin, bounds.YMin, bounds.XMax, bounds.YMax),
            tile.Srid,
            tile.Size.Width,
            tile.Size.Height,
            cancellationToken).ConfigureAwait(false);
        return new TileCanvas(bounds, zoom) { Size = tile.Size };
    }

    // A geographic buffer stays inside the valid range: a latitude past 90 degrees makes the
    // database transform into another storage CRS fail.
    internal static TileBounds BufferForQuery(TileBounds bounds, int srid, SKSizeI size)
    {
        var marginX = (bounds.XMax - bounds.XMin) * QueryBufferPixels / size.Width;
        var marginY = (bounds.YMax - bounds.YMin) * QueryBufferPixels / size.Height;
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

    internal void Draw(TileRenderLayer layer)
    {
        FeatureCount += layer.Features.Length;
        var bounds = _tile.Bounds;
        var extentWidth = bounds.XMax - bounds.XMin;
        var extentHeight = bounds.YMax - bounds.YMin;
        if (extentWidth <= 0 || extentHeight <= 0)
        {
            return;
        }

        var scaleX = _tile.Size.Width / extentWidth;
        var scaleY = _tile.Size.Height / extentHeight;
        RasterMapRenderingPipeline.RenderLayerToCanvas(
            _surface.Canvas,
            layer.Features,
            layer.StyleLayers,
            Transform,
            layer.GeometryType,
            _tile.Zoom);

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
    }

    internal byte[] EncodePng()
    {
        using var image = _surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public void Dispose() => _surface.Dispose();
}
