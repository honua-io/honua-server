// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.TileCachePackage.Abstractions;
using Honua.Core.Features.TileCachePackage.Domain;
using Honua.Core.Features.TileCachePackage.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Collection("Database")]
public sealed class PostgresOgcTileCacheSinkTests(PostgresFixture fixture)
{
    private const string SourceServiceUrl = "https://wmts.example.test/wmts";

    private async Task ClearTileCachesAsync()
    {
        // honua.tile_caches/_entries are process-global (not search_path
        // scoped). These tests assert a first write is Inserted (not AlreadyPresent), so clear
        // the deterministic-cache-id rows up front. The class is one xUnit collection, so its
        // tests do not run concurrently with each other.
        await fixture.ApplyGlobalSeedSqlAsync(
            "TRUNCATE TABLE honua.tile_cache_entries, honua.tile_caches RESTART IDENTITY CASCADE;");
    }

    [Fact]
    public async Task ImportAsync_PackageUnreadableOrEmpty_KeepsEveryTileOfTheEarlierImport()
    {
        await ClearTileCachesAsync();
        var cacheId = (await ImportPackageAsync(Tiles((0, 1), (1, 2)))).TileCacheId!;

        var importCutShort = () => ImportPackageAsync(CutShortAfter(Tiles((0, 9), (2, 8))));
        await importCutShort.Should().ThrowAsync<InvalidDataException>();
        var importEmpty = () => ImportPackageAsync(Tiles());
        await importEmpty.Should().ThrowAsync<InvalidDataException>("a package without tiles must not empty the cache");
        (await ReadTileAsync(cacheId, 1, 0, 0)).Content.Should().Equal([1], "a package that failed part way must not replace a tile");
        (await ReadTileAsync(cacheId, 1, 1, 0)).Content.Should().Equal([2]);
        (await ReadTileAsync(cacheId, 1, 2, 0)).RowCount.Should().Be(0);

        var completed = await ImportPackageAsync(Tiles((0, 9), (2, 8)));

        completed.TilesImported.Should().Be(2);
        (await ReadTileAsync(cacheId, 1, 0, 0)).Content.Should().Equal([9]);
        (await ReadTileAsync(cacheId, 1, 1, 0)).RowCount.Should().Be(0, "a tile missing from the new package must not keep being served");
        (await ReadTileAsync(cacheId, 1, 2, 0)).Content.Should().Equal([8]);
    }

    [Fact]
    public async Task ImportAsync_DifferentZoomRange_PreservesPriorZoomLevelsAndExpandsRange()
    {
        await ClearTileCachesAsync();
        var cacheId = (await ImportPackageAsync(
            TilesAtZoom(1, (0, 1), (1, 2)), minZoom: 1, maxZoom: 1)).TileCacheId!;

        var added = await ImportPackageAsync(
            TilesAtZoom(2, (0, 7)), minZoom: 2, maxZoom: 2);

        added.TilesImported.Should().Be(1);
        (await ReadTileAsync(cacheId, 1, 0, 0)).Content.Should().Equal([1], "importing zoom 2 must preserve zoom 1 tiles");
        (await ReadTileAsync(cacheId, 1, 1, 0)).Content.Should().Equal([2]);
        (await ReadTileAsync(cacheId, 2, 0, 0)).Content.Should().Equal([7]);
        (await ReadCacheZoomRangeAsync(cacheId)).Should().Be((1, 2));

        // Re-importing zoom 1 replaces stale tiles inside zoom 1 while still preserving zoom 2.
        await ImportPackageAsync(TilesAtZoom(1, (0, 9)), minZoom: 1, maxZoom: 1);

        (await ReadTileAsync(cacheId, 1, 0, 0)).Content.Should().Equal([9]);
        (await ReadTileAsync(cacheId, 1, 1, 0)).RowCount.Should().Be(0);
        (await ReadTileAsync(cacheId, 2, 0, 0)).Content.Should().Equal([7]);
        (await ReadCacheZoomRangeAsync(cacheId)).Should().Be((1, 2));
    }

    private static TileCachePackageImportRequest PackageRequest()
        => new() { Package = new MemoryStream([1]), FileName = "atomic.tpkx", TilesetId = "atomic-reimport" };

