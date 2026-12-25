// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using CoreGeometryStorageType = Honua.Core.Features.FeatureStore.Abstractions.GeometryStorageType;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed partial class DenseLowZoomMvtBudgetIntegrationTests : IAsyncLifetime
{
    private const int Budget = 32_768;
    private const int WideBudget = 2_000_000;

    private static readonly ObjectPool<Dictionary<string, object?>> DictionaryPool =
        new DefaultObjectPoolProvider().Create(
            new Honua.Core.Features.Infrastructure.ServiceRegistration.DictionaryPooledObjectPolicy());

    private static readonly TileOptions Options = new() { TileBuffer = 0, TileExtent = 4096 };

    private readonly PostgresFixture _fixture;
    private string _schema = null!;

    public DenseLowZoomMvtBudgetIntegrationTests(PostgresFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        _schema = await _fixture.CreateIsolatedSchemaAsync(nameof(DenseLowZoomMvtBudgetIntegrationTests));
        await _fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.features (
                layer_id integer NOT NULL,
                objectid bigint NOT NULL,
                geometry geometry,
                attributes jsonb
            );
            INSERT INTO {_schema}.features (layer_id, objectid, geometry, attributes)
            SELECT 1,
                   g,
                   ST_SetSRID(ST_MakePoint(-120 + (g * 0.02), 35), 4326),
                   jsonb_build_object('name', 'dense-' || g::text, 'payload', repeat('x', 4096) || g::text)
            FROM generate_series(1, 16) AS g;
            INSERT INTO {_schema}.features (layer_id, objectid, geometry, attributes) VALUES
                (1, 101, ST_SetSRID(ST_GeomFromText('POLYGON((-140 20, -135 20, -135 25, -140 25, -140 20))'), 4326),
                    jsonb_build_object('name', 'dense-box-a', 'payload', repeat('y', 4096))),
                (1, 102, ST_SetSRID(ST_GeomFromText('POLYGON((-80 10, -75 10, -75 15, -80 15, -80 10))'), 4326),
                    jsonb_build_object('name', 'dense-box-b', 'payload', repeat('z', 4096)));

            CREATE TABLE {_schema}.dense_features (
                objectid bigint PRIMARY KEY,
                geom geometry(Geometry, 4326),
                name text,
                payload text
            );
            INSERT INTO {_schema}.dense_features (objectid, geom, name, payload)
            SELECT g,
                   ST_SetSRID(ST_MakePoint(-120 + (g * 0.02), 35), 4326),
                   'dense-' || g::text,
                   repeat('x', 4096) || g::text
            FROM generate_series(1, 16) AS g;
            INSERT INTO {_schema}.dense_features (objectid, geom, name, payload) VALUES
                (101, ST_SetSRID(ST_GeomFromText('POLYGON((-140 20, -135 20, -135 25, -140 25, -140 20))'), 4326),
                    'dense-box-a', repeat('y', 4096)),
                (102, ST_SetSRID(ST_GeomFromText('POLYGON((-80 10, -75 10, -75 15, -80 15, -80 10))'), 4326),
                    'dense-box-b', repeat('z', 4096));
            """);
    }

    public Task DisposeAsync() => _fixture.DropSchemaAsync(_schema);

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData(4326)]
    public async Task GetMvtTile_DenseZoom0_ReturnsTileWithinBudget(int? outputSrid)
    {
        var query = new FeatureQuery { SpatialReferenceSrid = 4326, OutputSrid = outputSrid };
        var wide = new TileLimits { MaxTileSize = WideBudget, MaxFeaturesPerTile = 0 };
        var budget = new TileLimits { MaxTileSize = Budget, MaxFeaturesPerTile = 0 };
        var builder = CreateQueryBuilder();

        var full = builder.BuildMvtTileQuery(1, 0, 0, 0, query, Options, wide);
        full.Sql.Should().NotContain("ST_SnapToGrid");
        var unthinned = await ExecuteScalarAsync(full);
        unthinned.Should().NotBeNull();
        unthinned!.Length.Should().BeGreaterThan(Budget, "the historical encode is the tile the budget used to refuse");

        var fitted = await MvtTileBudgetFitter.ReadAsync(
            budget.MaxTileSize,
            step => builder.BuildMvtTileQuery(
                1, 0, 0, 0, query, Options, budget, CoreGeometryStorageType.Geometry, null, step),
            ReadManagedAsync,
            CancellationToken.None);
        AssertWithinBudget(fitted);

        var reader = CreateReader();
        var sourceFull = await reader.GetMvtTileAsync(1, 0, 0, 0, query, Options, wide);
        sourceFull.Should().NotBeNull();
        sourceFull!.Length.Should().BeGreaterThan(Budget);
        var sourceFitted = await reader.GetMvtTileAsync(1, 0, 0, 0, query, Options, budget);
        AssertWithinBudget(sourceFitted);
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task GetMvtTile_AttributeHeavy_RetainsEveryFeatureIdentity(int configuredLimit)
    {
        await InsertAttributeHeavyFeaturesAsync();
        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var limits = new TileLimits { MaxTileSize = 512_000, MaxFeaturesPerTile = configuredLimit };
        var builder = CreateQueryBuilder();
        var expectedIds = await ThinnedTileIdsAsync(configuredLimit);
        expectedIds.Should().HaveCount(configuredLimit > 0 ? configuredLimit : 16 + 2 + 5000);
        Array.Sort(expectedIds);

        for (MvtTileBudgetStep? step = MvtTileBudgetStep.Full; step is { } current; step = current.Next())
        {
            var pass = await ExecuteScalarAsync(builder.BuildMvtTileQuery(
                1, 0, 0, 0, query, Options, limits, CoreGeometryStorageType.Geometry, null, current));
            MvtTileDecoder.Decode(pass!).Layer("layer").Features
                .Select(feature => Convert.ToInt64(feature.Attributes["objectid"], System.Globalization.CultureInfo.InvariantCulture))
                .Order()
                .Should().Equal(expectedIds, $"pass {current.Index} must retain the same identities");
        }

        var builtIn = await MvtTileBudgetFitter.ReadAsync(
            limits.MaxTileSize,
            step => builder.BuildMvtTileQuery(
                1, 0, 0, 0, query, Options, limits, CoreGeometryStorageType.Geometry, null, step),
            ReadManagedAsync,
            CancellationToken.None);
        var mapped = await CreateReader().GetMvtTileAsync(1, 0, 0, 0, query, Options, limits);
        foreach (var payload in new[] { builtIn, mapped })
        {
            payload.Should().NotBeNull();
            payload!.Length.Should().BeLessThanOrEqualTo((int)limits.MaxTileSize);
            MvtTileDecoder.Decode(payload).Layer("layer").Features
                .Select(feature => Convert.ToInt64(feature.Attributes["objectid"], System.Globalization.CultureInfo.InvariantCulture))
                .Order()
                .Should().Equal(expectedIds);
        }
    }

    [IntegrationTheory]
    [InlineData(0, null, "OBJECTID", "name", "objectid", "payload")]
    [InlineData(1000, null, "OBJECTID", "name", "objectid", "payload")]
    [InlineData(1000, "payload", "OBJECTID", "name", "objectid")]
    public async Task BuildMvtTileQuery_RowStoresAnObjectIdAttribute_KeepsTheRowIdentifierUnderThatKey(
        int featureLimit, string? maskedField, params string[] expectedKeys)
    {
        await _fixture.ExecuteAsync(
            $"UPDATE {_schema}.features SET attributes = attributes || jsonb_build_object('objectid', -1, 'OBJECTID', -2)");
        var query = new FeatureQuery { SpatialReferenceSrid = 4326, EnforcedMaskedFields = maskedField is null ? null : [maskedField] };
        var limits = new TileLimits { MaxTileSize = long.MaxValue, MaxFeaturesPerTile = featureLimit };

        var tile = await ExecuteScalarAsync(CreateQueryBuilder().BuildMvtTileQuery(1, 0, 0, 0, query, Options, limits));

        var features = MvtTileDecoder.Decode(tile!).Layer("layer").Features.ToList();
        features.Should().HaveCount(16 + 2).And.OnlyContain(feature => feature.Attributes.Keys.Order(StringComparer.Ordinal).SequenceEqual(expectedKeys));
        features.Should().OnlyContain(feature => Equals(feature.Attributes["OBJECTID"], -2L));
        features.Select(feature => feature.Attributes["objectid"]).Should().OnlyHaveUniqueItems().And.NotContain(-1L);
    }

    [IntegrationTest]
    public async Task BuildMvtTileQuery_CustomGridAndRowStoresAnObjectIdAttribute_KeepsTheRowIdentifierUnderThatKey()
    {
        await _fixture.ExecuteAsync(
            $"UPDATE {_schema}.features SET attributes = attributes || jsonb_build_object('objectid', -1)");
        var grid = new GridGeometry
        {
            Id = "custom-crs84",
            Srid = 4326,
            IsGeographic = true,
            TopLeftX = -180,
            TopLeftY = 90,
            TileWidth = 256,
            TileHeight = 256,
            Levels = [new GridLevel(0, 279541132.0143589, 0.703125, 2, 1)]
        };
        var limits = new TileLimits { MaxTileSize = long.MaxValue, MaxFeaturesPerTile = 1000 };

        var tile = await ExecuteScalarAsync(CreateQueryBuilder().BuildMvtTileQuery(
            1, 0, 0, 0, new FeatureQuery { SpatialReferenceSrid = 4326 }, Options, limits, gridGeometry: grid));

        var features = MvtTileDecoder.Decode(tile!).Layer("layer").Features.ToList();
        features.Should().HaveCount(16 + 2);
        features.Select(feature => feature.Attributes["objectid"]).Should().OnlyHaveUniqueItems().And.NotContain(-1L);
    }

    [IntegrationTest]
    public async Task GetMvtTile_DenserThanTheFeatureCapWithLowIdsInOneCorner_CoversTheWholeTile()
    {
        await _fixture.ExecuteAsync($"""
            TRUNCATE {_schema}.features;
            TRUNCATE {_schema}.dense_features;
            INSERT INTO {_schema}.features (layer_id, objectid, geometry, attributes)
            SELECT 1, g,
                   CASE WHEN g <= 50000
                        THEN ST_SetSRID(ST_MakePoint(-170 + (g % 200) * 0.01, -80 + (g / 200) * 0.01), 4326)
                        ELSE ST_SetSRID(ST_MakePoint(-170 + ((g - 50000) % 100) * 3.4, -80 + ((g - 50000) / 100) * 1.6), 4326)
                   END,
                   jsonb_build_object()
            FROM generate_series(1, 60000) AS g;
            INSERT INTO {_schema}.dense_features (objectid, geom)
            SELECT objectid, geometry FROM {_schema}.features;
            """);
        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var limits = new TileLimits { MaxTileSize = long.MaxValue, MaxFeaturesPerTile = 50_000 };

        var builtIn = await ExecuteScalarAsync(CreateQueryBuilder().BuildMvtTileQuery(1, 0, 0, 0, query, Options, limits));
        var mapped = await CreateReader().GetMvtTileAsync(1, 0, 0, 0, query, Options, limits);

        foreach (var payload in new[] { builtIn, mapped })
        {
            var features = MvtTileDecoder.Decode(payload!).Layer("layer").Features.ToList();
            features.Should().HaveCount(50_000);
            var outsideTheCorner = features.Count(feature =>
                Convert.ToInt64(feature.Attributes["objectid"], System.Globalization.CultureInfo.InvariantCulture) > 50_000);
            outsideTheCorner.Should().BeGreaterThan(5_000, "the cap keeps features across the whole tile, not only the lowest ids");
        }
    }

    [IntegrationTest]
    public async Task GetMvtTilePooled_PointLayerDenserThanTheThreshold_SamplesOnePointPerCellInOneEncode()
    {
        await InsertDensePointGridAsync();
        var provider = new FixtureConnectionProvider(_fixture.ConnectionString);
        var reader = CreateReader(provider, MetadataV2GeometryType.Point);
        var request = new MvtTileRequest
        {
            LayerId = 1,
            X = 0,
            Y = 0,
            Z = 0,
            Query = new FeatureQuery(),
            TileOptions = Options,
            TileLimits = new TileLimits { MaxTileSize = 512_000, MaxFeaturesPerTile = 50_000 },
        };

        using var first = await reader.GetMvtTilePooledAsync(request);
        using var second = await reader.GetMvtTilePooledAsync(request);

        provider.Opens.Should().Be(4, "each request runs the density probe and one encode, never the full or attribute-free encode");
        first!.EncodingStrategy.Should().Be("point-grid-64");
        MvtTileDecoder.Decode(first.Span.ToArray()).Layer("layer").Features.Should().HaveCountGreaterThan(2_000)
            .And.HaveCountLessThanOrEqualTo(64 * 64);
        first.Span.SequenceEqual(second!.Span).Should().BeTrue("the same data always yields the same tile");
    }

    [IntegrationTheory]
    [InlineData("geometry(PointZ,4326)", "ST_Force3DZ(geom)", MetadataV2FieldType.Geometry)]
    [InlineData("geometry(PointM,4326)", "ST_Force3DM(geom)", MetadataV2FieldType.Geometry)]
    [InlineData("geometry(PointZM,4326)", "ST_Force4D(geom)", MetadataV2FieldType.Geometry)]
    [InlineData("geography(Point,4326)", "geom::geography", MetadataV2FieldType.Geography)]
    [InlineData("geography(PointZ,4326)", "ST_Force3DZ(geom)::geography", MetadataV2FieldType.Geography)]
    public async Task GetMvtTilePooled_DensePointsOfEveryColumnType_AreSampledIntoTheTile(
        string columnType, string conversion, MetadataV2FieldType fieldType)
    {
        await InsertDensePointGridAsync();
        await _fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.dense_features ALTER COLUMN geom TYPE {columnType} USING {conversion};
            ANALYZE {_schema}.dense_features;
            """);
        var reader = CreateReader(geometryType: MetadataV2GeometryType.Point, geometryFieldType: fieldType);

        using var tile = await reader.GetMvtTilePooledAsync(new MvtTileRequest
        {
            LayerId = 1,
            X = 0,
            Y = 0,
            Z = 0,
            Query = new FeatureQuery(),
            TileOptions = Options,
            TileLimits = new TileLimits { MaxTileSize = 512_000, MaxFeaturesPerTile = 50_000 },
        });

        tile!.EncodingStrategy.Should().Be("point-grid-64");
        TileObjectIds(tile).Should().HaveCountGreaterThan(1_500).And.HaveCountLessThanOrEqualTo(64 * 64).And.OnlyHaveUniqueItems();
    }

    [IntegrationTest]
    public async Task GetMvtTilePooled_StatisticsShowADensePointTile_SamplesWithoutCountingRows()
    {
        var remaining = await InsertPointsThenDeleteAllButTenAfterAnalyzeAsync();

        using var tile = await ReadStalePointTileAsync(new FeatureQuery());

        tile!.EncodingStrategy.Should().Be("point-grid-64", "only the statistics, not the ten remaining rows, call this tile dense");
        TileObjectIds(tile).Should().Equal(remaining, "each remaining point lies in its own sample cell, so none is dropped");
    }

    [IntegrationTest]
    public async Task GetMvtTilePooled_FilteredReadOfAStatisticallyDenseTile_CountsRowsAndEncodesInFull()
    {
        var remaining = await InsertPointsThenDeleteAllButTenAfterAnalyzeAsync();

        using var tile = await ReadStalePointTileAsync(new FeatureQuery { ObjectIds = ImmutableArray.Create(remaining) });

        tile!.EncodingStrategy.Should().Be("full", "table statistics say nothing about a filtered read");
        TileObjectIds(tile).Should().Equal(remaining);
    }

    // The statistics describe 40,000 points; all but ten points far apart are then deleted without a fresh ANALYZE.
    private async Task<long[]> InsertPointsThenDeleteAllButTenAfterAnalyzeAsync()
    {
        await _fixture.ExecuteAsync($"""
            TRUNCATE {_schema}.dense_features;
            ALTER TABLE {_schema}.dense_features ALTER COLUMN geom TYPE geometry(Point,4326);
            ALTER TABLE {_schema}.dense_features SET (autovacuum_enabled = false);
            INSERT INTO {_schema}.dense_features (objectid, geom, name)
            SELECT g, ST_SetSRID(ST_MakePoint(-170 + (g % 200) * 1.7, -80 + (g / 200) * 0.8), 4326), 'point-' || g::text
            FROM generate_series(0, 39999) AS g;
            CREATE INDEX ON {_schema}.dense_features USING gist (geom);
            ANALYZE {_schema}.dense_features;
            DELETE FROM {_schema}.dense_features WHERE objectid % 4001 <> 0;
            """);
        return Enumerable.Range(0, 40_000).Where(id => id % 4001 == 0).Select(id => (long)id).ToArray();
    }

    private Task<PooledTileData?> ReadStalePointTileAsync(FeatureQuery query)
        => CreateReader(new FixtureConnectionProvider(_fixture.ConnectionString), MetadataV2GeometryType.Point)
            .GetMvtTilePooledAsync(new MvtTileRequest
            {
                LayerId = 1,
                X = 0,
                Y = 0,
                Z = 0,
                Query = query,
                TileOptions = Options,
                TileLimits = new TileLimits { MaxTileSize = 512_000, MaxFeaturesPerTile = 50_000 },
            });

    private static IEnumerable<long> TileObjectIds(PooledTileData tile)
        => MvtTileDecoder.Decode(tile.Span.ToArray()).Layer("layer").Features
            .Select(feature => Convert.ToInt64(feature.Attributes["objectid"], System.Globalization.CultureInfo.InvariantCulture))
            .Order();

    [IntegrationTest]
    public async Task BuildMvtTileQuery_ManagedPointLayerDenserThanTheThreshold_ProbesThenSamplesOnePointPerCell()
    {
        await InsertDensePointGridAsync();
        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var builder = CreateQueryBuilder();

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        var density = builder.BuildMvtPointDensityQuery(1, (0, 0, 0), query, Options, CoreGeometryStorageType.Geometry, null);
        await using var count = new NpgsqlCommand(density.Sql, connection);
        foreach (var parameter in density.WhereParameters)
        {
            count.Parameters.AddWithValue(parameter);
        }

        (await count.ExecuteScalarAsync()).Should().Be((long)MvtTileBudgetStep.DensePointThreshold + 1);

        var sampled = await ExecuteScalarAsync(builder.BuildMvtTileQuery(
            1, 0, 0, 0, query, Options, new TileLimits { MaxFeaturesPerTile = 50_000 },
            CoreGeometryStorageType.Geometry, null, MvtTileBudgetStep.DensePoint));
        MvtTileDecoder.Decode(sampled!).Layer("layer").Features.Should().HaveCountGreaterThan(2_000)
            .And.HaveCountLessThanOrEqualTo(64 * 64);
    }

    private Task InsertDensePointGridAsync()
        => _fixture.ExecuteAsync($"""
            TRUNCATE {_schema}.features;
            TRUNCATE {_schema}.dense_features;
            ALTER TABLE {_schema}.dense_features ALTER COLUMN geom TYPE geometry(Point,4326);
            INSERT INTO {_schema}.dense_features (objectid, geom, name)
            SELECT g, ST_SetSRID(ST_MakePoint(-170 + (g % 200) * 1.7, -80 + (g / 200) * 1.5), 4326), 'point-' || g::text
            FROM generate_series(0, 19999) AS g;
            INSERT INTO {_schema}.features (layer_id, objectid, geometry, attributes)
            SELECT 1, objectid, geom, jsonb_build_object('name', name) FROM {_schema}.dense_features;
            CREATE INDEX ON {_schema}.dense_features USING gist (geom);
            CREATE INDEX ON {_schema}.features USING gist (geometry);
            ANALYZE {_schema}.dense_features;
            ANALYZE {_schema}.features;
            """);

    // The ids a tile keeps under a feature cap, in the order the tile query thins them.
    private async Task<long[]> ThinnedTileIdsAsync(int configuredLimit)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT objectid FROM {_schema}.features WHERE layer_id = 1 ORDER BY hashint8(objectid), objectid LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("limit", configuredLimit > 0 ? configuredLimit : int.MaxValue);
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return [.. ids];
    }

    private async Task InsertAttributeHeavyFeaturesAsync()
    {
        await _fixture.ExecuteAsync($"""
            INSERT INTO {_schema}.features (layer_id, objectid, geometry, attributes)
            SELECT 1, 2000 + g,
                ST_SetSRID(ST_MakePoint(-120 + g * 0.001, 35), 4326),
                jsonb_build_object('payload', repeat('x', 1024) || g::text)
            FROM generate_series(1, 5000) g;
            INSERT INTO {_schema}.dense_features (objectid, geom, payload)
            SELECT objectid, geometry, attributes->>'payload'
            FROM {_schema}.features WHERE objectid > 2000;
            """);
    }

    [IntegrationTest]
    public async Task EncodeGeometry_SimplificationMovesLineOutsideTile_RetainsOriginalIdentity()
    {
        const string original = "ST_GeomFromText('LINESTRING(-1 1,1 2,-1 3)')";
        const string simplified = $"ST_SimplifyPreserveTopology({original}, 100)";
        const string envelope = "ST_MakeEnvelope(0,0,100,100)";
        var encoded = MvtTileBudget.EncodeGeometry(simplified, original, new(envelope, "4096", "0"));
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var check = new NpgsqlCommand($"SELECT ST_AsMVTGeom({simplified}, {envelope}, 4096, 0) IS NULL", connection);
        (await check.ExecuteScalarAsync()).Should().Be(true, "PostGIS returns NULL when the simplified line misses the clip");
        await using var command = new NpgsqlCommand($"SELECT ST_AsMVT(tile, 'layer', 4096, 'geom') FROM (SELECT 42::bigint AS objectid, {encoded} AS geom) tile", connection);
        var payload = (byte[])(await command.ExecuteScalarAsync())!;
        var feature = MvtTileDecoder.Decode(payload).Layer("layer").Features.Should().ContainSingle().Subject;
        Convert.ToInt64(feature.Attributes["objectid"], System.Globalization.CultureInfo.InvariantCulture).Should().Be(42);
        feature.GeometryType.Should().Be(MvtGeometryType.LineString);
        feature.Points.Count().Should().BeGreaterOrEqualTo(2);
    }

    [IntegrationTest]
    public async Task EncodeGeometry_SimplificationCreatesVisibleChord_DoesNotAddIdentity()
    {
        const string original = "ST_GeomFromText('LINESTRING(-1 1,-1 101,101 101,101 1)')";
        const string simplified = $"ST_SimplifyPreserveTopology({original}, 101)";
        const string envelope = "ST_MakeEnvelope(0,0,100,100)";
        var encoded = MvtTileBudget.EncodeGeometry(simplified, original, new(envelope, "4096", "0"));
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var check = new NpgsqlCommand($"SELECT ST_AsMVTGeom({original}, {envelope}, 4096, 0) IS NULL AND ST_AsMVTGeom({simplified}, {envelope}, 4096, 0) IS NOT NULL", connection);
        (await check.ExecuteScalarAsync()).Should().Be(true, "simplification can draw a chord across a tile the original line misses");
        await using var command = new NpgsqlCommand($"SELECT {encoded} IS NULL", connection);
        (await command.ExecuteScalarAsync()).Should().Be(true);
    }

    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(128)]
    public async Task GetMvtTile_InsufficientBudget_RefusesInsteadOfReturningSubset(int maxBytes)
    {
        var query = new FeatureQuery { SpatialReferenceSrid = 4326 };
        var options = Options;
        var limits = new TileLimits { MaxTileSize = maxBytes, MaxFeaturesPerTile = 0 };
        var builder = CreateQueryBuilder();

        await Assert.ThrowsAsync<TileSizeLimitExceededException>(() =>
            MvtTileBudgetFitter.ReadAsync(
                limits.MaxTileSize,
                step => builder.BuildMvtTileQuery(
                    1, 0, 0, 0, query, options, limits, CoreGeometryStorageType.Geometry, null, step),
                ReadManagedAsync,
                CancellationToken.None));

        await Assert.ThrowsAsync<TileSizeLimitExceededException>(() =>
            CreateReader().GetMvtTileAsync(1, 0, 0, 0, query, options, limits));
    }

    [IntegrationTest]
    public async Task GetMvtTile_OverBudgetPointColumn_TriesPointThinningBeforeRefusing()
    {
        await _fixture.ExecuteAsync($"""
            DELETE FROM {_schema}.dense_features WHERE ST_GeometryType(geom) <> 'ST_Point';
            ALTER TABLE {_schema}.dense_features ALTER COLUMN geom TYPE geometry(Point,4326);
            """);
        await AssertPointLayerRefusalAsync(expectedReads: 8);
    }

    [IntegrationTest]
    public Task GetMvtTile_OverBudgetGenericColumnPublishedAsPoint_TriesEveryEncode()
        => AssertPointLayerRefusalAsync(expectedReads: 8);

    private async Task AssertPointLayerRefusalAsync(int expectedReads)
    {
        var provider = new FixtureConnectionProvider(_fixture.ConnectionString);
        var reader = CreateReader(provider, MetadataV2GeometryType.Point);
        var refusal = await Assert.ThrowsAsync<TileSizeLimitExceededException>(() =>
            reader.GetMvtTileAsync(1, 0, 0, 0, new FeatureQuery { OutputSrid = 4326 }, Options,
                new TileLimits { MaxTileSize = 1, MaxFeaturesPerTile = 1000 }));
        refusal.EncodedBytes.Should().BeGreaterThan(1);
        provider.Opens.Should().Be(expectedReads, "the point-density probe, full encode, attribute-free encode, and five thinning passes run before refusal");
    }

    private static void AssertWithinBudget(byte[]? payload)
    {
        payload.Should().NotBeNull();
        payload!.Length.Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(Budget);
        var tile = MvtTileDecoder.Decode(payload);
        tile.FeatureCount.Should().BeGreaterThan(0);
        tile.Layer("layer").Features.Should().Contain(
            feature => feature.GeometryType == MvtGeometryType.Polygon,
            "a polygon that survived generalization is what proves the ring stays valid");
        foreach (var feature in tile.Layer("layer").Features)
        {
            switch (feature.GeometryType)
            {
                case MvtGeometryType.Point:
                    feature.Points.Should().NotBeEmpty();
                    break;
                case MvtGeometryType.LineString:
                    feature.Points.Count().Should().BeGreaterOrEqualTo(2);
                    break;
                case MvtGeometryType.Polygon:
                    feature.Rings.Should().NotBeEmpty();
                    foreach (var ring in feature.Rings)
                    {
                        ring.Count.Should().BeGreaterOrEqualTo(4);
                        ring[0].Should().Be(ring[^1]);
                        TwiceArea(ring).Should().NotBe(0);
                    }

                    break;
            }
        }
    }

    private static long TwiceArea(IReadOnlyList<MvtPoint> ring)
    {
        long area = 0;
        for (var i = 0; i < ring.Count - 1; i++)
        {
            area += (ring[i].X * ring[i + 1].Y) - (ring[i + 1].X * ring[i].Y);
        }

        return area;
    }

    private async Task<byte[]?> ExecuteScalarAsync(ParameterizedQuery query)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(query.Sql, connection);
        foreach (var parameter in query.WhereParameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        return await command.ExecuteScalarAsync() as byte[];
    }

    private async Task<byte[]?> ReadManagedAsync(ParameterizedQuery query, long maxTileSize, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(query.Sql, connection);
        foreach (var parameter in query.WhereParameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        return await PostgresMvtReader.ReadAsync(command, maxTileSize, cancellationToken);
    }

    private FeatureQueryBuilder CreateQueryBuilder()
    {
        var pool = new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        return new FeatureQueryBuilder(pool, new GeometryProcessor(), _schema);
    }

    private PostgresStorageMappedFeatureReader CreateReader(
        FixtureConnectionProvider? provider = null,
        MetadataV2GeometryType geometryType = MetadataV2GeometryType.Polygon,
        MetadataV2FieldType geometryFieldType = MetadataV2FieldType.Geometry)
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-dense", Name = "Dense" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = geometryType,
                PrimaryGeometryField = "geom",
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "geom", Type = geometryFieldType, Nullable = true, SemanticRoles = ["geometry.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "payload", Type = MetadataV2FieldType.String },
            ],
        };

        var mapping = new FeatureStorageMapping(
            TableName: "dense_features",
            SchemaName: _schema,
            PrimaryKeyColumn: "objectid",
            GeometryColumn: "geom",
            StorageSrid: 4326, AttributesColumn: null, ProviderOptions: null);

        return new PostgresStorageMappedFeatureReader(
            provider ?? new FixtureConnectionProvider(_fixture.ConnectionString), DictionaryPool, resource, mapping,
            connection: null,
            connectionEncryptionService: null,
            readSecurity: new(null, null, null, null));
    }

    private sealed class FixtureConnectionProvider : IAdoNetDatabaseConnectionProvider
    {
        private readonly string _connectionString;

        public FixtureConnectionProvider(string connectionString) => _connectionString = connectionString;

        public int Opens { get; private set; }

        public string GetConnectionString() => _connectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            Opens++;
            var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = (NpgsqlConnection)await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
            return (connection, transaction);
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }
}
