// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Fixture = Honua.Db.Postgres.Tests.Features.FeatureStore.Postgres16GeographicNearestNeighborFixture;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed class GeographicNearestNeighborIndexTests(Fixture fixture) : IClassFixture<Fixture>
{
    private static readonly MetadataV2Object GeoWells = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Name = "geo_wells" },
        SchemaFields =
        [
            new() { Name = "id", Type = MetadataV2FieldType.BigInteger },
            new() { Name = "name", Type = MetadataV2FieldType.String }
        ]
    };

    [IntegrationTest]
    public async Task ManagedLargeGeographicLayer_OnPostgres16_UsesGeographyIndexAndMatchesExactSpheroidOrder()
    {
        (await fixture.ReadAsync<string>("SHOW server_version_num")).Should().StartWith("16");
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = Fixture.Srid,
            Limit = 25,
            SpatialFilter = NearestToQueryPoint(count: 25)
        };
        var expected = await fixture.ReadAsync<long[]>($"""
            SELECT array_agg(objectid) FROM (
                SELECT objectid FROM public.features WHERE layer_id = {Fixture.LargeLayerId}
                ORDER BY ST_Distance((ST_Transform(geometry, 4326))::geography,
                    ST_SetSRID(ST_MakePoint({Fixture.QueryLon}, {Fixture.QueryLat}), 4326)::geography), objectid
                LIMIT 25) exact_rows
            """);

        var (builder, store) = NearestNeighborTestHarness.CreateManagedStore(fixture.DataSource);
        var before = await CountIndexScansAsync("idx_features_geography");
        var actual = await store.ExecuteSelectObjectIdsQueryAsync(
            builder.BuildObjectIdsQuery(Fixture.LargeLayerId, query), query, Fixture.LargeLayerId, CancellationToken.None);
        var after = await CountIndexScansAsync("idx_features_geography");

        after.Should().BeGreaterThan(before);
        actual.Should().Equal(expected);
    }

    [IntegrationTest]
    public async Task ManagedSmallFarGeographicLayer_OnPostgres16_SkipsSharedGeographyIndex()
    {
        (await fixture.ReadAsync<string>("SHOW server_version_num")).Should().StartWith("16");
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = Fixture.Srid,
            Limit = 10,
            SpatialFilter = NearestToQueryPoint(count: 10)
        };
        var expected = await fixture.ReadAsync<long[]>($"""
            SELECT array_agg(objectid) FROM (
                SELECT objectid FROM public.features WHERE layer_id = {Fixture.SmallFarLayerId}
                ORDER BY ST_Distance((ST_Transform(geometry, 4326))::geography,
                    ST_SetSRID(ST_MakePoint({Fixture.QueryLon}, {Fixture.QueryLat}), 4326)::geography), objectid
                LIMIT 10) exact_rows
            """);

        var (builder, store) = NearestNeighborTestHarness.CreateManagedStore(fixture.DataSource);
        var before = await CountIndexScansAsync("idx_features_geography");
        var actual = await store.ExecuteSelectObjectIdsQueryAsync(
            builder.BuildObjectIdsQuery(Fixture.SmallFarLayerId, query), query, Fixture.SmallFarLayerId, CancellationToken.None);
        var after = await CountIndexScansAsync("idx_features_geography");

        after.Should().Be(before);
        actual.Should().Equal(expected);
    }

    [IntegrationTest]
    public async Task MappedGeographicLayerWithGeometryIndex_OnPostgres16_UsesIndexAndMatchesExactSpheroidOrder()
    {
        (await fixture.ReadAsync<string>("SHOW server_version_num")).Should().StartWith("16");
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = Fixture.Srid,
            Limit = 25,
            SpatialFilter = NearestToQueryPoint(count: 25)
        };
        var expected = await fixture.ReadAsync<long[]>($"""
            SELECT array_agg(id) FROM (
                SELECT id FROM public.geo_wells
                ORDER BY ST_Distance(geom::geography,
                    ST_SetSRID(ST_MakePoint({Fixture.QueryLon}, {Fixture.QueryLat}), 4326)::geography), id
                LIMIT 25) exact_rows
            """);

        var before = await CountIndexScansAsync("idx_geo_wells_geom");
        var target = new NearestNeighborTestHarness.MappedReaderTarget
        {
            Resource = GeoWells,
            Table = "geo_wells",
            Srid = Fixture.Srid
        };
        var actual = await NearestNeighborTestHarness.CreateMappedReader(fixture.DataSource, target)
            .QueryObjectIdsAsync(Fixture.LargeLayerId, query);
        var after = await CountIndexScansAsync("idx_geo_wells_geom");

        after.Should().BeGreaterThan(before);
        actual.Should().Equal(expected);
    }

    private static SpatialFilter NearestToQueryPoint(int count)
        => SpatialFilter.CreateKnnFilter(
            new WKBWriter().Write(new Point(Fixture.QueryLon, Fixture.QueryLat)), count: count, srid: Fixture.Srid);

    private async Task<long> CountIndexScansAsync(string index)
    {
        await fixture.ReadAsync<object>("SELECT pg_stat_force_next_flush()");
        return await fixture.ReadAsync<long>($"SELECT idx_scan FROM pg_stat_user_indexes WHERE indexrelname = '{index}'");
    }
}
