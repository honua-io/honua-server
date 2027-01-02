// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Geoprocessing;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.Cog)]
[Operation(Operations.GetTile)]
public sealed class CogStandaloneTileTests
{
    private static readonly string FixtureDirectory = Path.Join(AppContext.BaseDirectory, "CogFixtures");

    [UnitTest]
    public async Task ResolveStandaloneTileAsync_WarmPersistedIfdCacheAfterRestart_ServesPngJpegWebpWithZeroHeaderScans()
    {
        var source = await File.ReadAllBytesAsync(Path.Join(FixtureDirectory, "lzw_pred2_rgb_uint8.tif"));
        var metadata = await new CogMetadataExtractor().ReadMetadataAsync(
            CreateTrackingReader(source, "etag-v1").Reader, "bucket", "rgb.tif");
        var persistedIfd = CogIfdCacheSerializer.Serialize("etag-v1", source.Length, metadata.OverviewLevels);
        var registration = CreateRegistration(1, metadata with { OverviewLevels = [] }, new PersistedCogSpec(persistedIfd, "etag-v1", source.Length));

        var (reader, counters) = CreateTrackingReader(source, "etag-v1");
        var metadataReader = Substitute.For<ICogMetadataReader>();
        using var freshCache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([reader], metadataReader, Substitute.For<ICogStore>(), freshCache, NullLogger<CogTileResolver>.Instance);

        await AssertEncodedTileAsync(resolver, registration, new TileExpectation(CogTileOutputFormat.Png, "image/png", [0x89, 0x50, 0x4E, 0x47]));
        await AssertEncodedTileAsync(resolver, registration, new TileExpectation(CogTileOutputFormat.Jpeg, "image/jpeg", [0xFF, 0xD8]));
        await AssertEncodedTileAsync(resolver, registration, new TileExpectation(CogTileOutputFormat.WebP, "image/webp", [(byte)'R', (byte)'I', (byte)'F', (byte)'F']));

        counters.MetadataProbeCount.Should().Be(0);
        counters.HeaderReadCount.Should().Be(0);
        await metadataReader.DidNotReceiveWithAnyArgs().ReadMetadataAsync(default!, default!, default!, default);
    }

