// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Classic;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Protocol(TestProtocols.Wms13)]
public sealed class WmsCogProjectedReprojectionTests
{
    private const int ProjectedSrid = 32610;
    private const int TileZoom = 11;
    private const int TileX = 327;
    private const int TileY = 791;

    private static readonly TileBounds TileMercator = TileMath.GetTileBounds(TileX, TileY, TileZoom);

    private readonly ICogTileResolver _resolver = Substitute.For<ICogTileResolver>();
    private readonly ICogStore _cogStore = Substitute.For<ICogStore>();

    [UnitTest]
    [Operation(Operations.Wms)]
    public async Task TryRenderRasterMapLayerAsync_RotatedProjectedCrs_ReprojectsPixelsInsteadOfStretchingBbox()
    {
        var centerX = 0.5 * (TileMercator.XMin + TileMercator.XMax);
        var centerY = 0.5 * (TileMercator.YMin + TileMercator.YMax);
        var halfSpan = 0.25 * (TileMercator.XMax - TileMercator.XMin);
        var markerLocalX = 0.6 * halfSpan;
        var (markerMercX, markerMercY) = Rotate45ToMercator(markerLocalX, 0.0, centerX, centerY);

        ConfigureTileResolver(RenderTileWithRedMarker(markerMercX, markerMercY));
        var input = CreateRenderInput(new SkiaMapRenderer.RenderExtent(-halfSpan, -halfSpan, halfSpan, halfSpan), ProjectedSrid);
        var result = await OgcClassicRasterSupport.TryRenderRasterMapLayerAsync(
            CreateContext(CreateRotatedTransform(centerX, centerY)), input, CancellationToken.None);

        result.ErrorResult.Should().BeNull();
        result.ImageBytes.Should().NotBeNull();
        using var output = SKBitmap.Decode(result.ImageBytes);

        // True projected location hits red marker; stretched Mercator bbox location remains blue.
        var trueColor = SamplePixel(output, (markerLocalX, 0.0), input.Extent);
        trueColor.Red.Should().BeGreaterThan(200, "reprojected pixel at true projected coordinates must hit the red marker");
        trueColor.Blue.Should().BeLessThan(60);

        var mercHalf = halfSpan * Math.Sqrt(2d);
        var stretchedExtent = new SkiaMapRenderer.RenderExtent(centerX - mercHalf, centerY - mercHalf, centerX + mercHalf, centerY + mercHalf);
        var stretchedColor = SamplePixel(output, (markerMercX, markerMercY), stretchedExtent);
        stretchedColor.Blue.Should().BeGreaterThan(200, "pixel at stretched Mercator bbox position must remain blue, not displaced red");
        stretchedColor.Red.Should().BeLessThan(60);
    }

    private static OgcClassicRasterSupport.RasterMapRenderInput CreateRenderInput(
        SkiaMapRenderer.RenderExtent extent,
        int requestSrid)
    {
        var (snapshot, layerId, publicationId) = BuildBoundCogSnapshot();
        return new OgcClassicRasterSupport.RasterMapRenderInput
        {
            StorageLayerId = layerId,
            PublicationId = publicationId,
            Snapshot = snapshot,
            Extent = extent,
            RequestSrid = requestSrid,
            Width = 64,
            Height = 64,
        };
    }

    private static SKColor SamplePixel(SKBitmap bitmap, (double X, double Y) point, SkiaMapRenderer.RenderExtent extent)
    {
        var px = (int)Math.Round((((point.X - extent.MinX) / (extent.MaxX - extent.MinX)) * bitmap.Width) - 0.5);
        var py = (int)Math.Round((((extent.MaxY - point.Y) / (extent.MaxY - extent.MinY)) * bitmap.Height) - 0.5);
        return bitmap.GetPixel(px, py);
    }

