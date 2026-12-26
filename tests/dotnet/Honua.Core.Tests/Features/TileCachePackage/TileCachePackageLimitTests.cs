// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Honua.Core.Features.TileCachePackage.Domain;
using Honua.Core.Features.TileCachePackage.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Core.Tests.Features.TileCachePackage;

public sealed class TileCachePackageLimitTests
{
    private const int TilesPerBundle = 16_384;
    private const int BundleDataStart = 64 + (TilesPerBundle * 8);
    private const double HalfWorld = 20037508.342789244;

    [UnitTest]
    public async Task ReadTilesAsync_PackageOverTileLimit_IsRefusedBeforeTheFirstTile()
    {
        using var package = CompactPackage(Enumerable.Repeat(BundleOfOneByteTiles(), 611));
        var reader = new GeoServicesTileCachePackageReader();
        var descriptor = await reader.ReadDescriptorAsync(package);
        await using var tiles = reader.ReadTilesAsync(package, descriptor, 0, 0).GetAsyncEnumerator();

        var readFirst = async () => await tiles.MoveNextAsync();

        await readFirst.Should().ThrowAsync<InvalidDataException>().WithMessage("*10,000,000 tiles*");
    }

    [UnitTest]
    public async Task ReadTilesAsync_BundleIndexesOverDecompressedLimit_IsRefusedBeforeTheFirstTile()
    {
        var bundles = (int)(GeoServicesTileCachePackageReader.MaxDecompressedBytes / BundleDataStart) + 1;
        using var package = CompactPackage([BundleOfOneByteTiles(), .. Enumerable.Repeat(new byte[BundleDataStart], bundles)]);
        var reader = new GeoServicesTileCachePackageReader();
        var descriptor = await reader.ReadDescriptorAsync(package);
        await using var tiles = reader.ReadTilesAsync(package, descriptor, 0, 0).GetAsyncEnumerator();

        var readFirst = async () => await tiles.MoveNextAsync();

        await readFirst.Should().ThrowAsync<InvalidDataException>().WithMessage("*decompressed limit*");
    }

    [UnitTest]
    public async Task ReadTilesAsync_PackageWithFullBundles_ReadsEveryTile()
    {
        using var package = CompactPackage(Enumerable.Repeat(BundleOfOneByteTiles(), 2));
        var reader = new GeoServicesTileCachePackageReader();
        var descriptor = await reader.ReadDescriptorAsync(package);
        var read = 0;

        await foreach (var tile in reader.ReadTilesAsync(package, descriptor, 0, 0))
        {
            read += tile.Content.Length;
        }

        read.Should().Be(2 * TilesPerBundle);
    }

    [UnitTest]
    public void DecodeCompactV2Bundle_DoesNotDoubleChargeDecompressionBudget()
    {
        // Calling DecodeCompactV2Bundle directly after ReadBounded already deducted the full
        // bundle length ensures non-overlapping tile ranges are not charged a second time
        // (which previously rejected valid packages above ~1 GiB against the 2 GiB cap).
        var bundle = BundleOfOneByteTiles();

        var tiles = GeoServicesTileCachePackageReader
            .DecodeCompactV2Bundle(bundle, level: 0, baseRow: 0, baseCol: 0, CancellationToken.None)
            .ToList();

        tiles.Should().HaveCount(TilesPerBundle);
        tiles.Sum(static tile => tile.Content.Length).Should().Be(TilesPerBundle);
    }

    [UnitTest]
    public async Task ReadDescriptorAsync_TileOriginTextOverLimit_IsRefused()
    {
        var pieces = string.Concat(Enumerable.Repeat("<![CDATA[ ]]>", 1_000));
        using var package = ExplodedPackage($"{-HalfWorld:R} {HalfWorld:R}{pieces}");

        var read = async () => await new GeoServicesTileCachePackageReader().ReadDescriptorAsync(package);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*TileOrigin*256*");
    }

    [UnitTest]
    public async Task ReadDescriptorAsync_TileOriginInSeveralTextPieces_IsRead()
    {
        using var package = ExplodedPackage($"<![CDATA[{-HalfWorld:R} ]]><![CDATA[{HalfWorld:R}]]>");

        var descriptor = await new GeoServicesTileCachePackageReader().ReadDescriptorAsync(package);

        descriptor.TileMatrixSetIdentifier.Should().Be("WebMercatorQuad");
    }

    [UnitTest]
    public async Task ReadDescriptorAsync_ManyArchiveEntries_IsRefusedWithoutLoadingThem()
    {
        const int entries = 500_000;
        const long allocationAllowance = 60_000_000;
        using var package = ZipDirectoryFiles.WithEmptyEntries(entries);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        var read = async () => await new GeoServicesTileCachePackageReader().ReadDescriptorAsync(package);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*100,000*");
        (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore).Should().BeLessThan(allocationAllowance);
    }

    [UnitTest]
    public async Task ReadTilesAsync_CountAndReadCombinedOverBudget_SharesSingleDecompressionBudget()
    {
        var bundle = new byte[BundleDataStart + 100];
        BinaryPrimitives.WriteInt64LittleEndian(bundle.AsSpan(64), (100L << 40) | (uint)BundleDataStart);
        using var package = CompactPackage([bundle]);
        var reader = new GeoServicesTileCachePackageReader(maxDecompressedBytes: 250_000);
        var descriptor = await reader.ReadDescriptorAsync(package);
        await using var tiles = reader.ReadTilesAsync(package, descriptor, 0, 0).GetAsyncEnumerator();

        var readFirst = async () => await tiles.MoveNextAsync();

        await readFirst.Should().ThrowAsync<InvalidDataException>().WithMessage("*decompressed limit*");
    }

