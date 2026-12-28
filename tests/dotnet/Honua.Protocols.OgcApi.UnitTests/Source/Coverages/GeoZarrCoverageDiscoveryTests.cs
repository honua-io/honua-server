// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Protocols.Ogc.Api.Coverages.Models;
using Honua.Protocols.Ogc.Api.Coverages.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Formats;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Source.Coverages;

[Protocol(TestProtocols.OgcApiCoverages)]
[Operation(Operations.Export)]
public sealed class GeoZarrCoverageDiscoveryTests
{
    private const string Root = "ogc-geozarr";

    [UnitTest]
    public async Task CreateCollection_GeoZarrStore_AdvertisesCrsRolesResolutionLevelsAndTms()
    {
        var (registration, _) = await CreateRegistrationAsync();
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-gz", Name = "gz_layer", Title = "GeoZarr Elevation" },
        };

        var collection = ZarrCoverageService.CreateCollection(resource, storageLayerId: 77, registration, "https://example.test");
        var json = JsonSerializer.Serialize(collection, OgcCoveragesJsonContext.Default.OgcCoverageCollection);
        using var doc = JsonDocument.Parse(json);

        var gz = doc.RootElement.GetProperty("geozarr");
        gz.GetProperty("proj:code").GetString().Should().Be("EPSG:3857");
        gz.GetProperty("proj:epsg").GetInt32().Should().Be(3857);
        gz.GetProperty("roles").EnumerateArray().Select(static e => e.GetString()).Should().Equal("data", "geozarr");
        gz.GetProperty("resolutionLevels").GetArrayLength().Should().Be(3);
        gz.GetProperty("tileMatrixSet").GetProperty("tileMatrices").GetArrayLength().Should().Be(3);
    }

    [UnitTest]
    public async Task GetCoverageAsync_GeoTiffWithScaleSize_SelectsCoarseOverviewLevelInsteadOfLevelZero()
    {
        var (registration, reader) = await CreateRegistrationAsync();
        reader.ResetCounts();

        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddLogging()
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.QueryString = new QueryString("?f=geotiff&scale-size=x(16),y(16)");
        context.Response.Body = new MemoryStream();

        var service = new ZarrCoverageService(
            Substitute.For<IZarrStore>(),
            new ZarrSubsetReader(),
            [reader],
            NullLogger<ZarrCoverageService>.Instance);

        var result = await service.GetCoverageAsync(context, "77", registration, "geotiff", CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        reader.KeysRead.Should().NotBeEmpty();
        reader.KeysRead.Should().OnlyContain(key => key.StartsWith(Root + "/2/c/", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task GetCoverageAsync_GeoTiffWithoutScaleSize_ReadsNativeLevelZero()
    {
        var (registration, reader) = await CreateRegistrationAsync();
        reader.ResetCounts();

        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddLogging()
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.QueryString = new QueryString("?f=geotiff");
        context.Response.Body = new MemoryStream();

        var service = new ZarrCoverageService(
            Substitute.For<IZarrStore>(),
            new ZarrSubsetReader(),
            [reader],
            NullLogger<ZarrCoverageService>.Instance);

        var result = await service.GetCoverageAsync(context, "77", registration, "geotiff", CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        reader.KeysRead.Should().NotBeEmpty();
        reader.KeysRead.Should().OnlyContain(key => key.StartsWith(Root + "/0/c/", StringComparison.Ordinal));
    }

    private static async Task<(ZarrRegistration Registration, CountingZarrRangeReader Reader)> CreateRegistrationAsync()
    {
        var spec = new GeoZarrFixtureSpec
        {
            Root = Root,
            BaseRows = 64,
            BaseCols = 64,
            ChunkSize = 32,
            Srid = 3857,
            XMin = 0,
            YMin = 0,
            XMax = 64000,
            YMax = 64000,
            LevelCount = 3,
        };
        var reader = new CountingZarrRangeReader(GeoZarrFixtureBuilder.BuildV3MultiscalePyramid(spec));
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", Root);
        var registration = new ZarrRegistration
        {
            Id = 77,
            LayerId = 77,
            Name = "GeoZarr Elevation",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = Root,
            Metadata = metadata,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        return (registration, reader);
    }
}