    private static ITileCachePackageReader PackageHolding(IAsyncEnumerable<TileCachePackageTile> tiles, int minLevel = 1, int maxLevel = 1)
    {
        var descriptor = new TileCachePackageDescriptor
        {
            StorageFormat = TileCacheStorageFormat.CompactV2,
            DataType = TileCacheDataType.Raster,
            ContentType = "image/png",
            TileMatrixSetIdentifier = "WebMercatorQuad",
            Wkid = 3857,
            TileSize = 256,
            MinLevel = minLevel,
            MaxLevel = maxLevel,
            TileBundlesPath = "tile"
        };
        var reader = new Mock<ITileCachePackageReader>();
        reader.Setup(package => package.CanRead(It.IsAny<string>())).Returns(true);
        reader.Setup(package => package.ReadDescriptorAsync(It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(descriptor);
        reader.Setup(package => package.ReadTilesAsync(
                It.IsAny<Stream>(), It.IsAny<TileCachePackageDescriptor>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(tiles);
        return reader.Object;
    }

    private Task<TileCachePackageImportResult> ImportPackageAsync(IAsyncEnumerable<TileCachePackageTile> tiles, int minZoom = 1, int maxZoom = 1)
        => new TileCachePackageImportService(
                PackageHolding(tiles, minZoom, maxZoom),
                new PostgresOgcTileCacheSink(new FixtureConnectionProvider(fixture), NullLogger<PostgresOgcTileCacheSink>.Instance),
                NullLogger<TileCachePackageImportService>.Instance)
            .ImportAsync(PackageRequest());

    private static IAsyncEnumerable<TileCachePackageTile> Tiles(params (int X, byte Value)[] tiles)
        => TilesAtZoom(1, tiles);

    private static IAsyncEnumerable<TileCachePackageTile> TilesAtZoom(int z, params (int X, byte Value)[] tiles)
        => tiles.Select(tile => new TileCachePackageTile { Z = z, X = tile.X, Y = 0, Content = [tile.Value] }).ToAsyncEnumerable();

    private static async IAsyncEnumerable<TileCachePackageTile> CutShortAfter(IAsyncEnumerable<TileCachePackageTile> tiles)
    {
        await foreach (var tile in tiles)
        {
            yield return tile;
        }

        throw new InvalidDataException("The package ends inside a bundle.");
    }

    [Fact]
    public async Task WriteTileAsync_Inserts_Then_RepeatedWrite_IsAlreadyPresent()
    {
        await ClearTileCachesAsync();

        var sink = new PostgresOgcTileCacheSink(
            new FixtureConnectionProvider(fixture),
            NullLogger<PostgresOgcTileCacheSink>.Instance);

        var descriptor = new OgcTileCacheDescriptor
        {
            LayerIdentifier = "basemap",
            TileMatrixSetIdentifier = "WebMercatorQuad",
            SourceServiceUrl = SourceServiceUrl,
            TileFormat = "image/png",
            StyleIdentifier = "default",
            MinZoom = 0,
            MaxZoom = 1
        };
        var cacheId = await sink.EnsureTileCacheAsync(descriptor);
        cacheId.Should().StartWith("tilecache:basemap:webmercatorquad:");

        var bytes = Encoding.UTF8.GetBytes("tile-content-z0-x0-y0");
        var record = new OgcTileCacheRecord
        {
            TileCacheId = cacheId,
            Z = 0,
            X = 0,
            Y = 0,
            ContentType = "image/png",
            Content = bytes,
            SourceUrl = SourceServiceUrl
        };

        var firstStatus = await sink.WriteTileAsync(record);
        firstStatus.Should().Be(OgcTileCacheWriteStatus.Inserted);

        var secondStatus = await sink.WriteTileAsync(record);
        secondStatus.Should().Be(OgcTileCacheWriteStatus.AlreadyPresent);

        var (rowCount, persistedContent) = await ReadTileAsync(cacheId, 0, 0, 0);
        rowCount.Should().Be(1, "repeated writes must not duplicate the row");
        persistedContent.Should().BeEquivalentTo(bytes);
    }

    [Fact]
    public async Task EnsureTileCacheAsync_IsIdempotent_AndExpandsZoomRange()
    {
        await ClearTileCachesAsync();

        var sink = new PostgresOgcTileCacheSink(
            new FixtureConnectionProvider(fixture),
            NullLogger<PostgresOgcTileCacheSink>.Instance);

        var descriptor = new OgcTileCacheDescriptor
        {
            LayerIdentifier = "topo",
            TileMatrixSetIdentifier = "WebMercatorQuad",
            SourceServiceUrl = SourceServiceUrl,
            TileFormat = "image/png",
            StyleIdentifier = "default",
            MinZoom = 1,
            MaxZoom = 2
        };
        var firstId = await sink.EnsureTileCacheAsync(descriptor);
        var expanded = descriptor with { MinZoom = 0, MaxZoom = 3 };
        var secondId = await sink.EnsureTileCacheAsync(expanded);
        secondId.Should().Be(firstId, "the descriptor fingerprint must be deterministic");

        var (min, max) = await ReadCacheZoomRangeAsync(firstId);
        min.Should().Be(0);
        max.Should().Be(3);
    }

    private async Task<(int RowCount, byte[] Content)> ReadTileAsync(string cacheId, int z, int x, int y)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT content FROM honua.tile_cache_entries
            WHERE tile_cache_id = @cache AND zoom_level = @z AND tile_column = @x AND tile_row = @y;
            """;
        cmd.Parameters.AddWithValue("cache", cacheId);
        cmd.Parameters.AddWithValue("z", z);
        cmd.Parameters.AddWithValue("x", x);
        cmd.Parameters.AddWithValue("y", y);

        var bytes = Array.Empty<byte>();
        var count = 0;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            count++;
            bytes = (byte[])reader.GetValue(0);
        }

        return (count, bytes);
    }

    private async Task<(int Min, int Max)> ReadCacheZoomRangeAsync(string cacheId)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT min_zoom, max_zoom FROM honua.tile_caches WHERE tile_cache_id = @cache;";
        cmd.Parameters.AddWithValue("cache", cacheId);
        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private sealed class FixtureConnectionProvider(PostgresFixture postgresFixture) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => postgresFixture.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => await postgresFixture.DataSource.OpenConnectionAsync(cancellationToken);

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }
}
