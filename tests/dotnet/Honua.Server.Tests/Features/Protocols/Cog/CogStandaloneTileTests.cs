// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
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
            new InMemoryTrackingRangeReader(source, "etag-v1"), "bucket", "rgb.tif");
        var persistedIfd = CogIfdCacheSerializer.Serialize("etag-v1", source.Length, metadata.OverviewLevels);
        var persistedMetadataWithoutOffsets = metadata with { OverviewLevels = [] };
        var registration = CreateRegistration(1, persistedMetadataWithoutOffsets, persistedIfd, "etag-v1", source.Length);

        // Fresh MemoryCache and fresh resolver simulate a full host restart.
        var reader = new InMemoryTrackingRangeReader(source, "etag-v1");
        var metadataReader = Substitute.For<ICogMetadataReader>();
        var store = Substitute.For<ICogStore>();
        using var freshCache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver([reader], metadataReader, store, freshCache, NullLogger<CogTileResolver>.Instance);

        var pngOutcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(8, 0, 0),
            OutputFormat = CogTileOutputFormat.Png
        });
        var jpgOutcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(8, 0, 0),
            OutputFormat = CogTileOutputFormat.Jpeg
        });
        var webpOutcome = await resolver.ResolveStandaloneTileAsync(new CogStandaloneTileRequest
        {
            Registration = registration,
            Tile = new TileIndex(8, 0, 0),
            OutputFormat = CogTileOutputFormat.WebP
        });

        pngOutcome.Tile.Should().NotBeNull();
        pngOutcome.Tile!.Value.ContentType.Should().Be("image/png");
        pngOutcome.Tile!.Value.Data[..4].Should().Equal(0x89, 0x50, 0x4E, 0x47);

        jpgOutcome.Tile.Should().NotBeNull();
        jpgOutcome.Tile!.Value.ContentType.Should().Be("image/jpeg");
        jpgOutcome.Tile!.Value.Data[..2].Should().Equal(0xFF, 0xD8);

        webpOutcome.Tile.Should().NotBeNull();
        webpOutcome.Tile!.Value.ContentType.Should().Be("image/webp");
        webpOutcome.Tile!.Value.Data[..4].Should().Equal((byte)'R', (byte)'I', (byte)'F', (byte)'F');

        reader.MetadataProbeCount.Should().Be(0);
        reader.HeaderReadCount.Should().Be(0);
        await metadataReader.DidNotReceiveWithAnyArgs().ReadMetadataAsync(default!, default!, default!, default);
    }

    [UnitTest]
    public async Task ResolveStandaloneTileAsync_EtagChangedInCloud_InvalidatesCacheAndRescansPersistingNewEtag()
    {
        var source = await File.ReadAllBytesAsync(Path.Join(FixtureDirectory, "deflate_pred1_uint8.tif"));
        var metadata = await new CogMetadataExtractor().ReadMetadataAsync(
            new InMemoryTrackingRangeReader(source, "etag-v1"), "bucket", "cog.tif");
        var staleIfd = CogIfdCacheSerializer.Serialize("etag-v1", source.Length, metadata.OverviewLevels);
        var registration = CreateRegistration(7, metadata, staleIfd, "etag-v1", source.Length);

        var reader = new InMemoryTrackingRangeReader(source, "etag-v2");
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
        reader.MetadataProbeCount.Should().Be(1);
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
            new InMemoryTrackingRangeReader(source, "etag-1"), "bucket", "wgs84.tif");
        var wgs84Metadata = metadata with { Srid = 4326 };
        var persisted = CogIfdCacheSerializer.Serialize("etag-1", source.Length, wgs84Metadata.OverviewLevels);
        var registration = CreateRegistration(2, wgs84Metadata, persisted, "etag-1", source.Length);

        var reader = new InMemoryTrackingRangeReader(source, "etag-1");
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
        outcome.SupportFailure.PromotionProcessId.Should().NotBeNullOrWhiteSpace();
        reader.TileReadCount.Should().Be(0);
    }

    [UnitTest]
    public async Task ResolveStandaloneTileAsync_ExceedsAdmissionBudget_RejectsBeforeTileRangeRead()
    {
        var source = await File.ReadAllBytesAsync(Path.Join(FixtureDirectory, "none_uint8.tif"));
        var metadata = await new CogMetadataExtractor().ReadMetadataAsync(
            new InMemoryTrackingRangeReader(source, "etag-1"), "bucket", "budget.tif");
        var persisted = CogIfdCacheSerializer.Serialize("etag-1", source.Length, metadata.OverviewLevels);
        var registration = CreateRegistration(3, metadata, persisted, "etag-1", source.Length);

        var tightPolicy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 64
        });
        var reader = new InMemoryTrackingRangeReader(source, "etag-1");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var resolver = new CogTileResolver(
            [reader],
            new CogMetadataExtractor(),
            Substitute.For<ICogStore>(),
            cache,
            NullLogger<CogTileResolver>.Instance,
            admissionPolicy: tightPolicy);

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
        reader.TileReadCount.Should().Be(0);
    }

    private static bool HasPersistedEtag(byte[]? payload, string expectedEtag)
        => CogIfdCacheSerializer.TryDeserialize(payload, out var parsed)
            && string.Equals(parsed?.ETag, expectedEtag, StringComparison.Ordinal);

    private static CogRegistration CreateRegistration(
        long id,
        CogMetadata metadata,
        byte[]? ifdCache,
        string etag,
        long size) => new()
    {
        Id = id,
        LayerId = 1,
        Name = "test-cog",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "bucket",
        ObjectKey = "cog.tif",
        Metadata = metadata,
        IfdCache = ifdCache,
        ObjectETag = etag,
        ObjectSizeBytes = size,
        CreatedAt = DateTimeOffset.UnixEpoch
    };

    private sealed class InMemoryTrackingRangeReader(byte[] data, string currentEtag) : ICloudRangeReader
    {
        public CloudStorageProvider Provider => CloudStorageProvider.AwsS3;

        public int MetadataProbeCount { get; private set; }

        public int HeaderReadCount { get; private set; }

        public int TileReadCount { get; private set; }

        public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
        {
            if (offset == 0)
            {
                HeaderReadCount++;
            }
            else
            {
                TileReadCount++;
            }

            var count = (int)Math.Min(length, Math.Max(0, data.Length - offset));
            return Task.FromResult(data.AsSpan((int)offset, count).ToArray());
        }

        public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, string expectedETag, CancellationToken cancellationToken = default)
        {
            if (!string.Equals(expectedETag, currentEtag, StringComparison.Ordinal))
            {
                throw new CloudFileRevisionChangedException();
            }

            return ReadRangeAsync(bucket, key, offset, length, cancellationToken);
        }

        public async Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
            => new MemoryStream(await ReadRangeAsync(bucket, key, offset, length, cancellationToken).ConfigureAwait(false));

        public Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult((long)data.Length);

        public Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
        {
            MetadataProbeCount++;
            return Task.FromResult(new CloudObjectMetadata { SizeBytes = data.Length, ETag = currentEtag });
        }
    }
}

[Collection("Database")]
[Protocol(TestProtocols.Cog)]
[Operation(Operations.GetTile)]
public sealed class CogStandaloneTileEndpointTests : IAsyncLifetime
{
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
    public async Task GetCogTile_UnsupportedTileMatrixSet_Returns501WithPromotionHint()
    {
        var response = await _client.GetAsync("/api/v1/cloud-rasters/1/tiles/WorldCRS84Quad/8/0/0.png");

        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("code").GetString().Should().Be("COG_UNSUPPORTED_TMS");
        doc.RootElement.GetProperty("promotion").GetProperty("submitUrl").GetString().Should().StartWith("/ogc/processes/");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/cloud-rasters/{id}/tiles/{tms}/{z}/{x}/{y}.{format}")]
    public async Task GetCogTile_UnsupportedFormatExtension_Returns400()
    {
        var response = await _client.GetAsync("/api/v1/cloud-rasters/1/tiles/WebMercatorQuad/8/0/0.bmp");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
