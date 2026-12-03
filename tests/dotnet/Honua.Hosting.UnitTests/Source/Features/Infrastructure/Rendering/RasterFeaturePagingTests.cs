// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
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

    [UnitTest]
    public async Task RenderBoundStyleVectorLayersAsync_FeaturesBeyondFirstPage_DrawsEveryPage()
    {
        var reader = CreateTwoPageReader(
            firstPage: Feature.Create(1, TestGeometries.WkbPoint(20, 50), ImmutableDictionary<string, object?>.Empty),
            secondPage: Feature.Create(2, TestGeometries.WkbPoint(80, 50), ImmutableDictionary<string, object?>.Empty));

        var png = await RasterMapRenderingPipeline.RenderBoundStyleVectorLayersAsync(
            reader,
            Substitute.For<ILayerStyleCatalog>(),
            [new RasterMapRenderingPipeline.BoundStyleVectorLayer(LayerId, MetadataV2GeometryType.Point, 3857, RedCircleStyle)],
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
        const string casingUnderCentre = """
            [{"id":"casing","type":"circle","paint":{"circle-radius":12,"circle-color":"#0000ff"}},
             {"id":"centre","type":"circle","paint":{"circle-radius":4,"circle-color":"#ff0000"}}]
            """;
        var reader = CreateTwoPageReader(
            firstPage: Feature.Create(1, TestGeometries.WkbPoint(50, 50), ImmutableDictionary<string, object?>.Empty),
            secondPage: Feature.Create(2, TestGeometries.WkbPoint(50, 50), ImmutableDictionary<string, object?>.Empty));

        var png = await RasterMapRenderingPipeline.RenderBoundStyleVectorLayersAsync(
            reader,
            Substitute.For<ILayerStyleCatalog>(),
            [new RasterMapRenderingPipeline.BoundStyleVectorLayer(LayerId, MetadataV2GeometryType.Point, 3857, casingUnderCentre)],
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
        bitmap.GetPixel(50, 50).Should().Be(SKColors.Red, "the last pass stays on top whichever page a feature came from");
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
