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
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

[Trait("Component", "MapServer")]
public class RasterFeaturePagingTests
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
    [InlineData("[]")]
    [InlineData(RedCircleStyle)]
    public async Task DrawAllLayerFeaturesAsync_StreamedPoints_MatchesFeaturePagePixels(string style)
    {
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore, IRasterPointBatchReader>();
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
        var draw = new RasterLayerDraw
        {
            Reader = reader,
            LayerId = LayerId,
            Publication = null,
            Canvas = canvas,
            GeometryType = MetadataV2GeometryType.Point,
            StylePlan = RasterMapRenderingPipeline.BuildRasterStylePlanFromJson(style),
            Query = new FeatureQuery { Limit = 1024, OrderBy = [OrderByClause.Asc("id")], ExcludeAttributes = true },
            Extent = new SkiaMapRenderer.RenderExtent(0, 0, 100, 100),
            ImageWidth = 100,
            ImageHeight = 100,
            Zoom = RenderZoom.At(10),
            Transform = static (x, y) => new SKPoint((float)x, 100 - (float)y)
        };

        DrawReferencePages(reference, draw);

        var count = await RasterMapRenderingPipeline.DrawAllLayerFeaturesAsync(draw, CancellationToken.None);

        count.Should().Be(1026);
        actual.Pixels.Should().Equal(expected.Pixels);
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
