// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public partial class RasterFeaturePagingTests
{
    private const int LayerId = 17;
    private const string RedCircleStyle =
        """[{"id":"p","type":"circle","paint":{"circle-radius":4,"circle-color":"#ff0000"}}]""";

    private const string CasingUnderCentreStyle = """
        [{"id":"casing","type":"circle","paint":{"circle-radius":12,"circle-color":"#0000ff"}},
         {"id":"centre","type":"circle","paint":{"circle-radius":4,"circle-color":"#ff0000"}}]
        """;

    [UnitTest]
    public async Task RenderBoundStyleVectorLayersAsync_FeaturesBeyondFirstPage_DrawsEveryPage()
    {
        var reader = CreateTwoPageReader(
            firstPage: Feature.Create(1, TestGeometries.WkbPoint(20, 50), ImmutableDictionary<string, object?>.Empty),
            secondPage: Feature.Create(2, TestGeometries.WkbPoint(80, 50), ImmutableDictionary<string, object?>.Empty));

        var png = await RasterMapRenderingPipeline.RenderBoundStyleVectorLayersAsync(
            reader,
            Substitute.For<ILayerStyleCatalog>(),
            [new RasterMapRenderingPipeline.BoundStyleVectorLayer(LayerId, MetadataV2GeometryType.Point, 3857, RedCircleStyle) { Publication = null }],
            new SkiaMapRenderer.RenderExtent(0, 0, 100, 100),
            requestSrid: 3857,
            imageWidth: 100,
            imageHeight: 100,
            maxFeatures: 1,
            format: "png",
            transparent: true,
            backgroundColor: null,
            CancellationToken.None);

        using var bitmap = SKBitmap.Decode(png);
        bitmap.GetPixel(20, 50).Red.Should().Be(255, "the first page is drawn");
        bitmap.GetPixel(80, 50).Red.Should().Be(255, "a feature past the page size is drawn too");
    }

    [UnitTest]
    public async Task RenderBoundStyleVectorLayersAsync_MultiPassStyleAcrossPages_DrawsEachPassOverEveryPage()
    {
        var reader = CreateTwoPageReader(
            firstPage: Feature.Create(1, TestGeometries.WkbPoint(50, 50), ImmutableDictionary<string, object?>.Empty),
            secondPage: Feature.Create(2, TestGeometries.WkbPoint(58, 50), ImmutableDictionary<string, object?>.Empty));

        var png = await RasterMapRenderingPipeline.RenderBoundStyleVectorLayersAsync(
            reader,
            Substitute.For<ILayerStyleCatalog>(),
            [new RasterMapRenderingPipeline.BoundStyleVectorLayer(LayerId, MetadataV2GeometryType.Point, 3857, CasingUnderCentreStyle) { Publication = null }],
            new SkiaMapRenderer.RenderExtent(0, 0, 100, 100),
            requestSrid: 3857,
            imageWidth: 100,
            imageHeight: 100,
            maxFeatures: 1,
            format: "png",
            transparent: true,
            backgroundColor: null,
            CancellationToken.None);

        using var bitmap = SKBitmap.Decode(png);
        bitmap.GetPixel(50, 50).Should().Be(SKColors.Red, "a later page's casing must not cover an earlier page's centre");
    }

    [UnitTest]
    public async Task ReadDrawBatchesAsync_MultiPassStyleAcrossPages_KeepsTheLastPassOnTopForStaticAndPrintedMaps()
    {
        var styleLayers = StyleTranslator.ParseStyleLayers(CasingUnderCentreStyle);
        using var bitmap = new SKBitmap(new SKImageInfo(100, 100, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        using var renderer = new SkiaMapRenderer();
        var source = new LayerFeatureSource
        {
            Reader = CreateTwoPageReader(
                firstPage: Feature.Create(1, TestGeometries.WkbPoint(50, 50), ImmutableDictionary<string, object?>.Empty),
                secondPage: Feature.Create(2, TestGeometries.WkbPoint(58, 50), ImmutableDictionary<string, object?>.Empty)),
            LayerId = LayerId,
            Publication = null,
            Query = new FeatureQuery { Limit = 1 }
        };

        await foreach (var features in RasterMapRenderingPipeline.ReadDrawBatchesAsync(source, styleLayers, CancellationToken.None))
        {
            renderer.RenderFeaturesOnCanvas(
                canvas, features, styleLayers, new SkiaMapRenderer.RenderExtent(0, 0, 100, 100), 100, 100, MetadataV2GeometryType.Point, RenderZoom.At(10));
        }

        canvas.Flush();
        bitmap.GetPixel(50, 50).Should().Be(SKColors.Red, "a later page's casing must not cover an earlier page's centre");
    }

    [UnitTest]
    public async Task ReadDrawBatchesAsync_SeveralPages_ReadsEachPageThroughThePublishedLayer()
    {
        var published = new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "published" }, ResourceId = "resource" };
        var layerPerPage = new List<MetadataV2Layer?>();
        var layerWhileDrawing = new List<MetadataV2Layer?>();
        var reader = Substitute.For<IFeatureReader, IPagedFeatureReader>();
        ((IPagedFeatureReader)reader).QueryPageAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Yield();
                layerPerPage.Add(LayerDefinitionFilterScope.Current);
                return PagedQueryResult<Feature>.Create(
                    [Feature.Create(layerPerPage.Count, TestGeometries.WkbPoint(50, 50))], hasMoreResults: layerPerPage.Count < 3);
            });
        var source = new LayerFeatureSource
        {
            Reader = reader,
            LayerId = LayerId,
            Publication = published,
            Query = new FeatureQuery { Limit = 1 }
        };

        await foreach (var _ in RasterMapRenderingPipeline.ReadDrawBatchesAsync(
            source, StyleTranslator.ParseStyleLayers(CasingUnderCentreStyle), CancellationToken.None))
        {
            layerWhileDrawing.Add(LayerDefinitionFilterScope.Current);
        }

        layerPerPage.Should().HaveCountGreaterThanOrEqualTo(3).And.OnlyContain(layer => ReferenceEquals(layer, published));
        layerWhileDrawing.Should().OnlyContain(static layer => layer == null);
    }

    [UnitTheory]
    [InlineData("[]", "id")]
    [InlineData(RedCircleStyle, "id")]
    [InlineData("[]", null)]
    [InlineData(RedCircleStyle, null)]
    public async Task DrawAllLayerFeaturesAsync_StreamedPoints_MatchesFeaturePagePixels(string style, string? orderField)
    {
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore, IRasterPointBatchReader>();
        ((IRasterPointBatchReader)reader).SupportsImplicitPrimaryKeyOrder.Returns(orderField is null);
        ((IRasterPointBatchReader)reader).StreamRasterPointBatchesAsync(
            Arg.Is<FeatureQuery>(q => q.Offset == 0 && q.Limit == null),
            Arg.Is<RasterPointBatch>(batch => batch.Capacity == 1024),
            Arg.Any<CancellationToken>()).Returns(call => PointPages(call.Arg<RasterPointBatch>()));

        using var actual = new SKBitmap(100, 100);
        using var expected = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(actual);
        using var reference = new SKCanvas(expected);
        canvas.Clear(SKColors.Transparent);
        reference.Clear(SKColors.Transparent);
        var draw = CreatePointDraw(reader, canvas, style) with
        {
            IsTile = orderField is null,
            Query = new FeatureQuery
            {
                Limit = 1024,
                OrderBy = orderField is null ? null : [OrderByClause.Asc(orderField)],
                ExcludeAttributes = true
            }
        };

        DrawReferencePages(reference, draw);

        var count = await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw, CancellationToken.None);

        count.Should().Be(1026);
        actual.Pixels.Should().Equal(expected.Pixels);
    }

    public enum RenderTarget
    {
        Map,
        Tile
    }

    [UnitTheory]
    [InlineData(RenderTarget.Map, RedCircleStyle)]
    [InlineData(RenderTarget.Tile, CasingUnderCentreStyle)]
    public async Task DrawAllLayerFeaturesAsync_NoExplicitOrder_PagesMapsAndMultiPassTiles(
        RenderTarget target, string style)
    {
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore, IRasterPointBatchReader>();
        ((IRasterPointBatchReader)reader).SupportsImplicitPrimaryKeyOrder.Returns(true);
        reader.QueryAsync(LayerId, Arg.Is<FeatureQuery>(q => q.Limit == 1024 && q.Offset == 0), CancellationToken.None)
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(1, TestGeometries.WkbPoint(20, 50))]));
        using var bitmap = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bitmap);
        var draw = CreatePointDraw(reader, canvas, style) with { IsTile = target == RenderTarget.Tile };

        var count = await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw, CancellationToken.None);

        count.Should().Be(1);
        await reader.Received(1).QueryAsync(LayerId, Arg.Any<FeatureQuery>(), CancellationToken.None);
    }

    [UnitTest]
    public async Task DrawAllLayerFeaturesAsync_ClipsExteriorCirclesWithoutChangingPageDensity()
    {
        using var actual = new SKBitmap(100, 100);
        var extent = new SkiaMapRenderer.RenderExtent(0, 0, 100, 50);

        var count = await DrawMarginMapAsync(actual, (extent, 4326), (_, batch) => MarginPages(batch));

        count.Should().Be(1024);
        actual.GetPixel(99, 50).Should().Be(SKColors.Red);
        actual.GetPixel(95, 50).Alpha.Should().Be(0);
        actual.GetPixel(20, 20).Should().Be(SKColors.Red);
    }

    [UnitTheory]
    [InlineData(8_000_000d)]
    [InlineData(19_000_000d)]
    public async Task DrawAllLayerFeaturesAsync_MercatorMap_ExpandsGeographicSearchAndDrawsInMetres(double southY)
    {
        using var actual = new SKBitmap(100, 100);
        var extent = new SkiaMapRenderer.RenderExtent(0, southY, 1_000_000, southY + 1_000_000);

        var count = await DrawMarginMapAsync(actual, (extent, 3857), (_, batch) => MercatorMarginPage(batch, southY));

        count.Should().Be(0);
        actual.GetPixel(50, 99).Should().Be(SKColors.Red);
        actual.GetPixel(50, 95).Alpha.Should().Be(0);
    }

    [UnitTheory]
    [InlineData(4326, 179.9)]
    [InlineData(4326, -179.9)]
    [InlineData(3857, 179.9)]
    [InlineData(3857, -179.9)]
    public async Task DrawAllLayerFeaturesAsync_ShiftedDatelineSymbol_ClipsOnlyAtFacingEdge(int srid, double edge)
    {
        var east = edge > 0;
        var geographic = new SkiaMapRenderer.RenderExtent(east ? edge - 20 : edge, -10, east ? edge : edge + 20, 10);
        var extent = CoordinateTransformer.TransformExtent(geographic, 4326, srid);
        // A shifted exterior centre two pixels beyond the edge must stay outside the viewport.
        var shifted = CoordinateTransformer.TransformPoint(edge + (east ? 0.4 : -0.4), 0, 4326, srid);
        using var actual = new SKBitmap(100, 100);

        var count = await DrawMarginMapAsync(actual, (extent, srid), (_, batch) => DatelineMarginPage(batch, shifted.X));

        count.Should().Be(0);
        actual.GetPixel(east ? 99 : 0, 50).Should().Be(SKColors.Red);
        actual.GetPixel(east ? 97 : 2, 50).Alpha.Should().Be(0);
        actual.GetPixel(east ? 0 : 99, 50).Alpha.Should().Be(0);
    }

    private static async Task<int> DrawMarginMapAsync(
        SKBitmap bitmap,
        (SkiaMapRenderer.RenderExtent Extent, int Srid) map,
        Func<FeatureQuery, RasterPointBatch, IAsyncEnumerable<int>> pages)
    {
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore, IRasterPointBatchReader>();
        ((IRasterPointBatchReader)reader).StreamRasterPointBatchesAsync(
            Arg.Any<FeatureQuery>(), Arg.Any<RasterPointBatch>(), Arg.Any<CancellationToken>())
            .Returns(call => pages(call.Arg<FeatureQuery>(), call.Arg<RasterPointBatch>()));
        var (extent, srid) = map;
        var viewport = CoordinateTransformer.TransformExtent(extent, srid, 4326);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        var draw = CreatePointDraw(reader, canvas, RedCircleStyle) with
        {
            Extent = extent,
            Transform = SkiaMapRenderer.BuildTransform(extent, bitmap.Width, bitmap.Height),
            Query = new FeatureQuery
            {
                OrderBy = [OrderByClause.Asc("id")],
                ExcludeAttributes = true,
                Limit = 1024,
                SpatialReferenceSrid = 4326,
                OutputSrid = srid,
                SpatialFilter = RasterMapRenderingPipeline.CreateBboxSpatialFilter(viewport, 4326)
            }
        };

        return await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw, CancellationToken.None);
    }

    private static async IAsyncEnumerable<int> DatelineMarginPage(RasterPointBatch batch, double shiftedX)
    {
        await Task.Yield();
        var margin = batch.Margin.Should().BeOfType<RasterPointMargin>().Which;
        margin.Width.Should().BeApproximately(1d, 1e-10, "five pixels of longitude must extend across the seam");
        margin.AddPoint(shiftedX, 0);
        yield break;
    }

    private static async IAsyncEnumerable<int> MercatorMarginPage(RasterPointBatch batch, double southY)
    {
        await Task.Yield();
        var margin = batch.Margin.Should().BeOfType<RasterPointMargin>().Which;
        var south = CoordinateTransformer.WebMercatorToLonLat(0, southY);
        var padded = CoordinateTransformer.WebMercatorToLonLat(50_000, southY - 50_000);
        margin.Width.Should().BeApproximately(padded.Lon, 1e-10);
        margin.Height.Should().BeApproximately(south.Lat - padded.Lat, 1e-10);
        margin.AddPoint(500_000, southY - 10_000);
        yield break;
    }

    private static async IAsyncEnumerable<int> MarginPages(RasterPointBatch batch)
    {
        await Task.Yield();
        var margin = batch.Margin.Should().BeOfType<RasterPointMargin>().Which;
        margin.Width.Should().Be(5);
        margin.Height.Should().Be(2.5);
        margin.AddPoint(101, 25);
        batch.AddPoint(20, 40);
        yield return 1024;
    }

    private static RasterLayerDraw CreatePointDraw(IFeatureReader reader, SKCanvas canvas, string style)
        => new()
        {
            Reader = reader,
            LayerId = LayerId,
            Publication = null,
            Canvas = canvas,
            GeometryType = MetadataV2GeometryType.Point,
            StylePlan = RasterMapRenderingPipeline.BuildRasterStylePlanFromJson(style),
            Query = new FeatureQuery { Limit = 1024, ExcludeAttributes = true },
            Extent = new SkiaMapRenderer.RenderExtent(0, 0, 100, 100),
            ImageWidth = 100,
            ImageHeight = 100,
            Zoom = RenderZoom.At(10),
            Transform = static (x, y) => new SKPoint((float)x, 100 - (float)y)
        };

    public enum ReaderOrder
    {
        ImplicitPrimaryKey,
        Unspecified
    }

    [UnitTheory]
    [InlineData(ReaderOrder.ImplicitPrimaryKey, 1026, 0)]
    [InlineData(ReaderOrder.Unspecified, 1, 1)]
    public async Task RenderRasterTileV2Async_NoExplicitOrder_StreamsOnlyWithReaderGuarantee(
        ReaderOrder order, int featureCount, int expectedPageReads)
    {
        using var cancellation = new CancellationTokenSource();
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore, IRasterPointBatchReader>();
        var points = (IRasterPointBatchReader)reader;
        points.SupportsImplicitPrimaryKeyOrder.Returns(order == ReaderOrder.ImplicitPrimaryKey);
        ImmutableArray<string> masks = ["private"];
        points.StreamRasterPointBatchesAsync(
            Arg.Is<FeatureQuery>(q => q.OrderBy == null && q.Limit == null && q.Offset == 0 &&
                q.ExcludeAttributes && q.EnforcedMaskedFields == masks && q.OutputSrid == 3857 && q.SpatialFilter != null),
            Arg.Is<RasterPointBatch>(batch => batch.Capacity == 1024),
            cancellation.Token).Returns(call => PointPages(call.Arg<RasterPointBatch>()));
        reader.QueryAsync(LayerId,
            Arg.Is<FeatureQuery>(q => q.Limit == 1024 && q.Offset == 0 && q.EnforcedMaskedFields == masks),
            cancellation.Token).Returns(QueryResult<Feature>.Create(1, [Feature.Create(1, TestGeometries.WkbPoint(0, 0))]));
        using var services = new ServiceCollection()
            .AddSingleton<IFeatureReader>(reader)
            .AddSingleton(Substitute.For<ILayerStyleCatalog>())
            .AddSingleton<RasterRenderCapacityLimiter>()
            .BuildServiceProvider();
        var layer = new RasterMapRenderingPipeline.RenderLayerDescriptor(
            LayerId, true, MetadataV2GeometryType.Point, EnforcedMaskedFields: masks);

        var result = await RasterMapRenderingPipeline.RenderRasterTileV2Async(
            new DefaultHttpContext { RequestServices = services }, 4326, [layer], 0, 0, 0, 1024, cancellation.Token);

        result.IsSuccess.Should().BeTrue();
        result.FeatureCount.Should().Be(featureCount);
        await reader.Received(expectedPageReads).QueryAsync(LayerId, Arg.Any<FeatureQuery>(), cancellation.Token);
    }

    private static void DrawReferencePages(SKCanvas reference, RasterLayerDraw draw)
    {
        var first = new Feature[1024];
        first[0] = Feature.Create(1, TestGeometries.WkbPoint(20.1, 40.1));
        first[1] = Feature.Create(2, TestGeometries.WkbPoint(20.5, 40.5));
        first[2] = Feature.Create(3, EmptyLineString);
        Feature[] last =
        [
            Feature.Create(4, TestGeometries.WkbPoint(60, 10)),
            Feature.Create(5, TestGeometries.WkbPoint(60.5, 10.5))
        ];
        foreach (var page in new[] { first, last })
        {
            RasterMapRenderingPipeline.RenderLayerToCanvas(
                reference, page, draw.StylePlan.StyleLayers, draw.Transform, draw.GeometryType, draw.Zoom);
        }
    }

    private static byte[] EmptyLineString => [1, 2, 0, 0, 0, 0, 0, 0, 0];

    private static async IAsyncEnumerable<int> PointPages(RasterPointBatch batch)
    {
        await Task.Yield();
        batch.AddPoint(20.1, 40.1);
        batch.AddGeometry(TestGeometries.WkbPoint(20.5, 40.5));
        batch.AddGeometry(EmptyLineString);
        yield return 1024;
        batch.AddGeometry(TestGeometries.WkbPoint(60, 10));
        batch.AddPoint(60.5, 10.5);
        yield return 2;
    }

    private static IFeatureReader CreateTwoPageReader(Feature firstPage, Feature secondPage)
    {
        var reader = Substitute.For<IFeatureReader, IPagedFeatureReader>();
        ((IPagedFeatureReader)reader).QueryPageAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<FeatureQuery>(1).Offset switch
            {
                null or 0 => PagedQueryResult<Feature>.Create([firstPage], hasMoreResults: true),
                1 => PagedQueryResult<Feature>.Create([secondPage]),
                _ => PagedQueryResult<Feature>.Empty()
            });
        return reader;
    }
}
