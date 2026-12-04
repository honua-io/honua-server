// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class FeatureQueryBuilderGeographyIndexPlanTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int WebMercator = 3857;
    private string _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(FeatureQueryBuilderGeographyIndexPlanTests));
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.features (
                objectid bigserial PRIMARY KEY,
                layer_id integer NOT NULL,
                geometry geometry);
            CREATE INDEX idx_features_geometry ON {_schema}.features USING gist (geometry);
            CREATE INDEX idx_features_geography ON {_schema}.features
                USING gist ((ST_Transform(geometry, 4326)::geography));
            INSERT INTO {_schema}.features (layer_id, geometry)
                SELECT 1, ST_Transform(ST_SetSRID(ST_MakePoint(lon, lat), 4326), {WebMercator})
                FROM generate_series(-180, 179) lon, generate_series(-80, 80) lat;
            ANALYZE {_schema}.features;
            """);
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    [IntegrationTest]
    public async Task WithinDistance_ProjectedManagedLayer_UsesTheGeographyIndex()
    {
        var plan = await ExplainWithinDistanceAsync(new Point(1113194.9, 1118889.97), meters: 2_000_000);

        plan.Should().Contain("idx_features_geography",
            "the geodesic operand ST_Transform(geometry, 4326)::geography is this index's expression");
    }

    private async Task<string> ExplainWithinDistanceAsync(Point filter, double meters)
    {
        var pool = new DefaultObjectPoolProvider().Create(new Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy());
        var builder = new FeatureQueryBuilder(pool, new GeometryProcessor(), _schema);
        var query = builder.BuildObjectIdsQuery(1, new FeatureQuery
        {
            SpatialReferenceSrid = WebMercator,
            SpatialFilter = SpatialFilter.CreateDistanceFilter(
                new WKBWriter().Write(filter),
                distance: meters,
                unit: DistanceUnit.Meters,
                withinDistance: true,
                srid: WebMercator)
        });

        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN (FORMAT JSON) " + query.Sql;
        command.Parameters.AddWithValue(1);
        foreach (var parameter in query.WhereParameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        return (string)(await command.ExecuteScalarAsync())!;
    }
}