    private static async Task AssertEncodedTileAsync(
        CogTileResolver resolver,
        CogRegistration registration,
        TileExpectation expected)
    {
        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(8, 0, 0),
            OutputFormat = expected.Format
        });

        outcome.Tile.Should().NotBeNull();
        outcome.Tile!.Value.ContentType.Should().Be(expected.MimeType);
        outcome.Tile!.Value.Data[..expected.Magic.Length].Should().Equal(expected.Magic);
    }

    [UnitTest]
    public async Task ResolveStandaloneTileAsync_EtagChangedInCloud_InvalidatesCacheAndRescansPersistingNewEtag()
    {
        var source = await File.ReadAllBytesAsync(Path.Join(FixtureDirectory, "deflate_pred1_uint8.tif"));
        var metadata = await new CogMetadataExtractor().ReadMetadataAsync(
            CreateTrackingReader(source, "etag-v1").Reader, "bucket", "cog.tif");
        var staleIfd = CogIfdCacheSerializer.Serialize("etag-v1", source.Length, metadata.OverviewLevels);
        var registration = CreateRegistration(7, metadata, new PersistedCogSpec(staleIfd, "etag-v1", source.Length));

        var (reader, counters) = CreateTrackingReader(source, "etag-v2");
        var store = Substitute.For<ICogStore>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([reader], new CogMetadataExtractor(), store, cache, NullLogger<CogTileResolver>.Instance);

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(8, 0, 0),
            OutputFormat = CogTileOutputFormat.Png
        });

        outcome.Tile.Should().NotBeNull();
        outcome.ObjectETag.Should().Be("etag-v2");
        counters.MetadataProbeCount.Should().Be(1);
        await store.Received(1).UpdateMetadataAsync(
            7,
            Arg.Any<CogMetadata>(),
            Arg.Is<byte[]?>(payload => HasPersistedEtag(payload, "etag-v2")),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ResolveStandaloneTileAsync_Non3857Cog_ReturnsSupportFailureWithoutTileRangeReads()
    {
        var source = await File.ReadAllBytesAsync(Path.Join(FixtureDirectory, "none_uint8.tif"));
        var metadata = await new CogMetadataExtractor().ReadMetadataAsync(
            CreateTrackingReader(source, "etag-1").Reader, "bucket", "wgs84.tif");
        var wgs84Metadata = metadata with { Srid = 4326 };
        var persisted = CogIfdCacheSerializer.Serialize("etag-1", source.Length, wgs84Metadata.OverviewLevels);
        var registration = CreateRegistration(2, wgs84Metadata, new PersistedCogSpec(persisted, "etag-1", source.Length));

        var (reader, counters) = CreateTrackingReader(source, "etag-1");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([reader], new CogMetadataExtractor(), Substitute.For<ICogStore>(), cache, NullLogger<CogTileResolver>.Instance);

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(8, 0, 0),
            OutputFormat = CogTileOutputFormat.Png
        });

        outcome.Tile.Should().BeNull();
        outcome.SupportFailure.Should().NotBeNull();
        outcome.SupportFailure!.Disposition.Should().Be(CogSupportDisposition.UnsupportedCrs);
        outcome.SupportFailure.PromotionProcessId.Should().Be("raster.resample");
        counters.TileReadCount.Should().Be(0);
    }

    [UnitTest]
    public async Task ResolveStandaloneTileAsync_StalePersistedUnsupportedCogReplacedInCloud_RescansAndServesTile()
    {
        var source = await File.ReadAllBytesAsync(Path.Join(FixtureDirectory, "none_uint8.tif"));
        var supported = await new CogMetadataExtractor().ReadMetadataAsync(
            CreateTrackingReader(source, "etag-v2").Reader, "bucket", "replaced.tif");
        var staleUnsupported = supported with { Srid = 4326 };
        var staleIfd = CogIfdCacheSerializer.Serialize("etag-v1", source.Length, staleUnsupported.OverviewLevels);
        var registration = CreateRegistration(9, staleUnsupported, new PersistedCogSpec(staleIfd, "etag-v1", source.Length));

        var (reader, counters) = CreateTrackingReader(source, "etag-v2");
        var store = Substitute.For<ICogStore>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([reader], new CogMetadataExtractor(), store, cache, NullLogger<CogTileResolver>.Instance);

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(8, 0, 0),
            OutputFormat = CogTileOutputFormat.Png
        });

        outcome.SupportFailure.Should().BeNull();
        outcome.Tile.Should().NotBeNull();
        outcome.ObjectETag.Should().Be("etag-v2");
        counters.MetadataProbeCount.Should().BeGreaterThanOrEqualTo(1);
    }

    [UnitTest]
    public async Task ResolveStandaloneTileAsync_ExceedsAdmissionBudget_RejectsBeforeTileRangeRead()
    {
        var source = await File.ReadAllBytesAsync(Path.Join(FixtureDirectory, "none_uint8.tif"));
        var metadata = await new CogMetadataExtractor().ReadMetadataAsync(
            CreateTrackingReader(source, "etag-1").Reader, "bucket", "budget.tif");
        var persisted = CogIfdCacheSerializer.Serialize("etag-1", source.Length, metadata.OverviewLevels);
        var registration = CreateRegistration(3, metadata, new PersistedCogSpec(persisted, "etag-1", source.Length));

        var tightPolicy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 64
        });
        var (reader, counters) = CreateTrackingReader(source, "etag-1");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(new CogTileResolverDependencies
        {
            RangeReaders = [reader],
            MetadataReader = new CogMetadataExtractor(),
            CogStore = Substitute.For<ICogStore>(),
            Cache = cache,
            Logger = NullLogger<CogTileResolver>.Instance,
            AdmissionPolicy = tightPolicy
        });

        var outcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(8, 0, 0),
            OutputFormat = CogTileOutputFormat.Png
        });

        outcome.Tile.Should().BeNull();
        outcome.AdmissionDenial.Should().NotBeNull();
        outcome.AdmissionDenial!.StatusCode.Should().Be(413);
        outcome.AdmissionDenial.Breach!.Dimension.Should().Be("maxOutputCells");
        counters.TileReadCount.Should().Be(0);
    }

    [UnitTest]
    public async Task HandleTileAsync_WhenResolverReportsReadFailed_Returns503ServiceUnavailable()
    {
        var unreadableReader = Substitute.For<ICloudRangeReader>();
        unreadableReader.Provider.Returns(CloudStorageProvider.AwsS3);
        unreadableReader.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CloudObjectMetadata { SizeBytes = 0, ETag = string.Empty }));
        var registration = CreateRegistration(
            11,
            new CogMetadata(
                256,
                256,
                3,
                "uint8",
                3857,
                "NONE",
                256,
                256,
                [],
                new RasterExtent { XMin = -20037508.342789244, YMin = -20037508.342789244, XMax = 20037508.342789244, YMax = 20037508.342789244, Srid = 3857 }),
            new PersistedCogSpec(null, string.Empty, 0));
        var store = Substitute.For<ICogStore>();
        store.GetAsync(11, Arg.Any<CancellationToken>()).Returns(registration);
        var (graph, authorizer) = CreatePublicAuthorizedGraph();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = CreateEndpointService(store, new CogTileResolver([unreadableReader], new CogMetadataExtractor(), store, cache, NullLogger<CogTileResolver>.Instance), (graph, authorizer));
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Request.Path = "/api/v1/cloud-rasters/11/tiles/WebMercatorQuad/8/0/0.png";
        context.Response.Body = new MemoryStream();

        var result = await service.HandleTileAsync(
            new CogTileRouteInput { Context = context, Id = 11, TileMatrixSetId = "WebMercatorQuad", Z = 8, X = 0, Y = 0, Format = "png" },
            CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    private static CogTileEndpointService CreateEndpointService(
        ICogStore store,
        CogTileResolver resolver,
        (IMetadataV2GraphProvider Graph, ILayerAccessAuthorizer Authorizer) access)
    {
        return new CogTileEndpointService(new CogTileEndpointDependencies
        {
            Store = store,
            Resolver = resolver,
            GraphProvider = access.Graph,
            LayerAccessAuthorizer = access.Authorizer,
            ProblemWriter = new CogUnsupportedProblemWriter(
                new NativeGeoprocessingWorkers(new RuntimeProfileAvailability(Substitute.For<IExecutionJobDefinitionRegistry>()))),
            TileMatrixSets = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions())),
        });
    }

    private static (IMetadataV2GraphProvider Graph, ILayerAccessAuthorizer Authorizer) CreatePublicAuthorizedGraph()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-cog-11", "cog-raster", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("bind-cog-11", "res-cog-11", "rasters:1", storageLayerId: 1)
            .AddService("svc-cog-11", "cog-service", protocols: [ServiceProtocols.Wms])
            .AddPublication("pub-cog-11", "svc-cog-11", "res-cog-11", layerIndex: 1, storageBindingId: "bind-cog-11", publicationType: MetadataV2LayerType.WmsLayer)
            .BuildProvider();

        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer.AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(), Arg.Any<MetadataV2Layer>(), Arg.Any<MetadataV2Object>(),
                Arg.Any<MetadataV2Service?>(), Arg.Any<AuthorizationOperation>(), Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());

        return (graph, authorizer);
    }

    private static bool HasPersistedEtag(byte[]? payload, string expectedEtag)
        => string.Equals(CogIfdCacheSerializer.DeserializeOrNull(payload)?.ETag, expectedEtag, StringComparison.Ordinal);

    private static CogRegistration CreateRegistration(long id, CogMetadata metadata, PersistedCogSpec spec)
    {
        return new CogRegistration
        {
            Id = id,
            LayerId = 1,
            Name = "test-cog",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            ObjectKey = "cog.tif",
            Metadata = metadata,
            IfdCache = spec.IfdCache,
            ObjectETag = spec.ETag,
            ObjectSizeBytes = spec.Size,
            CreatedAt = DateTimeOffset.UnixEpoch
        };
    }

    private static (ICloudRangeReader Reader, ReaderCounters Counters) CreateTrackingReader(byte[] data, string currentEtag)
    {
        var counters = new ReaderCounters();
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        reader.GetObjectSizeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult((long)data.Length));
        reader.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                counters.MetadataProbeCount++;
                return Task.FromResult(new CloudObjectMetadata { SizeBytes = data.Length, ETag = currentEtag });
            });
        reader.ReadRangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(ReadTrackedSlice(data, counters, (call.ArgAt<long>(2), call.ArgAt<int>(3)))));
        reader.ReadRangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (!string.Equals(call.ArgAt<string>(4), currentEtag, StringComparison.Ordinal))
                {
                    throw new CloudFileRevisionChangedException();
                }

                return Task.FromResult(ReadTrackedSlice(data, counters, (call.ArgAt<long>(2), call.ArgAt<int>(3))));
            });
        reader.ReadRangeStreamAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<Stream>(new MemoryStream(ReadTrackedSlice(data, counters, (call.ArgAt<long>(2), call.ArgAt<int>(3))))));
        return (reader, counters);
    }

    private static byte[] ReadTrackedSlice(byte[] data, ReaderCounters counters, (long Offset, int Length) range)
    {
        if (range.Offset == 0)
        {
            counters.HeaderReadCount++;
        }
        else
        {
            counters.TileReadCount++;
        }

        var count = (int)Math.Min(range.Length, Math.Max(0, data.Length - range.Offset));
        return data.AsSpan((int)range.Offset, count).ToArray();
    }

    private readonly record struct TileExpectation(CogTileOutputFormat Format, string MimeType, byte[] Magic);

    private readonly record struct PersistedCogSpec(byte[]? IfdCache, string ETag, long Size);

    private sealed class ReaderCounters
    {
        public int MetadataProbeCount { get; set; }

        public int HeaderReadCount { get; set; }

        public int TileReadCount { get; set; }
    }
}

