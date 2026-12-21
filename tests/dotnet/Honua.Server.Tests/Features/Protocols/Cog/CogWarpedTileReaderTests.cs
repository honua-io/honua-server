// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Protocol(TestProtocols.Cog)]
public sealed partial class CogWarpedTileReaderTests
{
    [UnitTest]
    public async Task BuildGridAsync_IdentityAnd4326To3857_ShortCircuitsAndCaches()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 16 });
        var transformer = new CogControlGridTransformer(transformService: null, cache);
        var request = new CogControlGridRequest
        {
            TileMatrixSetId = "WebMercatorQuad",
            TileMatrix = 1,
            TileRow = 0,
            TileCol = 0,
            OutputSize = 256,
            Bounds = TileMath.GetTileBounds(0, 0, 1),
            OutputSrid = 3857,
            SourceSrid = 4326,
            SourcePixelSizeX = 0.703125,
            SourcePixelSizeY = 0.703125,
        };

        var first = await transformer.BuildGridAsync(request, CancellationToken.None);
        var second = await transformer.BuildGridAsync(request, CancellationToken.None);

        first.Should().NotBeNull();
        second.Should().BeSameAs(first);
        var center = first!.Sample(0.5 * (request.Bounds.XMin + request.Bounds.XMax), 0.5 * (request.Bounds.YMin + request.Bounds.YMax));
        center.X.Should().BeInRange(-180.0, 180.0);
        center.Y.Should().BeInRange(-85.1, 85.1);
    }

    [UnitTest]
    public async Task ReadTileAsync_GeographicCogOnWebMercatorTile_ReturnsWarpedBlockAndEncodesPng()
    {
        var tile = Enumerable.Repeat((byte)180, 256 * 256).ToArray();
        var registration = NewGeographicRegistration(tile);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 16 });
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var reader = new CogWarpedTileReader(
            [new InMemoryRangeReader(tile)],
            registry,
            new CogControlGridTransformer(transformService: null, cache));
        var request = new RasterWindowRequest
        {
            Target = new RasterWindowTileTarget { TileMatrixSetId = "WebMercatorQuad", TileMatrix = 0, TileRow = 0, TileCol = 0 },
            TileSize = 256,
            Resampling = RasterResampling.Nearest,
        };

        var block = await reader.ReadTileAsync(registration, request, CancellationToken.None);

        block.Should().NotBeNull();
        block!.Width.Should().Be(256);
        block.Height.Should().Be(256);
        block.Bands.Should().ContainSingle();
        block.Mask.Should().Contain(255);
        block.Bands[0][0].Should().Be(180);
        var png = CogWarpedTileReader.EncodeBlockPng(block);
        png.Should().NotBeNull();
        png!.AsSpan(0, 4).ToArray().Should().Equal(0x89, 0x50, 0x4E, 0x47);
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
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 16 });
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var reader = new CogWarpedTileReader(
            [new InMemoryRangeReader(tile)],
            registry,
            new CogControlGridTransformer(transformService: null, cache));
        var request = new RasterWindowRequest
        {
            Target = new RasterWindowTileTarget { TileMatrixSetId = "WebMercatorQuad", TileMatrix = 2, TileRow = 0, TileCol = 0 },
            TileSize = 256,
            Resampling = RasterResampling.Nearest,
        };

        var block = await reader.ReadTileAsync(registration, request, CancellationToken.None);
        block.Should().BeNull();
    }

    // protects=requests spanning more than the source-tile budget return raster_budget_exceeded without leaking storage details;
    // fails_when=a tile without overviews returns null/404 instead of BudgetExceededMessage;
    // no_claim=does not verify full HTTP route middleware or MinIO integration.
    [UnitTest]
    public async Task ReadAdmittedTileAsync_ExceedingMaxSourceTiles_ReturnsBudgetExceededWithoutStorageDetails()
    {
        // 5x5 internal tiles (25 tiles > default budget of 16) with no overviews.
        const int tileSize = 16;
        const int tilesPerAxis = 5;
        const int tileBytes = tileSize * tileSize;
        var data = new byte[tileBytes * tilesPerAxis * tilesPerAxis];
        var offsets = Enumerable.Range(0, tilesPerAxis * tilesPerAxis).Select(i => (long)(i * tileBytes)).ToArray();
        var counts = Enumerable.Repeat((long)tileBytes, tilesPerAxis * tilesPerAxis).ToArray();
        var registration = new CogRegistration
        {
            Id = 2,
            LayerId = 1,
            Name = "no-overview-cog",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "secret-bucket-name",
            ObjectKey = "private/path/no-overview.tif",
            ObjectETag = "etag-2",
            CreatedAt = DateTimeOffset.UtcNow,
            Metadata = new CogMetadata(
                Width: tileSize * tilesPerAxis,
                Height: tileSize * tilesPerAxis,
                BandCount: 1,
                PixelType: "uint8",
                Srid: 4326,
                Compression: "NONE",
                TileWidth: tileSize,
                TileHeight: tileSize,
                OverviewLevels: [new CogOverviewLevel(0, tileSize * tilesPerAxis, tileSize * tilesPerAxis, 0, offsets, counts)],
                Extent: new RasterExtent { XMin = -180, YMin = -85.05112878, XMax = 180, YMax = 85.05112878 }),
        };
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 16 });
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var reader = new CogWarpedTileReader(
            [new InMemoryRangeReader(data)],
            registry,
            new CogControlGridTransformer(transformService: null, cache));
        var request = new RasterWindowRequest
        {
            Target = new RasterWindowTileTarget { TileMatrixSetId = "WebMercatorQuad", TileMatrix = 0, TileRow = 0, TileCol = 0 },
            TileSize = 256,
            Resampling = RasterResampling.Nearest,
        };

        var outcome = await reader.ReadAdmittedTileAsync(
            new WarpedTileReadRequest { Registration = registration, Request = request },
            CancellationToken.None);

        outcome.Block.Should().BeNull();
        outcome.BudgetExceededMessage.Should().Be(CogWarpedTileReader.MissingOverviewBudgetMessage);
        outcome.BudgetExceededMessage.Should().NotContain("secret-bucket-name");
        outcome.BudgetExceededMessage.Should().NotContain("private/path/no-overview.tif");
    }

    // protects=multiple disjoint coalesced byte ranges are fetched concurrently up to the cap of 4;
    // fails_when=ranges are read sequentially (maxInFlight == 1) or exceed MaxConcurrentRangeReads;
    // no_claim=does not measure real object-store latency.
    [UnitTest]
    public async Task ReadTileAsync_MultipleDisjointRanges_ReadsConcurrentlyBoundedToFour()
    {
        const int tileSize = 16;
        const int tilesPerAxis = 3; // 9 tiles <= 16 budget
        const int tileBytes = tileSize * tileSize;
        const int gap = 128 * 1024; // > 64 KiB coalescing gap so every tile is a separate range
        var stride = tileBytes + gap;
        var data = new byte[stride * tilesPerAxis * tilesPerAxis];
        var offsets = Enumerable.Range(0, tilesPerAxis * tilesPerAxis).Select(i => (long)(i * stride)).ToArray();
        var counts = Enumerable.Repeat((long)tileBytes, tilesPerAxis * tilesPerAxis).ToArray();
        var rangeReader = new ConcurrencyTrackingRangeReader(data);
        var registration = new CogRegistration
        {
            Id = 3,
            LayerId = 1,
            Name = "disjoint-cog",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "test-bucket",
            ObjectKey = "disjoint.tif",
            ObjectETag = "etag-3",
            CreatedAt = DateTimeOffset.UtcNow,
            Metadata = new CogMetadata(
                Width: tileSize * tilesPerAxis,
                Height: tileSize * tilesPerAxis,
                BandCount: 1,
                PixelType: "uint8",
                Srid: 4326,
                Compression: "NONE",
                TileWidth: tileSize,
                TileHeight: tileSize,
                OverviewLevels: [new CogOverviewLevel(0, tileSize * tilesPerAxis, tileSize * tilesPerAxis, 0, offsets, counts)],
                Extent: new RasterExtent { XMin = -180, YMin = -85.05112878, XMax = 180, YMax = 85.05112878 }),
        };
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 16 });
        var registry = new TileMatrixSetRegistry(Options.Create(new TileMatrixSetDefinitionOptions()));
        var reader = new CogWarpedTileReader(
            [rangeReader],
            registry,
            new CogControlGridTransformer(transformService: null, cache));
        var request = new RasterWindowRequest
        {
            Target = new RasterWindowTileTarget { TileMatrixSetId = "WebMercatorQuad", TileMatrix = 0, TileRow = 0, TileCol = 0 },
            TileSize = 256,
            Resampling = RasterResampling.Nearest,
        };

        var block = await reader.ReadTileAsync(registration, request, CancellationToken.None);

        block.Should().NotBeNull();
        rangeReader.ReadCount.Should().Be(9);
        rangeReader.MaxInFlight.Should().BeGreaterThan(1).And.BeLessOrEqualTo(CogWarpedTileReader.MaxConcurrentRangeReads);
    }

    private sealed class ConcurrencyTrackingRangeReader(byte[] data) : ICloudRangeReader
    {
        private int _inFlight;
        private int _maxInFlight;
        private int _readCount;
        private readonly TaskCompletionSource _secondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ReadCount => Volatile.Read(ref _readCount);

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public CloudStorageProvider Provider => CloudStorageProvider.AwsS3;

        public async Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
        {
            var count = Interlocked.Increment(ref _readCount);
            var current = Interlocked.Increment(ref _inFlight);
            UpdateMax(current);
            try
            {
                if (count >= 2)
                {
                    _secondEntered.TrySetResult();
                }

                await Task.WhenAny(_secondEntered.Task, Task.Delay(500, cancellationToken)).ConfigureAwait(false);
                return data.AsSpan((int)offset, length).ToArray();
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private void UpdateMax(int current)
        {
            int snapshot;
            while (current > (snapshot = Volatile.Read(ref _maxInFlight)))
            {
                Interlocked.CompareExchange(ref _maxInFlight, current, snapshot);
            }
        }

        public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, string etag, CancellationToken cancellationToken = default)
            => ReadRangeAsync(bucket, key, offset, length, cancellationToken);

        public Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
            => Task.FromResult<Stream>(new MemoryStream(data, (int)offset, length));

        public Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult<long>(data.Length);

        public Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
            => Task.FromResult(new CloudObjectMetadata { SizeBytes = data.Length, ETag = "etag-3" });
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
