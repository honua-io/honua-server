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
