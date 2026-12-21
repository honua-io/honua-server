// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Api.Tiles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Tiles;

[Protocol(TestProtocols.OgcApiTiles)]
public sealed class TileRendererWkbTests
{
    private static readonly TileBounds TestBounds = new(0, 0, 256, 256);

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public void Draw_LittleEndianWkbPoint_ProducesNonEmptyImage()
    {
        var wkb = BuildPointWkb(128.0, 128.0, littleEndian: true);
        var feature = Feature.Create(1, wkb);
        var features = ImmutableArray.Create(feature);

        var png = RenderTile(new(features, MetadataV2GeometryType.Point, []), TestBounds);

        png.Should().NotBeEmpty();
        png.Length.Should().BeGreaterThan(50); // PNG header alone is ~8 bytes; a drawn pixel adds more
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public void Draw_BigEndianWkbPoint_ProducesNonEmptyImage()
    {
        var wkb = BuildPointWkb(128.0, 128.0, littleEndian: false);
        var feature = Feature.Create(1, wkb);
        var features = ImmutableArray.Create(feature);

        var png = RenderTile(new(features, MetadataV2GeometryType.Point, []), TestBounds);

        png.Should().NotBeEmpty();
        png.Length.Should().BeGreaterThan(50);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public void Draw_BigAndLittleEndian_ProduceSameImage()
    {
        var lePng = RenderTile(
            new(ImmutableArray.Create(Feature.Create(1, BuildPointWkb(128.0, 128.0, littleEndian: true))), MetadataV2GeometryType.Point, []),
            TestBounds);

        var bePng = RenderTile(
            new(ImmutableArray.Create(Feature.Create(1, BuildPointWkb(128.0, 128.0, littleEndian: false))), MetadataV2GeometryType.Point, []),
            TestBounds);

        // Both should produce identical rendered output
        lePng.Should().Equal(bePng);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public void Draw_Wgs84SourceIntoWebMercatorGrid_ReprojectsBeforeRendering()
    {
        const double longitude = -157.8583;
        const double latitude = 21.3069;
        var (webMercatorX, webMercatorY) = WebMercatorMath.LonLatToWebMercator(longitude, latitude);
        var bounds = new TileBounds(
            webMercatorX - 1_000,
            webMercatorY - 1_000,
            webMercatorX + 1_000,
            webMercatorY + 1_000);

        var reprojectedByRenderer = RenderTile(
            new(ImmutableArray.Create(Feature.Create(1, BuildPointWkb(longitude, latitude, littleEndian: true))), MetadataV2GeometryType.Point, [])
            {
                SourceSrid = 4326,
                TargetSrid = 3857
            },
            bounds);

        var alreadyProjected = RenderTile(
            new(ImmutableArray.Create(Feature.Create(1, BuildPointWkb(webMercatorX, webMercatorY, littleEndian: true))), MetadataV2GeometryType.Point, []),
            bounds);

        reprojectedByRenderer.Should().Equal(alreadyProjected);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public void Draw_BigAndLittleEndianMultiPoint_ProduceSameImage()
    {
        var littleEndian = RenderTile(
            new(ImmutableArray.Create(Feature.Create(1, BuildMultiPointWkb([(64d, 64d), (192d, 192d)], littleEndian: true))), MetadataV2GeometryType.MultiPoint, []),
            TestBounds);

        var bigEndian = RenderTile(
            new(ImmutableArray.Create(Feature.Create(1, BuildMultiPointWkb([(64d, 64d), (192d, 192d)], littleEndian: false))), MetadataV2GeometryType.MultiPoint, []),
            TestBounds);

        littleEndian.Should().Equal(bigEndian);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /ogc/tiles/collections/{collectionId}/tiles/{tileMatrixSetId}/{tileMatrix}/{tileRow}/{tileCol}")]
    public void Draw_PolygonHole_RendersDifferentlyFromSolidPolygon()
    {
        var polygonWithHole = RenderTile(
            new(ImmutableArray.Create(Feature.Create(1, BuildPolygonWkb(
                [
                    [(32d, 32d), (224d, 32d), (224d, 224d), (32d, 224d), (32d, 32d)],
                    [(96d, 96d), (160d, 96d), (160d, 160d), (96d, 160d), (96d, 96d)]
                ]))), MetadataV2GeometryType.Polygon, []),
            TestBounds);

        var solidPolygon = RenderTile(
            new(ImmutableArray.Create(Feature.Create(1, BuildPolygonWkb(
                [[(32d, 32d), (224d, 32d), (224d, 224d), (32d, 224d), (32d, 32d)]]))), MetadataV2GeometryType.Polygon, []),
            TestBounds);

        polygonWithHole.Should().NotEqual(solidPolygon);
    }

    private static byte[] RenderTile(TileRenderer.TileRenderLayer layer, TileBounds bounds)
    {
        var extent = new SkiaMapRenderer.RenderExtent(bounds.XMin, bounds.YMin, bounds.XMax, bounds.YMax);
        var canvas = new TileRenderer.TileCanvas(
            bounds,
            RenderZoom.FromExtent(extent, TileRenderer.TileSize, TileRenderer.TileSize, layer.TargetSrid ?? 3857));
        using var renderer = new TileRenderer(canvas);
        renderer.Draw(layer);
        return renderer.EncodePng();
    }

    private static byte[] BuildPointWkb(double x, double y, bool littleEndian)
    {
        var wkb = new byte[21];
        wkb[0] = (byte)(littleEndian ? 1 : 0);

        if (littleEndian)
        {
            BinaryPrimitives.WriteInt32LittleEndian(wkb.AsSpan(1), 1); // Point type
            BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(5), x);
            BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(13), y);
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(wkb.AsSpan(1), 1); // Point type
            BinaryPrimitives.WriteDoubleBigEndian(wkb.AsSpan(5), x);
            BinaryPrimitives.WriteDoubleBigEndian(wkb.AsSpan(13), y);
        }

        return wkb;
    }

    private static byte[] BuildMultiPointWkb((double X, double Y)[] points, bool littleEndian)
    {
        var childSize = 21;
        var wkb = new byte[1 + 4 + 4 + (points.Length * childSize)];
        var offset = 0;

        wkb[offset++] = (byte)(littleEndian ? 1 : 0);
        WriteInt32(wkb, ref offset, 4, littleEndian);
        WriteInt32(wkb, ref offset, points.Length, littleEndian);

        // Not rewritten as .Select(...): each iteration both maps the point to WKB bytes
        // and mutates the running `offset` used to place it in `wkb`, so a LINQ projection
        // would still need a side-effecting accumulator and would read less clearly.
        foreach (var pointWkb in (points).Select(point => BuildPointWkb(point.X, point.Y, littleEndian)))
        {
            pointWkb.CopyTo(wkb, offset);
            offset += pointWkb.Length;
        }

        return wkb;
    }

    private static byte[] BuildPolygonWkb((double X, double Y)[][] rings)
    {
        var size = 1 + 4 + 4;
        foreach (var ring in rings)
        {
            size += 4 + (ring.Length * 16);
        }

        var wkb = new byte[size];
        var offset = 0;
        wkb[offset++] = 1;
        WriteInt32(wkb, ref offset, 3, littleEndian: true);
        WriteInt32(wkb, ref offset, rings.Length, littleEndian: true);

        foreach (var ring in rings)
        {
            WriteInt32(wkb, ref offset, ring.Length, littleEndian: true);
            foreach (var point in ring)
            {
                BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(offset, 8), point.X);
                offset += 8;
                BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(offset, 8), point.Y);
                offset += 8;
            }
        }

        return wkb;
    }

    private static void WriteInt32(byte[] buffer, ref int offset, int value, bool littleEndian)
    {
        if (littleEndian)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, 4), value);
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, 4), value);
        }

        offset += 4;
    }
}
