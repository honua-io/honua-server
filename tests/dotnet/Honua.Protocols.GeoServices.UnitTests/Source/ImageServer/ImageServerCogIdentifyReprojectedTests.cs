// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Rasters.Warp;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerCogIdentifyReprojectedTests
{
    private static readonly RasterExtent UtmExtent = new()
    {
        XMin = 500_000,
        YMin = 4_100_000,
        XMax = 510_000,
        YMax = 4_110_000,
        Srid = 32633,
    };

    private static readonly RasterExtent WebMercatorFootprint = new()
    {
        XMin = 1_669_792.0,
        YMin = 4_445_000.0,
        XMax = 1_679_792.0,
        YMax = 4_455_000.0,
        Srid = 3857,
    };

    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task IdentifyAsync_ReprojectedCog_ReadsPixelThroughWarpedReader()
    {
        var (handler, context) = CreateHarness(pixelValue: 42, maskValue: 1);
        var point = $"{WebMercatorFootprint.XMin + 5_000},{WebMercatorFootprint.YMin + 5_000}";

        var result = await handler.IdentifyAsync(context, 1, CreateRequest(point));
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        json.RootElement.GetProperty("value").GetString().Should().Be("42");
        json.RootElement.GetProperty("objectId").GetInt64().Should().Be(9);
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task IdentifyAsync_ReprojectedCogWithMaskedPixel_ReportsNoData()
    {
        var (handler, context) = CreateHarness(pixelValue: 42, maskValue: 0);
        var point = $"{WebMercatorFootprint.XMin + 5_000},{WebMercatorFootprint.YMin + 5_000}";

        var result = await handler.IdentifyAsync(context, 1, CreateRequest(point));
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        json.RootElement.GetProperty("value").GetString().Should().Be("NoData");
    }

    private static (ImageServerIdentifyHandler Handler, DefaultHttpContext Context) CreateHarness(double pixelValue, byte maskValue)
    {
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.QueryRastersAsync(default, default, default).ReturnsForAnyArgs(Array.Empty<RasterInfo>());

        var metadata = new CogMetadata(
            Width: 256,
            Height: 256,
            BandCount: 1,
            PixelType: "uint8",
            Srid: 32633,
            Compression: "DEFLATE",
            TileWidth: 256,
            TileHeight: 256,
            OverviewLevels: [new(0, 256, 256, 0, [], [])],
            Extent: UtmExtent,
            BitsPerSample: 8);
        var registration = new CogRegistration
        {
            Id = 9,
            LayerId = 1,
            Name = "utm cog",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "fixtures",
            ObjectKey = "cog/utm-32633.tif",
            Metadata = metadata,
            CreatedAt = DateTimeOffset.UnixEpoch,
        };

        var cogStore = Substitute.For<ICogStore>();
        cogStore.ListByLayerAsync(1, Arg.Any<CancellationToken>()).Returns([registration]);

        var tileResolver = Substitute.For<ICogTileResolver>();
        var values = new double[256 * 256];
        var mask = new byte[256 * 256];
        Array.Fill(values, pixelValue);
        Array.Fill(mask, maskValue);
        var block = new RasterBlock
        {
            Width = 256,
            Height = 256,
            Bands = [values],
            Mask = mask,
            SourceSampleType = RasterSampleType.Unsigned8,
            BandNames = ["Band_1"],
        };

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns(ImmutableArray<string>.Empty);
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/identify", services =>
        {
            services.AddSingleton(masks);
            services.AddSingleton(cogStore);
            services.AddSingleton(tileResolver);
            services.AddSingleton<ICogFootprintTransformer>(new FixedFootprintTransformer(WebMercatorFootprint));
            services.AddSingleton<ICogWarpedReader>(new FixedWarpedReader(block));
        });

        var handler = new ImageServerIdentifyHandler(
            ImageServerTestFixtures.BuildGraphWithLayer(1),
            rasterStore,
            Substitute.For<IZarrPointSliceReader>(),
            NullLogger<ImageServerIdentifyHandler>.Instance);
        return (handler, context);
    }

    private sealed class FixedFootprintTransformer(RasterExtent footprint) : ICogFootprintTransformer
    {
        public ValueTask<RasterExtent?> TransformFootprintAsync(RasterExtent sourceExtent, int targetSrid, CancellationToken cancellationToken)
            => ValueTask.FromResult<RasterExtent?>(footprint);
    }

    private sealed class FixedWarpedReader(RasterBlock block) : ICogWarpedReader
    {
        public ValueTask<WarpedTileReadResult> ReadTileAsync(WarpedTileReadRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(new WarpedTileReadResult { Block = block });
    }

    private static IdentifyRequest CreateRequest(string geometry) => new()
    {
        Geometry = geometry,
        GeometryType = "esriGeometryPoint",
        Sr = "3857",
        F = "json",
    };
}
