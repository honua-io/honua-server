// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public partial class RasterFeaturePagingTests
{
    private const double World = SpatialConstants.WebMercatorExtent;
    private const double RoundedWorld = 20_037_508.343;
    private const double InsideWorld = World - 0.0001;

    [UnitTheory]
    [InlineData(World, World)]
    [InlineData(-World, -World)]
    [InlineData(RoundedWorld, -RoundedWorld)]
    [InlineData(-RoundedWorld, RoundedWorld)]
    [InlineData(InsideWorld, RoundedWorld)]
    [InlineData(-InsideWorld, -RoundedWorld)]
    [InlineData(RoundedWorld, InsideWorld)]
    [InlineData(-RoundedWorld, -InsideWorld)]
    public async Task DrawAllLayerFeaturesAsync_MercatorWorldEdge_KeepsMarginAndBoundsQuery(double x, double y)
    {
        var extent = MercatorCorner(x, y);
        var viewport = CoordinateTransformer.TransformExtent(extent, 3857, 4326);
        using var bitmap = new SKBitmap(100, 100);

        var count = await DrawMarginMapAsync(bitmap, (extent, 3857), ReadEdge);

        count.Should().Be(0);
        bitmap.GetPixel(x > 0 ? 99 : 0, 50).Should().Be(SKColors.Red);
        bitmap.GetPixel(x > 0 ? 97 : 2, 50).Alpha.Should().Be(0);

        async IAsyncEnumerable<int> ReadEdge(FeatureQuery query, RasterPointBatch batch)
        {
            await Task.Yield();
            const double latitude = SpatialConstants.WebMercatorMaxLatitude;
            var bounds = ReadBounds(query);
            bounds.MinX.Should().Be(Math.Max(-180, viewport.MinX));
            bounds.MaxX.Should().Be(Math.Min(180, viewport.MaxX));
            bounds.MinY.Should().BeGreaterThanOrEqualTo(-latitude);
            bounds.MaxY.Should().BeLessThanOrEqualTo(latitude);
            bounds.MinY.Should().BeApproximately(Math.Max(-latitude, viewport.MinY), 1e-13);
            bounds.MaxY.Should().BeApproximately(Math.Min(latitude, viewport.MaxY), 1e-13);
            var margin = batch.Margin.Should().BeOfType<RasterPointMargin>().Which;
            margin.Width.Should().BePositive();
            margin.Height.Should().BePositive();
            margin.AddPoint(x + Math.CopySign(20, x), (extent.MinY + extent.MaxY) / 2);
            yield break;
        }
    }

    [UnitTheory]
    [InlineData(World + 1, InsideWorld)]
    [InlineData(-World - 1, InsideWorld)]
    [InlineData(InsideWorld, World + 1)]
    [InlineData(InsideWorld, -World - 1)]
    public async Task DrawAllLayerFeaturesAsync_MercatorPartialOverlap_LeavesQueryUnchanged(double x, double y)
    {
        var extent = MercatorCorner(x, y);
        var viewport = CoordinateTransformer.TransformExtent(extent, 3857, 4326);
        using var bitmap = new SKBitmap(100, 100);

        var count = await DrawMarginMapAsync(bitmap, (extent, 3857), ReadInterior);

        count.Should().Be(1);
        bitmap.GetPixel(50, 50).Should().Be(SKColors.Red);

        async IAsyncEnumerable<int> ReadInterior(FeatureQuery query, RasterPointBatch batch)
        {
            await Task.Yield();
            batch.Margin.Should().BeNull();
            ReadBounds(query).Should().Be(viewport);
            batch.AddPoint((extent.MinX + extent.MaxX) / 2, (extent.MinY + extent.MaxY) / 2);
            yield return 1;
        }
    }

    private static SkiaMapRenderer.RenderExtent MercatorCorner(double x, double y) =>
        new(x > 0 ? x - 1000 : x, y > 0 ? y - 1000 : y, x > 0 ? x : x + 1000, y > 0 ? y : y + 1000);

    private static SkiaMapRenderer.RenderExtent ReadBounds(FeatureQuery query)
    {
        var filter = query.SpatialFilter!.Value;
        var bounds = new SkiaMapRenderer.RenderExtent(filter.EnvelopeMinX!.Value, filter.EnvelopeMinY!.Value,
            filter.EnvelopeMaxX!.Value, filter.EnvelopeMaxY!.Value);
        filter.Srid.Should().Be(4326);
        filter.Geometry.Should().Equal(RasterMapRenderingPipeline.CreateBboxSpatialFilter(bounds, 4326).Geometry);
        return bounds;
    }
}
