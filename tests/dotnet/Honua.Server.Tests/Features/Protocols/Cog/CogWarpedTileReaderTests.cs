// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.Cog)]
public sealed partial class CogWarpedTileReaderTests
{
    [UnitTest]
    public async Task BuildGridAsync_IdentityAnd4326To3857_ShortCircuitsAndCaches()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var transformer = new CogControlGridTransformer(transformService: null, cache);
        var request = new CogControlGridRequest
        {
            TileMatrixSetId = "WebMercatorQuad",
            TileMatrix = 1,
            TileRow = 0,
            TileCol = 0,
            OutputSize = 256,
            Bounds = TileMath.GetTileBounds(0, 0, 1),
            OutputPixelSizeX = 78_271.5,
            OutputPixelSizeY = 78_271.5,
            OutputSrid = 3857,
            SourceSrid = 4326,
            SourceExtent = new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90 },
            SourcePixelSizeX = 0.703125,
            SourcePixelSizeY = 0.703125,
        };

        var first = await transformer.BuildGridAsync(request, CancellationToken.None);
        var second = await transformer.BuildGridAsync(request, CancellationToken.None);

        first.Grid.Should().NotBeNull();
        second.Should().BeSameAs(first);
        var center = first.Grid!.Sample(0.5 * (request.Bounds.XMin + request.Bounds.XMax), 0.5 * (request.Bounds.YMin + request.Bounds.YMax));
        center.X.Should().BeInRange(-180.0, 180.0);
        center.Y.Should().BeInRange(-85.1, 85.1);
    }

    [UnitTest]
    public async Task ReadTileAsync_GeographicCogOnWebMercatorTile_ReturnsWarpedBlockAndEncodesPng()
    {
        var tile = Enumerable.Repeat((byte)180, 256 * 256).ToArray();
        var registration = NewGeographicRegistration(tile);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var reader = new CogWarpedTileReader(
            [new InMemoryRangeReader(tile)],
            registry,
            new CogControlGridTransformer(transformService: null, cache),
            Options.Create(new RasterDynamicTilingOptions()));
        var request = new RasterWindowRequest
        {
            Target = new RasterWindowTileTarget { TileMatrixSetId = "WebMercatorQuad", TileMatrix = 0, TileRow = 0, TileCol = 0 },
            TileSize = 256,
            Resampling = RasterResampling.Nearest,
        };

        var block = await ReadBlockAsync(reader, registration, request);

        block.Should().NotBeNull();
        block!.Width.Should().Be(256);
        block.Height.Should().Be(256);
        block.Bands.Should().ContainSingle();
        block.Mask.Should().Contain(255);
        block.Bands[0][0].Should().Be(180);
        var png = EncodePng(block, registration.Metadata!);
        png.AsSpan(0, 4).ToArray().Should().Equal(0x89, 0x50, 0x4E, 0x47);
    }

    [UnitTest]
    public async Task ReadTileAsync_TileOutsideSourceExtent_ReturnsEmptyMask()
    {
        var tile = Enumerable.Repeat((byte)90, 256 * 256).ToArray();
        var baseReg = NewGeographicRegistration(tile);
        var registration = baseReg with
        {
            Metadata = baseReg.Metadata! with { Extent = new RasterExtent { XMin = 10, YMin = 10, XMax = 20, YMax = 20 } },
        };
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var reader = new CogWarpedTileReader(
            [new InMemoryRangeReader(tile)],
            registry,
            new CogControlGridTransformer(transformService: null, cache),
            Options.Create(new RasterDynamicTilingOptions()));
        var request = new RasterWindowRequest
        {
            Target = new RasterWindowTileTarget { TileMatrixSetId = "WebMercatorQuad", TileMatrix = 2, TileRow = 0, TileCol = 0 },
            TileSize = 256,
            Resampling = RasterResampling.Nearest,
        };

        var block = await ReadBlockAsync(reader, registration, request);
        block.Should().BeNull();
    }

    // Protects source-tile budget enforcement without leaking storage details.
    // Fails when a tile without overviews returns null instead of a budget failure.
    // Does not cover full HTTP route middleware or MinIO integration.
    [UnitTest]
    public async Task ReadTileAsync_ExceedingMaxSourceTiles_ReturnsBudgetExceededWithoutStorageDetails()
    {
        var (registration, data) = NewTiledRegistration(new TiledFixtureSpec { TilesPerAxis = 5, GapBytes = 0, Bucket = "secret-bucket-name", Key = "private/path/no-overview.tif" });
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var reader = CreateWarpedReader(new InMemoryRangeReader(data), cache);

        var outcome = await reader.ReadTileAsync(
            new WarpedTileReadRequest { Registration = registration, Window = WebMercatorZ0Request() },
            CancellationToken.None);

        outcome.Block.Should().BeNull();
        outcome.Failure!.Reason.Should().Be(CogTileFailureReason.BudgetExceeded);
        outcome.Failure.Message.Should().Be(RasterWarpPlanner.MissingOverviewMessage);
        outcome.Failure.Message.Should().NotContain("secret-bucket-name");
        outcome.Failure.Message.Should().NotContain("private/path/no-overview.tif");
    }

    // protects=missing data in one band never blends into a calculation; fails_when=a pixel stays valid because another band
    // has data there; no_claim=reads that draw the bands side by side, where one valid band is enough.
    [UnitTest]
    public async Task ReadTileAsync_EveryBandRequired_KeepsNoDataOutOfInterpolation()
    {
        const byte noData = 7;
        const byte valid = 200;
        var (registration, _) = NewTiledRegistration(new TiledFixtureSpec { TilesPerAxis = 1, GapBytes = 0, Bucket = "test-bucket", Key = "two-bands.tif" });
        var metadata = registration.Metadata!;
        var data = new byte[metadata.TileWidth * metadata.TileHeight * 2];
        for (var pixel = 0; pixel < data.Length / 2; pixel++)
        {
            data[pixel * 2] = pixel % metadata.TileWidth < metadata.TileWidth / 2 ? noData : valid;
            data[(pixel * 2) + 1] = 100;
        }

        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var twoBands = registration with
        {
            Metadata = metadata with
            {
                BandCount = 2,
                NoData = "7",
                OverviewLevels = [.. metadata.OverviewLevels.Select(level => level with { TileByteCounts = [data.Length] })],
            },
        };

        var block = await ReadBlockAsync(
            CreateWarpedReader(new InMemoryRangeReader(data), cache),
            twoBands,
            WebMercatorZ0Request() with { Resampling = RasterResampling.Bilinear, RequireEveryBand = true });

        var visible = Enumerable.Range(0, block!.Mask.Length).Where(pixel => block.Mask[pixel] != 0).ToArray();
        visible.Should().NotBeEmpty().And.OnlyContain(pixel => Math.Abs(block.Bands[0][pixel] - valid) < 1e-9);
    }

    // Protects bounded concurrent fetching of disjoint coalesced byte ranges up to 4.
    // Fails when ranges are fetched sequentially or exceed MaxConcurrentRangeReads.
    // Does not measure real object-store latency.
    [UnitTest]
    public async Task ReadTileAsync_MultipleDisjointRanges_ReadsConcurrentlyBoundedToFour()
    {
        var (registration, data) = NewTiledRegistration(new TiledFixtureSpec { TilesPerAxis = 3, GapBytes = 128 * 1024, Bucket = "test-bucket", Key = "disjoint.tif" });
        var probe = CreateConcurrencyProbe(data);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 });
        var reader = CreateWarpedReader(probe.Reader, cache);

        var block = await ReadBlockAsync(reader, registration, WebMercatorZ0Request());

        block.Should().NotBeNull();
        probe.ReadCount.Should().Be(9);
        probe.MaxInFlight.Should().BeGreaterThan(1).And.BeLessOrEqualTo(CogWarpedTileReader.MaxConcurrentRangeReads);
    }

    private static CogWarpedTileReader CreateWarpedReader(ICloudRangeReader rangeReader, IMemoryCache cache)
        => new(
            [rangeReader],
            new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions())),
            new CogControlGridTransformer(transformService: null, cache),
            Options.Create(new RasterDynamicTilingOptions()));

    private static RasterWindowRequest WebMercatorZ0Request()
        => new()
        {
            Target = new RasterWindowTileTarget { TileMatrixSetId = "WebMercatorQuad", TileMatrix = 0, TileRow = 0, TileCol = 0 },
            TileSize = 256,
            Resampling = RasterResampling.Nearest,
        };

    private sealed record TiledFixtureSpec
    {
        public required int TilesPerAxis { get; init; }
        public required int GapBytes { get; init; }
        public required string Bucket { get; init; }
        public required string Key { get; init; }
    }

    private static (CogRegistration Registration, byte[] Data) NewTiledRegistration(TiledFixtureSpec spec)
    {
        const int tileSize = 16;
        const int tileBytes = tileSize * tileSize;
        var stride = tileBytes + spec.GapBytes;
        var tileCount = spec.TilesPerAxis * spec.TilesPerAxis;
        var data = new byte[stride * tileCount];
        var offsets = Enumerable.Range(0, tileCount).Select(i => (long)(i * stride)).ToArray();
        var counts = Enumerable.Repeat(tileBytes, tileCount).ToArray();
        var size = tileSize * spec.TilesPerAxis;
        var registration = new CogRegistration
        {
            Id = 2,
            LayerId = 1,
            Name = "tiled-cog",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = spec.Bucket,
            ObjectKey = spec.Key,
            ObjectETag = "etag-2",
            CreatedAt = DateTimeOffset.UtcNow,
            Metadata = new CogMetadata(
                Width: size,
                Height: size,
                BandCount: 1,
                PixelType: "uint8",
                Srid: 4326,
                Compression: "NONE",
                TileWidth: tileSize,
                TileHeight: tileSize,
                OverviewLevels: [new CogOverviewLevel(0, size, size, 0, offsets, counts)],
                Extent: new RasterExtent { XMin = -180, YMin = -85.05112878, XMax = 180, YMax = 85.05112878 }),
        };
        return (registration, data);
    }

    private sealed class ConcurrencyProbe
    {
        private int _inFlight;
        private int _maxInFlight;
        private int _readCount;
        private readonly TaskCompletionSource _secondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public required ICloudRangeReader Reader { get; init; }
        public required byte[] Data { get; init; }
        public int ReadCount => Volatile.Read(ref _readCount);
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public async Task<byte[]> ReadAsync(long offset, int length, CancellationToken ct)
        {
            var count = Interlocked.Increment(ref _readCount);
            var current = Interlocked.Increment(ref _inFlight);
            RecordMax(current);
            try
            {
                if (count >= 2)
                {
                    _secondEntered.TrySetResult();
                }

                await Task.WhenAny(_secondEntered.Task, Task.Delay(500, ct)).ConfigureAwait(false);
                return Data.AsSpan((int)offset, length).ToArray();
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private void RecordMax(int current)
        {
            int snapshot;
            while (current > (snapshot = Volatile.Read(ref _maxInFlight)))
            {
                Interlocked.CompareExchange(ref _maxInFlight, current, snapshot);
            }
        }
    }

    private static ConcurrencyProbe CreateConcurrencyProbe(byte[] data)
    {
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        var probe = new ConcurrencyProbe { Reader = reader, Data = data };
        reader.ReadRangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => probe.ReadAsync(call.ArgAt<long>(2), call.ArgAt<int>(3), call.ArgAt<CancellationToken>(5)));
        reader.ReadRangeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => probe.ReadAsync(call.ArgAt<long>(2), call.ArgAt<int>(3), call.ArgAt<CancellationToken>(4)));
        return probe;
    }

    private static CogRegistration NewGeographicRegistration(byte[] tile) => new()
    {
        Id = 1,
        LayerId = 1,
        Name = "geo-cog",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "test-bucket",
        ObjectKey = "geo.tif",
        ObjectETag = "etag-1",
        CreatedAt = DateTimeOffset.UtcNow,
        Metadata = new CogMetadata(
            Width: 256,
            Height: 256,
            BandCount: 1,
            PixelType: "uint8",
            Srid: 4326,
            Compression: "NONE",
            TileWidth: 256,
            TileHeight: 256,
            OverviewLevels: [new CogOverviewLevel(0, 256, 256, 0, [0], [tile.Length])],
            Extent: new RasterExtent { XMin = -180, YMin = -85.05112878, XMax = 180, YMax = 85.05112878 }),
    };

    private sealed class InMemoryRangeReader(byte[] data) : ICloudRangeReader
    {
        public int ReadCount { get; private set; }

        public CloudStorageProvider Provider => CloudStorageProvider.AwsS3;

        public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return Task.FromResult(data.AsSpan((int)offset, length).ToArray());
        }

        public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, string etag, CancellationToken cancellationToken = default)
            => ReadRangeAsync(bucket, key, offset, length, cancellationToken);

        public Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
            => Task.FromResult<Stream>(new MemoryStream(data, (int)offset, length));

        public Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult<long>(data.Length);

        public Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult(new CloudObjectMetadata { SizeBytes = data.Length, ETag = "etag-1" });
    }
}