    [UnitTest]
    public async Task ReadTilesAsync_HighCompressionRatioBundle_IsRefused()
    {
        var bombBundle = new byte[4 * 1024 * 1024];
        using var package = new MemoryStream();
        using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "root.json", Encoding.UTF8.GetBytes($$"""
                {
                  "name": "tiles", "tileBundlesPath": "./tile",
                  "storageInfo": { "storageFormat": "CompactV2", "packetSize": 128 },
                  "tileInfo": {
                    "rows": 256, "cols": 256, "format": "PNG",
                    "spatialReference": { "wkid": 3857, "latestWkid": 3857 },
                    "origin": { "x": {{-HalfWorld:R}}, "y": {{HalfWorld:R}} },
                    "lods": [ { "level": 0, "resolution": {{2 * HalfWorld / 256:R}} } ]
                  }
                }
                """));
            using var entry = archive.CreateEntry("tile/L00/R0000C0000.bundle", CompressionLevel.Optimal).Open();
            entry.Write(bombBundle);
        }

        package.Position = 0;
        var reader = new GeoServicesTileCachePackageReader();
        var descriptor = await reader.ReadDescriptorAsync(package);
        await using var tiles = reader.ReadTilesAsync(package, descriptor, 0, 0).GetAsyncEnumerator();

        var readFirst = async () => await tiles.MoveNextAsync();

        await readFirst.Should().ThrowAsync<InvalidDataException>().WithMessage("*compression ratio*");
    }

    [UnitTest]
    public async Task ReadDescriptorAsync_DeeplyNestedConfXml_IsRefused()
    {
        var open = string.Concat(Enumerable.Repeat("<x>", 140));
        var close = string.Concat(Enumerable.Repeat("</x>", 140));
        using var nested = new MemoryStream();
        using (var archive = new ZipArchive(nested, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "conf.xml", Encoding.UTF8.GetBytes($"<CacheInfo>{open}{close}</CacheInfo>"));
        }

        nested.Position = 0;
        var read = async () => await new GeoServicesTileCachePackageReader().ReadDescriptorAsync(nested);

        await read.Should().ThrowAsync<System.Xml.XmlException>().WithMessage("*nesting depth*");
    }

    [UnitTest]
    public async Task ReadDescriptorAsync_DeeplyNestedLodInfo_IsRefused()
    {
        var open = string.Concat(Enumerable.Repeat("<x>", 140));
        var close = string.Concat(Enumerable.Repeat("</x>", 140));
        using var nested = new MemoryStream();
        using (var archive = new ZipArchive(nested, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "conf.xml", Encoding.UTF8.GetBytes($"""
                <CacheInfo>
                  <TileCacheInfo>
                    <LODInfos><LODInfo><LevelID>0</LevelID>{open}{close}</LODInfo></LODInfos>
                  </TileCacheInfo>
                </CacheInfo>
                """));
        }

        nested.Position = 0;
        var read = async () => await new GeoServicesTileCachePackageReader().ReadDescriptorAsync(nested);

        await read.Should().ThrowAsync<System.Xml.XmlException>().WithMessage("*nesting depth*");
    }

    private static MemoryStream CompactPackage(IEnumerable<byte[]> bundles)
    {
        var package = new MemoryStream();
        using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "root.json", Encoding.UTF8.GetBytes($$"""
                {
                  "name": "tiles", "tileBundlesPath": "./tile",
                  "storageInfo": { "storageFormat": "CompactV2", "packetSize": 128 },
                  "tileInfo": {
                    "rows": 256, "cols": 256, "format": "PNG",
                    "spatialReference": { "wkid": 3857, "latestWkid": 3857 },
                    "origin": { "x": {{-HalfWorld:R}}, "y": {{HalfWorld:R}} },
                    "lods": [ { "level": 0, "resolution": {{2 * HalfWorld / 256:R}} } ]
                  }
                }
                """));
            foreach (var (index, bundle) in bundles.Index())
            {
                Write(archive, $"tile/L00/R0000C{index * 128:x4}.bundle", bundle);
            }
        }

        package.Position = 0;
        return package;
    }

    private static byte[] BundleOfOneByteTiles()
    {
        var bundle = new byte[BundleDataStart + TilesPerBundle];
        for (var tile = 0; tile < TilesPerBundle; tile++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bundle.AsSpan(64 + (tile * 8)), (1L << 40) | (uint)(BundleDataStart + tile));
        }

        return bundle;
    }

    private static MemoryStream ExplodedPackage(string tileOrigin)
    {
        var package = new MemoryStream();
        using (var archive = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "conf.xml", Encoding.UTF8.GetBytes($"""
                <CacheInfo>
                  <TileCacheInfo>
                    <SpatialReference><WKID>3857</WKID></SpatialReference>
                    <TileCols>256</TileCols>
                    <TileOrigin>{tileOrigin}</TileOrigin>
                    <LODInfos><LODInfo><LevelID>0</LevelID><Resolution>{2 * HalfWorld / 256:R}</Resolution></LODInfo></LODInfos>
                  </TileCacheInfo>
                  <TileImageInfo><CacheTileFormat>PNG</CacheTileFormat></TileImageInfo>
                </CacheInfo>
                """));
        }

        package.Position = 0;
        return package;
    }

    private static void Write(ZipArchive archive, string name, byte[] content)
    {
        using var entry = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
        entry.Write(content);
    }
}
