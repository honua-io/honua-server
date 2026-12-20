// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Classic;
using Honua.Protocols.Ogc.Classic.Wcs20;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class OgcClassicRasterWave4Tests
{
    [UnitTest]
    public void TryResolveRangeSubset_DuplicateBands_RejectsWithInvalidParameterValue()
    {
        var raster = CreateRaster(id: 1, bandCount: 1, pixelType: "64BF");
        var repeated = string.Join(',', Enumerable.Repeat("band1", 256));
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["RANGESUBSET"] = repeated
        });

        var ok = Wcs20Handler.TryResolveRangeSubset(query, raster, out var bands, out var error);

        ok.Should().BeFalse();
        bands.Should().BeNull();
        error.ExceptionCode.Should().Be(Wcs20Utilities.ExceptionCodes.InvalidParameterValue);
        error.Locator.Should().Be(Wcs20Utilities.Parameters.RangeSubset);
    }

    [UnitTest]
    public void TryResolveRangeSubset_OverlappingIntervals_RejectsDuplicates()
    {
        var raster = CreateRaster(id: 1, bandCount: 3, pixelType: "16BUI");
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["RANGESUBSET"] = "band1:band2,band2:band3"
        });

        var ok = Wcs20Handler.TryResolveRangeSubset(query, raster, out var bands, out var error);

        ok.Should().BeFalse();
        bands.Should().BeNull();
        error.ExceptionCode.Should().Be(Wcs20Utilities.ExceptionCodes.InvalidParameterValue);
        error.Locator.Should().Be(Wcs20Utilities.Parameters.RangeSubset);
    }

    [UnitTest]
    public void TryResolveRangeSubset_DistinctBandsAndInterval_PreservesOrder()
    {
        var raster = CreateRaster(id: 1, bandCount: 4, pixelType: "8BUI");
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["RANGESUBSET"] = "band4,band1:band2"
        });

        var ok = Wcs20Handler.TryResolveRangeSubset(query, raster, out var bands, out _);

        ok.Should().BeTrue();
        bands.Should().Equal(4, 1, 2);
    }

    [UnitTest]
    public async Task TryRenderRasterMapLayerAsync_ExceedingMaxSources_RejectsWith413BeforeExport()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        var rasters = Enumerable.Range(1, RasterAdmissionOptions.DefaultMaxSources + 1)
            .Select(id => CreateRaster(id, bandCount: 3, pixelType: "8BUI"))
            .ToArray();
        rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(rasters);

        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions());
        using var services = CreateServices(rasterStore, policy);
        var context = CreateHttpContext(services);

        var result = await OgcClassicRasterSupport.TryRenderRasterMapLayerAsync(
            context,
            CreateRenderInput(width: 64, height: 64),
            CancellationToken.None);

        result.ImageBytes.Should().BeNull();
        result.ErrorResult.Should().NotBeNull();
        await result.ErrorResult!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.GetProperty("dimension").GetString().Should().Be("maxSources");

        await rasterStore.DidNotReceiveWithAnyArgs()
            .ExportMosaicAsync(default, default!, default, default!, default, default, default);
        await rasterStore.DidNotReceiveWithAnyArgs()
            .ExportImageAsync(default, default, default!, default);
    }

    [UnitTest]
    public async Task TryRenderRasterMapLayerAsync_CumulativeBudgetAcrossLayers_RejectsCombinedOverflow()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns([CreateRaster(1, 3, "8BUI"), CreateRaster(2, 3, "8BUI"), CreateRaster(3, 3, "8BUI")]);
        rasterStore.QueryRastersAsync(2, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns([CreateRaster(4, 3, "8BUI"), CreateRaster(5, 3, "8BUI")]);
        rasterStore.ExportMosaicAsync(
                Arg.Any<int>(),
                Arg.Any<long[]>(),
                Arg.Any<RasterMergeStrategy>(),
                Arg.Any<RasterQuery>(),
                Arg.Any<RasterMosaicOrdering>(),
                Arg.Any<RasterMosaicAttributeSort?>(),
                Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = [1, 2, 3], ContentType = "image/png", Width = 64, Height = 64 });

        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions { MaxSources = 4 });
        using var services = CreateServices(rasterStore, policy);
        var context = CreateHttpContext(services);
        var budget = new OgcClassicRasterSupport.RasterMapRenderBudget { AdmissionLeaseHeld = true };

        var first = await OgcClassicRasterSupport.TryRenderRasterMapLayerAsync(
            context,
            CreateRenderInput(width: 64, height: 64, storageLayerId: 1, budget: budget),
            CancellationToken.None);
        first.ErrorResult.Should().BeNull();
        budget.CumulativeSources.Should().Be(3);

        var second = await OgcClassicRasterSupport.TryRenderRasterMapLayerAsync(
            context,
            CreateRenderInput(width: 64, height: 64, storageLayerId: 2, budget: budget),
            CancellationToken.None);
        second.ErrorResult.Should().NotBeNull();
        await second.ErrorResult!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);

        await rasterStore.Received(1).ExportMosaicAsync(
            1,
            Arg.Any<long[]>(),
            Arg.Any<RasterMergeStrategy>(),
            Arg.Any<RasterQuery>(),
            Arg.Any<RasterMosaicOrdering>(),
            Arg.Any<RasterMosaicAttributeSort?>(),
            Arg.Any<CancellationToken>());
        await rasterStore.DidNotReceive().ExportMosaicAsync(
            2,
            Arg.Any<long[]>(),
            Arg.Any<RasterMergeStrategy>(),
            Arg.Any<RasterQuery>(),
            Arg.Any<RasterMosaicOrdering>(),
            Arg.Any<RasterMosaicAttributeSort?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task TryRenderRasterMapLayerAsync_Float64MosaicExceedingMaxDbReadBytes_RejectsBeforeExport()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        var rasters = Enumerable.Range(1, 4)
            .Select(id => CreateRaster(id, bandCount: 4, pixelType: "64BF"))
            .ToArray();
        rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(rasters);

        // 512 * 512 * 4 bands * 8 bytes = 8 MiB decoded; 4 sources = 32 MiB db read > 16 MiB cap.
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxDbReadBytes = 16L * 1024L * 1024L
        });
        using var services = CreateServices(rasterStore, policy);
        var context = CreateHttpContext(services);

        var result = await OgcClassicRasterSupport.TryRenderRasterMapLayerAsync(
            context,
            CreateRenderInput(width: 512, height: 512),
            CancellationToken.None);

        result.ErrorResult.Should().NotBeNull();
        await result.ErrorResult!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.GetProperty("dimension").GetString().Should().Be("maxDbReadBytes");

        await rasterStore.DidNotReceiveWithAnyArgs()
            .ExportMosaicAsync(default, default!, default, default!, default, default, default);
    }

    [UnitTest]
    public void NeededCogZoom_NonFiniteResolution_ReturnsClampedZoomWithoutMinValueWrap()
    {
        OgcClassicRasterSupport.NeededCogZoom(double.NaN, 256).Should().Be(0);
        OgcClassicRasterSupport.NeededCogZoom(0.0, 256).Should().Be(TileMath.MaxSupportedZoomLevel);
        OgcClassicRasterSupport.NeededCogZoom(-1.0, 256).Should().Be(0);
    }

    [UnitTest]
    public void CoverMercatorExtent_HugeExtentBeyondIntMax_CoversUpToMaxTilesPlusOne()
    {
        var extent = new OgcClassicRasterSupport.CogMercatorExtent
        {
            XMin = 0,
            YMin = 0,
            XMax = 1e15,
            YMax = 1e15,
        };

        var tiles = OgcClassicRasterSupport.CoverMercatorExtent(extent, zoom: 18, maxTiles: 64);

        tiles.Should().HaveCount(65);
    }

    private static ServiceProvider CreateServices(IRasterStore rasterStore, InMemoryRasterAdmissionPolicy policy)
        => new ServiceCollection()
            .AddLogging()
            .AddSingleton(rasterStore)
            .AddSingleton<IRasterAdmissionPolicy>(policy)
            .BuildServiceProvider();

    private static DefaultHttpContext CreateHttpContext(ServiceProvider services)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services
        };
        context.Request.Path = "/rest/services/test/MapServer/WMS";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static OgcClassicRasterSupport.RasterMapRenderInput CreateRenderInput(
        int width,
        int height,
        int storageLayerId = 1,
        OgcClassicRasterSupport.RasterMapRenderBudget? budget = null)
        => new()
        {
            StorageLayerId = storageLayerId,
            Extent = new SkiaMapRenderer.RenderExtent(-10, -10, 10, 10),
            RequestSrid = 4326,
            Width = width,
            Height = height,
            Budget = budget
        };

    private static RasterInfo CreateRaster(long id, int bandCount, string pixelType) => new()
    {
        Id = id,
        LayerId = 1,
        Name = $"raster-{id}",
        Width = 512,
        Height = 512,
        BandCount = bandCount,
        PixelType = pixelType,
        Srid = 4326,
        GeoTransform = [0, 1, 0, 0, 0, -1],
        Extent = new RasterExtent { XMin = -10, YMin = -10, XMax = 10, YMax = 10, Srid = 4326 },
        CreatedAt = DateTime.UtcNow
    };
}