[Collection("Database")]
[Protocol(TestProtocols.Cog)]
[Operation(Operations.GetTile)]
public sealed class CogStandaloneTileEndpointTests : IAsyncLifetime
{
    private const int SharedStorageLayerId = 2;
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public CogStandaloneTileEndpointTests()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("cog-public-resource", "cog-public-resource", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("cog-public-binding", "cog-public-resource", "rasters:1", storageLayerId: 1)
            .AddService("cog-public-service", "cog-public-service", protocols: [ServiceProtocols.ImageServer])
            .AddPublication("cog-public-pub", "cog-public-service", "cog-public-resource",
                layerIndex: 1, storageBindingId: "cog-public-binding", publicationType: MetadataV2LayerType.EsriImageLayer)
            .AddResource("cog-shared-resource", "cog-shared-resource", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("cog-shared-binding", "cog-shared-resource", "rasters:2", storageLayerId: SharedStorageLayerId)
            .AddService("cog-other-service", "cog-other-service", protocols: [ServiceProtocols.ImageServer])
            .AddPublication("cog-shared-pub-a", "cog-public-service", "cog-shared-resource",
                layerIndex: 2, storageBindingId: "cog-shared-binding", publicationType: MetadataV2LayerType.EsriImageLayer)
            .AddPublication("cog-shared-pub-b", "cog-other-service", "cog-shared-resource",
                layerIndex: 0, storageBindingId: "cog-shared-binding", publicationType: MetadataV2LayerType.EsriImageLayer)
            .BuildProvider();

        _fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IMetadataV2GraphProvider>();
            services.RemoveAll<IMetadataV2GraphStore>();
            services.AddSingleton<IMetadataV2GraphProvider>(graph);
            services.AddSingleton<IMetadataV2GraphStore>(graph);
        });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/cloud-rasters/{id}/tiles/{tms}/{z}/{x}/{y}.{format}")]
    public async Task GetCogTile_NonexistentRegistration_Returns404()
    {
        var response = await _client.GetAsync("/api/v1/cloud-rasters/99999/tiles/WebMercatorQuad/8/0/0.png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/cloud-rasters/{id}/tiles/{tms}/{z}/{x}/{y}.{format}")]
    public async Task GetCogTile_UnregisteredTileMatrixSetOnManagedOnlyInstall_Returns501WithoutGdalPromotion()
    {
        var response = await _client.GetAsync("/api/v1/cloud-rasters/1/tiles/EuropeanETRS89_LAEAQuad/8/0/0.png");

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("code").GetString().Should().Be("COG_UNSUPPORTED_TMS");
        doc.RootElement.TryGetProperty("promotion", out _).Should().BeFalse(
            "the GDAL promotion needs a native worker, which a managed-only install does not register");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/cloud-rasters/{id}/tiles/{tms}/{z}/{x}/{y}.{format}")]
    public async Task GetCogTile_UnsupportedFormatExtension_Returns400()
    {
        var response = await _client.GetAsync("/api/v1/cloud-rasters/1/tiles/WebMercatorQuad/8/0/0.bmp");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/cloud-rasters/{id}/tiles/{tms}/{z}/{x}/{y}.{format}")]
    public async Task GetCogTile_StorageLayerPublishedByTwoServices_Returns404()
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var registration = await scope.ServiceProvider.GetRequiredService<ICogStore>().RegisterAsync(new CogRegistrationRequest
        {
            LayerId = SharedStorageLayerId,
            Name = "shared-cog",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            ObjectKey = "shared.tif",
        });

        var response = await _client.GetAsync($"/api/v1/cloud-rasters/{registration.Id}/tiles/WebMercatorQuad/8/0/0.png");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
