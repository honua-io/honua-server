// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using NetTopologySuite.IO;

namespace Honua.Hosting.UnitTests.Source.Infrastructure.Rendering;

public sealed class RasterTileQueryMarginTests
{
    [UnitTest]
    public void CreateBufferedTileSpatialFilter_ExpandsWebMercatorTileBySixteenPixels()
    {
        var extent = new SkiaMapRenderer.RenderExtent(0d, 0d, 2560d, 2560d);

        var filter = RasterMapRenderingPipeline.CreateBufferedTileSpatialFilter(extent, tileSrid: 3857);
        var envelope = new WKBReader().Read(filter.Geometry).EnvelopeInternal;

        envelope.MinX.Should().BeApproximately(-160d, 1e-6);
        envelope.MinY.Should().BeApproximately(-160d, 1e-6);
        envelope.MaxX.Should().BeApproximately(2720d, 1e-6);
        envelope.MaxY.Should().BeApproximately(2720d, 1e-6);
        filter.Srid.Should().Be(3857);
    }

    [UnitTest]
    public void CreateBufferedTileSpatialFilter_ClampsGeographicTileToWorldBounds()
    {
        var extent = new SkiaMapRenderer.RenderExtent(-179d, -89d, 179d, 89d);

        var filter = RasterMapRenderingPipeline.CreateBufferedTileSpatialFilter(extent, tileSrid: 4326);
        var envelope = new WKBReader().Read(filter.Geometry).EnvelopeInternal;

        envelope.MinX.Should().Be(-180d);
        envelope.MinY.Should().Be(-90d);
        envelope.MaxX.Should().Be(180d);
        envelope.MaxY.Should().Be(90d);
        filter.Srid.Should().Be(4326);
    }

    [UnitTest]
    public void CreateBufferedTileSpatialFilter_WebMercatorZoom2WestEdge_ClampsWestBoundAndKeepsInteriorMargins()
    {
        const double limit = RasterMapRenderingPipeline.WebMercatorWorldLimit;
        var half = limit / 2d;
        var extent = new SkiaMapRenderer.RenderExtent(-limit, 0d, -half, half);

        var filter = RasterMapRenderingPipeline.CreateBufferedTileSpatialFilter(extent, tileSrid: 3857);
        var envelope = new WKBReader().Read(filter.Geometry).EnvelopeInternal;

        envelope.MinX.Should().Be(-limit);
        envelope.MaxX.Should().BeGreaterThan(-half);
        envelope.MinY.Should().BeLessThan(0d);
        envelope.MaxY.Should().BeGreaterThan(half);
        filter.Srid.Should().Be(3857);
    }

    [UnitTest]
    public void CreateBufferedTileSpatialFilter_WebMercatorWorldTile_ClampsAllEdgesToWorldBounds()
    {
        const double limit = RasterMapRenderingPipeline.WebMercatorWorldLimit;
        var extent = new SkiaMapRenderer.RenderExtent(-limit, -limit, limit, limit);

        var filter = RasterMapRenderingPipeline.CreateBufferedTileSpatialFilter(extent, tileSrid: 3857);
        var envelope = new WKBReader().Read(filter.Geometry).EnvelopeInternal;

        envelope.MinX.Should().Be(-limit);
        envelope.MinY.Should().Be(-limit);
        envelope.MaxX.Should().Be(limit);
        envelope.MaxY.Should().Be(limit);
        filter.Srid.Should().Be(3857);
    }
}
