// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using Fixture = Honua.Db.Postgres.Tests.Features.FeatureStore.Postgres16NearestNeighborFixture;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed class NearestNeighborIndexTests(Fixture fixture) : IClassFixture<Fixture>
{
    private static readonly MetadataV2Object Wells = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Name = "wells" },
        SchemaFields =
        [
            new() { Name = "id", Type = MetadataV2FieldType.BigInteger },
            new() { Name = "name", Type = MetadataV2FieldType.String }
        ]
    };

    private static readonly FeatureQuery FirstPage = new()
    {
        SpatialReferenceSrid = Fixture.Srid,
        Limit = 7,
        SpatialFilter = NearestToOrigin(returnDistance: false)
    };

    public enum Reads
    {
        ManagedFeatures,
        ManagedObjectIds,
        ManagedGeobuf,
        MappedFeatures,
        MappedObjectIds,
        MappedGeobuf
    }

    [IntegrationTheory]
    [InlineData(Reads.ManagedFeatures, "idx_features_geometry")]
    [InlineData(Reads.ManagedObjectIds, "idx_features_geometry")]
    [InlineData(Reads.ManagedGeobuf, "idx_features_geometry")]
    [InlineData(Reads.MappedFeatures, "idx_wells_geom")]
    [InlineData(Reads.MappedObjectIds, "idx_wells_geom")]
    [InlineData(Reads.MappedGeobuf, "idx_wells_geom")]
    public async Task NearestRows_OnPostgres16_AreFoundByTheSpatialIndex(Reads read, string index)
    {
        (await fixture.ReadAsync<string>("SHOW server_version_num")).Should().StartWith("16");
        var before = await CountIndexScansAsync(index);

        await ReadIdsAsync(read, FirstPage with { Offset = 3 });

        (await CountIndexScansAsync(index)).Should().Be(before + 1);
    }

    [IntegrationTheory]
    [InlineData(Reads.ManagedFeatures)]
    [InlineData(Reads.ManagedObjectIds)]
    [InlineData(Reads.MappedFeatures)]
    [InlineData(Reads.MappedObjectIds)]
    public async Task NearestRows_PagesOfEqualDistances_FollowTheKey(Reads read)
    {
        var expected = await fixture.ReadAsync<long[]>($"""
            SELECT array_agg(id) FROM (SELECT id FROM public.wells
            ORDER BY geom <-> ST_SetSRID(ST_MakePoint({Fixture.OriginX}, {Fixture.OriginY}), {Fixture.Srid}), id LIMIT 40) nearest
            """);
        var paged = new List<long>();
        for (var offset = 0; offset < 40; offset += FirstPage.Limit!.Value)
        {
            paged.AddRange(await ReadIdsAsync(read, FirstPage with { Offset = offset }));
        }

        paged.Should().Equal(expected);
    }

    [IntegrationTheory]
    [InlineData(Reads.ManagedFeatures)]
    [InlineData(Reads.MappedFeatures)]
    public async Task NearestRows_Filtered_KeepTheirCountAndDistances(Reads read)
    {
        var features = await ReadFeaturesAsync(read, FirstPage with
        {
            Limit = null,
            ObjectIds = [100_000, 99_990, 99_980],
            SpatialFilter = NearestToOrigin(returnDistance: true)
        });

        features.Select(feature => feature.Id).Should().Equal(100_000, 99_990, 99_980);
        features.Select(feature => Convert.ToDouble(feature.Attributes["distance"], System.Globalization.CultureInfo.InvariantCulture))
            .Should().BeInAscendingOrder().And.ContainInOrder(0d);
    }

    private static SpatialFilter NearestToOrigin(bool returnDistance)
        => SpatialFilter.CreateKnnFilter(
            new WKBWriter().Write(new Point(Fixture.OriginX, Fixture.OriginY)), count: 40, returnDistance, srid: Fixture.Srid);

    // The single pooled connection hands over its own counters, so no read races with their collection.
    private async Task<long> CountIndexScansAsync(string index)
    {
        await fixture.ReadAsync<object>("SELECT pg_stat_force_next_flush()");
        return await fixture.ReadAsync<long>($"SELECT idx_scan FROM pg_stat_user_indexes WHERE indexrelname = '{index}'");
    }

    private async Task<IEnumerable<long>> ReadIdsAsync(Reads read, FeatureQuery query)
    {
        var (builder, store) = CreateManagedStore();
        switch (read)
        {
            case Reads.ManagedObjectIds:
                return await store.ExecuteSelectObjectIdsQueryAsync(
                    builder.BuildObjectIdsQuery(Fixture.LayerId, query), query, Fixture.LayerId, CancellationToken.None);
            case Reads.MappedObjectIds:
                return await CreateMappedReader().QueryObjectIdsAsync(Fixture.LayerId, query);
            case Reads.ManagedGeobuf:
                (await store.ExecuteSelectGeobufQueryAsync(
                    builder.BuildSelectGeobufQuery(Wells, Fixture.LayerId, query), query, Fixture.LayerId, CancellationToken.None))
                    .Should().NotBeNullOrEmpty();
                return [];
            case Reads.MappedGeobuf:
                (await CreateMappedReader().QueryGeobufAsync(Fixture.LayerId, query)).Should().NotBeNullOrEmpty();
                return [];
            default:
                return (await ReadFeaturesAsync(read, query)).Select(feature => feature.Id);
        }
    }

    private async Task<IReadOnlyList<Feature>> ReadFeaturesAsync(Reads read, FeatureQuery query)
    {
        if (read == Reads.MappedFeatures)
        {
            return (await CreateMappedReader().QueryPageAsync(Fixture.LayerId, query)).Items;
        }

        var (builder, store) = CreateManagedStore();
        return await store.ExecuteSelectQueryAsync(
            builder.BuildSelectQuery(Fixture.LayerId, query), query, Fixture.LayerId, CancellationToken.None);
    }

    private PostgresStorageMappedFeatureReader CreateMappedReader()
        => new(CreateConnections(),
            new DefaultObjectPoolProvider().Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>()),
            Wells,
            new FeatureStorageMapping("wells", SchemaName: "public", PrimaryKeyColumn: "id", GeometryColumn: "geom", StorageSrid: Fixture.Srid),
            connection: null, connectionEncryptionService: null, readSecurity: new(null, null, null, null));

    private (FeatureQueryBuilder Builder, FeatureDataAccess Store) CreateManagedStore()
    {
        var pools = new DefaultObjectPoolProvider();
        var geometry = new GeometryProcessor();
        var builder = new FeatureQueryBuilder(
            pools.Create(new Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy()), geometry, "public");
        var store = new FeatureDataAccess(new FeatureDataAccessDependencies(
            CreateConnections(),
            geometry,
            Substitute.For<IFeatureCacheManager>(),
            pools.Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>()),
            null,
            NullLogger<FeatureDataAccess>.Instance,
            null,
            null,
            null,
            "public"));
        return (builder, store);
    }

    private IAdoNetDatabaseConnectionProvider CreateConnections()
    {
        var connections = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        connections.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(async call =>
            (DbConnection)await fixture.DataSource.OpenConnectionAsync(call.Arg<CancellationToken>()));
        return connections;
    }
}