    [UnitTest]
    [Operation(Operations.Wms)]
    public async Task TryRenderRasterMapLayerAsync_WebMercatorRequest_RendersWithoutCoordinateTransform()
    {
        var markerMercX = TileMercator.XMin + (0.75 * (TileMercator.XMax - TileMercator.XMin));
        var markerMercY = TileMercator.YMin + (0.25 * (TileMercator.YMax - TileMercator.YMin));
        ConfigureTileResolver(RenderTileWithRedMarker(markerMercX, markerMercY));
        var (snapshot, layerId, publicationId) = BuildBoundCogSnapshot();
        var transform = Substitute.For<ICoordinateTransformService>();

        var input = new OgcClassicRasterSupport.RasterMapRenderInput
        {
            StorageLayerId = layerId,
            PublicationId = publicationId,
            Snapshot = snapshot,
            Extent = new SkiaMapRenderer.RenderExtent(
                TileMercator.XMin, TileMercator.YMin, TileMercator.XMax, TileMercator.YMax),
            RequestSrid = 3857,
            Width = 64,
            Height = 64,
        };

        var result = await OgcClassicRasterSupport.TryRenderRasterMapLayerAsync(
            CreateContext(transform), input, CancellationToken.None);

        result.ErrorResult.Should().BeNull();
        using var output = SKBitmap.Decode(result.ImageBytes);
        output.GetPixel(48, 48).Red.Should().BeGreaterThan(200);
        output.GetPixel(16, 16).Blue.Should().BeGreaterThan(200);
        await transform.DidNotReceiveWithAnyArgs()
            .TransformPointsAsync(default!, default!, default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Wms)]
    public async Task TryRenderRasterMapLayerAsync_GeographicRequest_ResamplesAccurately()
    {
        var (minLon, minLat) = WebMercatorMath.WebMercatorToLonLat(TileMercator.XMin, TileMercator.YMin);
        var (maxLon, maxLat) = WebMercatorMath.WebMercatorToLonLat(TileMercator.XMax, TileMercator.YMax);
        var markerLon = minLon + (0.75 * (maxLon - minLon));
        var markerLat = minLat + (0.25 * (maxLat - minLat));
        var (markerMercX, markerMercY) = WebMercatorMath.LonLatToWebMercator(markerLon, markerLat);
        ConfigureTileResolver(RenderTileWithRedMarker(markerMercX, markerMercY));
        var (snapshot, layerId, publicationId) = BuildBoundCogSnapshot();

        var input = new OgcClassicRasterSupport.RasterMapRenderInput
        {
            StorageLayerId = layerId,
            PublicationId = publicationId,
            Snapshot = snapshot,
            Extent = new SkiaMapRenderer.RenderExtent(minLon, minLat, maxLon, maxLat),
            RequestSrid = 4326,
            Width = 64,
            Height = 64,
        };

        var result = await OgcClassicRasterSupport.TryRenderRasterMapLayerAsync(
            CreateContext(transform: null), input, CancellationToken.None);

        result.ErrorResult.Should().BeNull();
        using var output = SKBitmap.Decode(result.ImageBytes);
        output.GetPixel(48, 48).Red.Should().BeGreaterThan(200);
        output.GetPixel(16, 16).Blue.Should().BeGreaterThan(200);
    }

