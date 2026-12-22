// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using System.Diagnostics;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class PostgresFirstPageCountIntegrationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private string _schema = null!;
    private readonly IAdoNetDatabaseConnectionProvider _provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
    private readonly IRowLevelSecurityFilterSource _rows = Substitute.For<IRowLevelSecurityFilterSource>();
    private readonly IFieldMaskSource _masks = Substitute.For<IFieldMaskSource>();

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresFirstPageCountIntegrationTests));
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.points (id bigint PRIMARY KEY, geom geometry(Point,4326), tenant text, secret text);
            INSERT INTO {{_schema}}.points VALUES
                (1, ST_SetSRID(ST_MakePoint(0,0),4326), 'a', 'one'),
                (2, ST_SetSRID(ST_MakePoint(1,1),4326), 'a', 'two'),
                (3, ST_SetSRID(ST_MakePoint(2,2),4326), 'b', 'three'),
                (4, ST_SetSRID(ST_MakePoint(3,3),4326), 'b', 'four');
            """);
        _provider.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(async call =>
            (DbConnection)await fixture.DataSource.OpenConnectionAsync(call.Arg<CancellationToken>()));
        _rows.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns((SqlFragment?)null);
        _masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task QueryAsync_ShortFirstPage_ReturnsExactTotalWithOneDatabaseRead(int? offset)
    {
        using var observer = ObserveSelectCommands();
        var result = await CreateReader().QueryAsync(1, new FeatureQuery { Limit = 10, Offset = offset });

        result.TotalCount.Should().Be(4);
        result.Items.Select(feature => feature.Id).Should().Equal(1L, 2L, 3L, 4L);
        result.Items.Should().OnlyContain(feature => feature.Geometry != null);
        result.HasMoreResults.Should().BeFalse();
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        observer.Count.Should().Be(1);
    }

    [IntegrationTest]
    public async Task QueryAsync_ShortSpatialPage_PreservesBoundaryAndSecurityWithOneDatabaseRead()
    {
        RestrictToTenantA();
        _masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret"));
        var query = new FeatureQuery { Limit = 100, SpatialFilter = TenantViewport() };

        using var observer = ObserveSelectCommands();
        var result = await CreateReader().QueryAsync(1, query);

        result.TotalCount.Should().Be(2);
        result.Items.Select(feature => feature.Id).Should().Equal(1L, 2L);
        result.Items.Should().OnlyContain(feature => !feature.Attributes.ContainsKey("secret"));
        result.HasMoreResults.Should().BeFalse();
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        observer.Count.Should().Be(1);
        await _rows.Received(1).ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
        await _masks.Received(1).ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTheory]
    [InlineData(2, 0, 2, true)]
    [InlineData(4, 0, 4, false)]
    [InlineData(10, 1, 3, false)]
    [InlineData(10, 20, 0, false)]
    [InlineData(0, 0, 0, true)]
    [InlineData(null, 0, 4, false)]
    public async Task QueryAsync_PageCannotProveTotal_RetainsExactCount(
        int? limit, int offset, int expectedItems, bool hasMore)
    {
        using var observer = ObserveSelectCommands();
        var result = await CreateReader().QueryAsync(1, new FeatureQuery { Limit = limit, Offset = offset });

        result.TotalCount.Should().Be(4);
        result.Items.Should().HaveCount(expectedItems);
        result.HasMoreResults.Should().Be(hasMore);
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        observer.Count.Should().Be(expectedItems == 0 ? 1 : 2);
    }

    [IntegrationTest]
    public async Task QueryAsync_EmptyFirstPage_ReturnsZeroWithOneDatabaseRead()
    {
        using var observer = ObserveSelectCommands();
        var result = await CreateReader().QueryAsync(1, new FeatureQuery { Limit = 100, Where = "id = 999" });

        result.TotalCount.Should().Be(0);
        result.Items.Should().BeEmpty();
        result.HasMoreResults.Should().BeFalse();
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        observer.Count.Should().Be(1);
    }

    [IntegrationTheory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(10, 2)]
    [InlineData(10, 2_000_000)]
    public async Task QueryAsync_CountProvesEmptyPage_SkipsPageRead(int limit, int offset)
    {
        RestrictToTenantA();
        using var observer = ObserveSelectCommands();

        var result = await CreateReader().QueryAsync(1, new FeatureQuery { Limit = limit, Offset = offset });

        result.TotalCount.Should().Be(2);
        result.Items.Should().BeEmpty();
        result.HasMoreResults.Should().Be(offset < 2);
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        observer.Count.Should().Be(1);
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(6)]
    public async Task QueryAsync_FullFirstPageWithConcurrentWrites_PreservesPageAndReconcilesTotal(int laterCount)
    {
        using var observer = ObserveSelectCommands(onFirstCommandStopped: () =>
        {
            // The page has been materialized. Commit another writer's changes
            // before the count command runs on the shared connection, without timing-dependent sleeps.
            fixture.ExecuteAsync($$"""
                DELETE FROM {{_schema}}.points;
                INSERT INTO {{_schema}}.points
                SELECT id, ST_SetSRID(ST_MakePoint(id,id),4326), 'a', 'replacement'
                FROM generate_series(1, {{laterCount}}) AS id;
                """).GetAwaiter().GetResult();
        });

        var result = await CreateReader().QueryAsync(1, new FeatureQuery { Limit = 2 });

        result.Items.Select(feature => feature.Id).Should().Equal(1L, 2L);
        result.Items.Select(feature => feature.Attributes["secret"]).Should().Equal("one", "two");
        result.TotalCount.Should().Be(Math.Max(2, laterCount));
        result.HasMoreResults.Should().Be(laterCount > 2);
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        observer.Count.Should().Be(2);
    }

    [IntegrationTheory]
    [InlineData(1, 2, 3)]
    [InlineData(2, 3, 4)]
    [InlineData(3, 3, 5)]
    public async Task QueryAsync_LaterPageGrowsAfterCount_ReconcilesAuthorizedTotal(
        int inserted, int expectedRows, int expectedTotal)
    {
        RestrictToTenantA();
        using var observer = ObserveSelectCommands(onFirstCommandStopped: () =>
        {
            // Commit after the count sees two authorized rows and before the page SELECT.
            fixture.ExecuteAsync($$"""
                INSERT INTO {{_schema}}.points (id, tenant)
                SELECT id + 4, 'a' FROM generate_series(1, {{inserted}}) AS id;
                """).GetAwaiter().GetResult();
        });

        var result = await CreateReader().QueryAsync(1, new FeatureQuery { Offset = 1, Limit = 3 });

        result.Items.Should().HaveCount(expectedRows).And.OnlyContain(row => Equals(row.Attributes["tenant"], "a"));
        result.TotalCount.Should().Be(expectedTotal);
        result.HasMoreResults.Should().Be(expectedTotal > 1 + expectedRows);
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        await _rows.Received(1).ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
        observer.Count.Should().Be(expectedTotal > 1 + expectedRows ? 3 : 2);
    }

    [IntegrationTheory]
    [InlineData(5, 2)]
    [InlineData(6, 3)]
    public async Task QueryAsync_FullSpatialPageAfterCount_DetectsDeletedLastMatch(int deletedId, int expectedTotal)
    {
        RestrictToTenantA();
        await fixture.ExecuteAsync($$"""
            INSERT INTO {{_schema}}.points (id, geom, tenant) VALUES
                (5, ST_SetSRID(ST_MakePoint(2,2),4326), 'a'),
                (6, ST_SetSRID(ST_MakePoint(3,3),4326), 'a');
            """);
        using var observer = ObserveSelectCommands(onFirstCommandStopped: () =>
            fixture.ExecuteAsync($"DELETE FROM {_schema}.points WHERE id = {deletedId}").GetAwaiter().GetResult());
        var pool = CreateObservedPool();
        var query = new FeatureQuery { Offset = 1, Limit = 1, SpatialFilter = TenantViewport() };

        var result = await CreateReader(pool).QueryAsync(1, query);

        result.Items.Select(row => row.Id).Should().Equal(2L);
        result.TotalCount.Should().Be(expectedTotal);
        result.HasMoreResults.Should().Be(expectedTotal > 2);
        observer.Count.Should().Be(2);
        pool.Received(1).Get();
    }

    [IntegrationTheory]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    public async Task QueryAsync_OffsetProbe_DoesNotTransformUnservedGeometry(int matchesAtCount, int expectedReads)
    {
        RestrictToTenantA();
        await fixture.ExecuteAsync($"ALTER TABLE {_schema}.points ALTER COLUMN geom TYPE geometry");
        var insert = $"INSERT INTO {_schema}.points (id, geom, tenant) VALUES (5, ST_MakePoint(1,1), 'a')";
        if (matchesAtCount == 3)
        {
            await fixture.ExecuteAsync(insert);
        }

        using var observer = ObserveSelectCommands(onFirstCommandStopped: matchesAtCount == 2
            ? () => fixture.ExecuteAsync(insert).GetAwaiter().GetResult()
            : null);
        var query = new FeatureQuery { Offset = 1, Limit = 1, OutputSrid = 32631 };

        var result = await CreateReader().QueryAsync(1, query);

        result.Items.Select(row => row.Id).Should().Equal(2L);
        new WKBReader().Read(result.Items[0].Geometry!).Coordinate.X.Should().BeApproximately(277438, 1);
        result.TotalCount.Should().Be(3);
        result.HasMoreResults.Should().BeTrue();
        observer.Count.Should().Be(expectedReads);
    }

    [IntegrationTest]
    public async Task QueryAsync_OffsetProbe_PreservesDistanceWithDescendingOrder()
    {
        var query = new FeatureQuery
        {
            Offset = 1,
            Limit = 1,
            OrderBy = [new OrderByClause("id", ascending: false)],
            SpatialFilter = TenantViewport() with { ReturnDistance = true },
            ExcludeGeometry = true
        };

        var result = await CreateReader().QueryAsync(1, query);

        result.Items.Select(row => row.Id).Should().Equal(2L);
        result.Items[0].Geometry.Should().BeNull();
        result.Items[0].Attributes["distance"].Should().Be(0d);
        result.TotalCount.Should().Be(3);
        result.HasMoreResults.Should().BeTrue();
    }

    [IntegrationTest]
    public async Task QueryAsync_OffsetProbe_DoesNotConvertUnservedJsonToJsonb()
    {
        RestrictToTenantA();
        await fixture.ExecuteAsync($$"""
            ALTER TABLE {{_schema}}.points ALTER COLUMN secret TYPE json USING to_json(secret);
            UPDATE {{_schema}}.points SET tenant = 'a', secret = '1e1000000'::json WHERE id = 3;
            """);
        using var observer = ObserveSelectCommands();
        var query = new FeatureQuery { Offset = 1, Limit = 1, ExcludeGeometry = true };

        var result = await CreateReader().QueryAsync(1, query);

        result.Items.Select(row => row.Id).Should().Equal(2L);
        result.Items[0].Attributes["secret"].Should().Be("two");
        result.TotalCount.Should().Be(3);
        result.HasMoreResults.Should().BeTrue();
        observer.Count.Should().Be(2);
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task QueryAsync_FullFinalSpatialPageAfterInserts_ProbesOnlyAuthorizedMatches(int inserted)
    {
        RestrictToTenantA();
        _masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret"));
        using var observer = ObserveSelectCommands(onFirstCommandStopped: () => fixture.ExecuteAsync($$"""
            INSERT INTO {{_schema}}.points (id, geom, tenant) VALUES
                (5, ST_SetSRID(ST_MakePoint(1,1),4326), 'b'),
                (6, ST_SetSRID(ST_MakePoint(3,3),4326), 'a');
            INSERT INTO {{_schema}}.points (id, geom, tenant)
            SELECT id + 6, ST_SetSRID(ST_MakePoint(2,2),4326), 'a' FROM generate_series(1, {{inserted}}) AS id;
            """).GetAwaiter().GetResult());
        var query = new FeatureQuery { Offset = 1, Limit = 1, SpatialFilter = TenantViewport() };
        var pool = CreateObservedPool();

        var result = await CreateReader(pool).QueryAsync(1, query);

        result.Items.Select(row => row.Id).Should().Equal(2L);
        result.Items[0].Attributes.Should().NotContainKey("secret");
        result.TotalCount.Should().Be(2 + inserted);
        result.HasMoreResults.Should().Be(inserted > 0);
        observer.Count.Should().Be(inserted > 0 ? 3 : 2);
        pool.Received(1).Get();
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        await _rows.Received(1).ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task QueryAsync_LaterPageDisappearsAfterCount_RechecksAuthorizedTotal(int remaining)
    {
        RestrictToTenantA();
        using var observer = ObserveSelectCommands(onFirstCommandStopped: () =>
        {
            fixture.ExecuteAsync($$"""
                DELETE FROM {{_schema}}.points WHERE tenant = 'a' AND id > {{remaining}};
                """).GetAwaiter().GetResult();
        });

        var result = await CreateReader().QueryAsync(1, new FeatureQuery { Offset = 1, Limit = 3 });

        result.Items.Should().BeEmpty();
        result.TotalCount.Should().Be(remaining);
        result.HasMoreResults.Should().BeFalse();
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        await _rows.Received(1).ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
        observer.Count.Should().Be(3);
    }

    private static SpatialFilter TenantViewport() => new()
    {
        Geometry = new WKTReader().Read("POLYGON((0 0,0 2,2 2,2 0,0 0))").AsBinary(),
        Srid = 4326,
        SpatialRelationship = SpatialRelationship.Intersects
    };

    private void RestrictToTenantA() =>
        _rows.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new SqlFragment("\"tenant\" = @p0", ["a"]));

    [IntegrationTest]
    public async Task QueryAsync_OffsetPageFilteredOutByPolicy_ReportsExactZeroWithOneRead()
    {
        RestrictToTenantA();
        using var observer = ObserveSelectCommands();
        var reader = CreateReader();
        var query = new FeatureQuery { Limit = 10, Offset = 1, Where = "id > 2" };

        var result = await reader.QueryAsync(1, query);

        result.TotalCount.Should().Be(0);
        result.Items.Should().BeEmpty();
        result.HasMoreResults.Should().BeFalse();
        reader.ReturnsExactEmptyPageTotal(query).Should().BeTrue();
        reader.ReturnsExactEmptyPageTotal(query with { IncludeReadStateToken = true }).Should().BeFalse();
        observer.Count.Should().Be(1);
        await _rows.Received(1).ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTheory]
    [InlineData(0, 100)]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    public async Task QueryAsync_NearestNeighbors_RetainsNearestCountWithoutAnExtraRead(int offset, int limit)
    {
        using var observer = ObserveSelectCommands();
        var pool = CreateObservedPool();
        var reader = CreateReader(pool);
        var query = new FeatureQuery
        {
            Offset = offset,
            Limit = limit,
            SpatialFilter = new SpatialFilter
            {
                Geometry = new WKTReader().Read("POINT(0 0)").AsBinary(),
                Srid = 4326,
                SpatialRelationship = SpatialRelationship.NearestNeighbor,
                NearestCount = 2
            }
        };
        var result = await reader.QueryAsync(1, query);

        reader.ReturnsExactEmptyPageTotal(query with { Offset = 1 }).Should().BeFalse();
        result.TotalCount.Should().Be(result.Items.Length);
        result.Items.Select(feature => feature.Id).Should().Equal(new long[] { 1, 2 }.Skip(offset).Take(limit));
        result.HasMoreResults.Should().Be(offset + limit < 2);
        pool.Received(result.Items.Length).Get();
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        observer.Count.Should().Be(1);
    }

    [IntegrationTest]
    public async Task QueryAsync_DistinctPage_CountsProjectedTuples()
    {
        using var observer = ObserveSelectCommands();
        var result = await CreateReader().QueryAsync(1,
            new FeatureQuery { Limit = 100, Distinct = true, OutFields = ["tenant"] });

        // The count is of the projected tuples, not the four matching source rows.
        // Keep the distinct count query outside short-first-page source-count reuse.
        result.TotalCount.Should().Be(2);
        result.Items.Select(feature => feature.Attributes["tenant"]).Should().BeEquivalentTo(new[] { "a", "b" });
        result.HasMoreResults.Should().BeFalse();
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        observer.Count.Should().Be(2);
    }

    private SelectCommandObserver ObserveSelectCommands(Action? onFirstCommandStopped = null)
        => new(_schema, onFirstCommandStopped);

    private static ObjectPool<Dictionary<string, object?>> CreateObservedPool()
    {
        var pool = Substitute.For<ObjectPool<Dictionary<string, object?>>>();
        pool.Get().Returns(_ => new Dictionary<string, object?>());
        return pool;
    }

    private PostgresStorageMappedFeatureReader CreateReader(ObjectPool<Dictionary<string, object?>>? pool = null) => new(
        _provider,
        pool ?? new DefaultObjectPoolProvider().Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>()),
        new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "first-page", Name = "points" },
            Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Point },
            SchemaFields =
            [
                new() { Name = "id", Type = MetadataV2FieldType.BigInteger },
                new() { Name = "tenant", Type = MetadataV2FieldType.String },
                new() { Name = "secret", Type = MetadataV2FieldType.String }
            ]
        },
        new FeatureStorageMapping("points", SchemaName: _schema, PrimaryKeyColumn: "id", GeometryColumn: "geom", StorageSrid: 4326),
        connection: null, connectionEncryptionService: null, rlsFilterSource: _rows, fieldMaskSource: _masks);

    private sealed class SelectCommandObserver : IDisposable
    {
        private readonly string _schema;
        private readonly Action? _onFirstCommandStopped;
        private readonly ActivityListener _listener;
        private int _count;

        public SelectCommandObserver(string schema, Action? onFirstCommandStopped)
        {
            _schema = schema;
            _onFirstCommandStopped = onFirstCommandStopped;
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = OnActivityStopped,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public int Count => Volatile.Read(ref _count);

        public void Dispose() => _listener.Dispose();

        private void OnActivityStopped(Activity activity)
        {
            if (activity.GetTagItem("db.query.text") is not string text ||
                !text.Contains(_schema, StringComparison.Ordinal) ||
                !text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (Interlocked.Increment(ref _count) == 1)
            {
                _onFirstCommandStopped?.Invoke();
            }
        }
    }
}
