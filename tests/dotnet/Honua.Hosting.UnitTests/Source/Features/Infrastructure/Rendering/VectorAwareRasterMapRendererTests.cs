// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public sealed class VectorAwareRasterMapRendererTests
{
    [UnitTest]
    public async Task RenderCollectionMapAsync_OpaqueBackground_CompositesRasterTransparency()
    {
        var source = CreateTransparentPng();
        var inner = new StubRasterMapRenderer(source);
        await using var services = new ServiceCollection().BuildServiceProvider();
        var renderer = new VectorAwareRasterMapRenderer(
            inner,
            services,
            NullLogger<VectorAwareRasterMapRenderer>.Instance);

        var result = await renderer.RenderCollectionMapAsync(
            1,
            new MapRenderRequest
            {
                BoundingBox = [0d, 0d, 1d, 1d],
                Width = 1,
                Height = 1,
                Format = RasterFormat.PNG,
                Transparent = false,
                BackgroundColor = "0xFF0000"
            });

        using var bitmap = SKBitmap.Decode(result.Data);
        bitmap.Should().NotBeNull();
        bitmap.GetPixel(0, 0).Should().Be(new SKColor(255, 0, 0, 255),
            "accepted OGC map background options must apply to raster-backed PNG output (#4164)");
    }

    [UnitTest]
    public async Task RenderDatasetMapAsync_RasterAndVectorLayers_DrawsVectorFeaturesOverTheRaster()
    {
        const int imageryLayerId = 9;
        const int parcelsLayerId = 17;
        var inner = new StubRasterMapRenderer(CreateSolidPng(100, 100, SKColors.Blue), size: 100);
        var reader = Substitute.For<IFeatureReader, IPagedFeatureReader>();
        ((IPagedFeatureReader)reader).QueryPageAsync(parcelsLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(PagedQueryResult<Feature>.Create(
                [Feature.Create(1, TestGeometries.WkbPoint(20, 50), ImmutableDictionary<string, object?>.Empty)]));
        await using var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(ParcelsGraph(parcelsLayerId)))
            .AddSingleton(reader)
            .AddSingleton(Substitute.For<ILayerStyleCatalog>())
            .BuildServiceProvider();
        var renderer = new VectorAwareRasterMapRenderer(inner, services, NullLogger<VectorAwareRasterMapRenderer>.Instance);

        var result = await renderer.RenderDatasetMapAsync(
            [imageryLayerId, parcelsLayerId],
            new MapRenderRequest
            {
                BoundingBox = [0d, 0d, 100d, 100d],
                Crs = 3857,
                Width = 100,
                Height = 100,
                Format = RasterFormat.PNG,
                Transparent = false,
                AppliedStyleJsonByLayerId = new Dictionary<int, string>
                {
                    [parcelsLayerId] = """[{"id":"p","type":"circle","paint":{"circle-radius":4,"circle-color":"#ff0000"}}]"""
                }
            });

        using var bitmap = SKBitmap.Decode(result.Data);
        bitmap.GetPixel(20, 50).Should().Be(SKColors.Red, "the parcels draw over the imagery");
        bitmap.GetPixel(80, 80).Should().Be(SKColors.Blue, "the imagery stays beneath");
    }

    private static MetadataV2Graph ParcelsGraph(int storageLayerId)
        => new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-parcels",
                "Parcels",
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.WebMercator,
                    GeometryType = MetadataV2GeometryType.Point,
                })
            .AddStorageBinding("binding-parcels", "res-parcels", "parcels", storageLayerId: storageLayerId)
            .Build();

    private static byte[] CreateTransparentPng() => CreateSolidPng(1, 1, SKColors.Transparent);

    private static byte[] CreateSolidPng(int width, int height, SKColor color)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(color);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class StubRasterMapRenderer(byte[] data, int size = 1) : IRasterMapRenderer
    {
        private readonly RasterResult _result = new()
        {
            Data = data,
            ContentType = "image/png",
            Width = size,
            Height = size
        };

        public Task<RasterResult> RenderCollectionMapAsync(
            int layerId,
            MapRenderRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_result);

        public Task<RasterResult> RenderDatasetMapAsync(
            int[] layerIds,
            MapRenderRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_result);

        public Task<RasterResult> RenderStyledMapAsync(
            int layerId,
            string styleId,
            MapRenderRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_result);
    }
}