    private void ConfigureTileResolver(byte[] tilePng)
    {
        var registration = new CogRegistration
        {
            Id = 7,
            LayerId = 1,
            Name = "warped-cog",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "fixtures",
            ObjectKey = "cog/warped.tif",
            Metadata = new CogMetadata(
                700, 700, 3, "uint8", ProjectedSrid, "DEFLATE", 256, 256,
                [new CogOverviewLevel(0, 700, 700, 0, [], [])],
                new RasterExtent { XMin = TileMercator.XMin, YMin = TileMercator.YMin, XMax = TileMercator.XMax, YMax = TileMercator.YMax, Srid = ProjectedSrid },
                PhotometricInterpretation: 2),
            CreatedAt = DateTimeOffset.UnixEpoch,
        };
        _cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([registration]);
        _resolver.GetTileAsync(
                Arg.Any<CogRegistration>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<RasterFormat>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var z = callInfo.ArgAt<int>(1);
                var y = callInfo.ArgAt<int>(2);
                var x = callInfo.ArgAt<int>(3);
                var tile = z == TileZoom && x == TileX && y == TileY
                    ? tilePng
                    : RenderSubTileForMarker((z, x, y), tilePng);
                return new RasterResult { Data = tile, ContentType = "image/png", Width = 256, Height = 256 };
            });
    }

    private static byte[] RenderSubTileForMarker((int Z, int X, int Y) tile, byte[] parentTilePng)
    {
        var bounds = TileMath.GetTileBounds(tile.X, tile.Y, tile.Z);
        using var surface = SKSurface.Create(new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Blue);
        using var parent = SKImage.FromEncodedData(parentTilePng);
        var scaleX = 256.0 / (bounds.XMax - bounds.XMin);
        var scaleY = 256.0 / (bounds.YMax - bounds.YMin);
        var dest = new SKRect(
            (float)((TileMercator.XMin - bounds.XMin) * scaleX),
            (float)((bounds.YMax - TileMercator.YMax) * scaleY),
            (float)((TileMercator.XMax - bounds.XMin) * scaleX),
            (float)((bounds.YMax - TileMercator.YMin) * scaleY));
        surface.Canvas.DrawImage(parent, dest, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static byte[] RenderTileWithRedMarker(double markerMercX, double markerMercY)
    {
        using var surface = SKSurface.Create(new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Blue);
        var px = (float)((markerMercX - TileMercator.XMin) / (TileMercator.XMax - TileMercator.XMin) * 256d);
        var py = (float)((TileMercator.YMax - markerMercY) / (TileMercator.YMax - TileMercator.YMin) * 256d);
        using var paint = new SKPaint { Color = SKColors.Red, Style = SKPaintStyle.Fill };
        surface.Canvas.DrawCircle(px, py, 14f, paint);
        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static (double Mx, double My) Rotate45ToMercator(double x, double y, double centerX, double centerY)
    {
        const double invSqrt2 = 0.7071067811865475;
        return (centerX + ((x - y) * invSqrt2), centerY + ((x + y) * invSqrt2));
    }

    private static ICoordinateTransformService CreateRotatedTransform(double centerX, double centerY)
    {
        var transform = Substitute.For<ICoordinateTransformService>();
#pragma warning disable CA2012
        transform.TransformPointsAsync(
                Arg.Any<double[]>(), Arg.Any<double[]>(), ProjectedSrid, 3857, Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var xs = callInfo.ArgAt<double[]>(0);
                var ys = callInfo.ArgAt<double[]>(1);
                for (var i = 0; i < xs.Length; i++)
                {
                    (xs[i], ys[i]) = Rotate45ToMercator(xs[i], ys[i], centerX, centerY);
                }

                return ValueTask.FromResult(true);
            });
#pragma warning restore CA2012
        return transform;
    }

    private static (MetadataV2GraphSnapshot Snapshot, int LayerId, string PublicationId) BuildBoundCogSnapshot()
    {
        var dataset = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "ds-cog", Name = "imagery" },
            Type = MetadataV2ObjectType.RasterDataset,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-cog", Name = "bind-cog" },
            ObjectId = dataset.Metadata.Id,
            StorageLayerId = 1,
        };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-wms", Name = "test" },
            Protocols = [ServiceProtocols.Wms],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var layer = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-cog", Name = "imagery" },
            ServiceId = service.Metadata.Id,
            ObjectId = dataset.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
            LayerIndex = 1,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Services = [service],
                Resources = [dataset],
                StorageBindings = [binding],
                Publications = [layer],
            },
            "\"v1\"",
            DateTimeOffset.UnixEpoch);
        return (snapshot, 1, layer.Metadata.Id);
    }

    private DefaultHttpContext CreateContext(ICoordinateTransformService? transform)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_resolver);
        services.AddSingleton(_cogStore);
        if (transform is not null)
        {
            services.AddSingleton(transform);
        }

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Path = "/rest/services/test/MapServer/WMS";
        context.Response.Body = new MemoryStream();
        return context;
    }
}
