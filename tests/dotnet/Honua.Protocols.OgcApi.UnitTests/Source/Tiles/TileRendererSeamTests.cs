// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Api.Tiles;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class TileRendererSeamTests
{
    private static readonly TileBounds Tile = new(0, 0, 256, 256);

    [Fact]
    public void BufferForQuery_ExtendsTheTileBySixteenPixelsOnEverySide()
    {
        var buffered = TileRenderer.BufferForQuery(Tile, 3857, TileRenderer.DefaultSize);

        buffered.Should().Be(new TileBounds(-16, -16, 272, 272));
    }

    [Fact]
    public void BufferForQuery_GeographicWorldTile_StaysInsideValidRange()
    {
        var buffered = TileRenderer.BufferForQuery(new TileBounds(-180, -90, 0, 90), 4326, TileRenderer.DefaultSize);

        buffered.Should().Be(new TileBounds(-180, -90, 11.25, 90));
    }

    [Fact]
    public void Draw_PointJustPastTheTileEdge_DrawsItsSymbolAcrossTheSeam()
    {
        var pointOnePixelPastRightEdge = new Feature
        {
            Id = 1,
            Geometry = new WKBWriter().Write(new Point(257, 128)),
            Attributes = ImmutableDictionary<string, object?>.Empty
        };

        using var renderer = new TileRenderer(
            new TileRenderer.TileCanvas(Tile, RenderZoom.FromExtent(new SkiaMapRenderer.RenderExtent(Tile.XMin, Tile.YMin, Tile.XMax, Tile.YMax), TileRenderer.TileSize, TileRenderer.TileSize, 3857)));
        renderer.Draw(new TileRenderer.TileRenderLayer([pointOnePixelPastRightEdge], MetadataV2GeometryType.Point, []));

        using var bitmap = SKBitmap.Decode(renderer.EncodePng());
        bitmap.GetPixel(255, 128).Alpha.Should().BeGreaterThan(0);
    }
}
