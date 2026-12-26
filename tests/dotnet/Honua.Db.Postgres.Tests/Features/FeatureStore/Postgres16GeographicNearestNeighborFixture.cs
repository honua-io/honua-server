// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;
using Testcontainers.PostgreSql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// Shares one PostgreSQL 16 database between a large geographic layer (40,000 rows near 0,45) and a
// small geographic layer (1,000 rows near 120,45) so tests can prove both the index scan for large
// layers and the cross-layer skip for small layers far from the query point.
public sealed class Postgres16GeographicNearestNeighborFixture : IAsyncLifetime
{
    public const int LargeLayerId = 7;
    public const int SmallFarLayerId = 8;
    public const int Srid = 4326;
    public const double QueryLon = 0.0;
    public const double QueryLat = 45.0;

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder().WithImage("postgis/postgis:16-3.4").Build();

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        DataSource = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { MaxPoolSize = 1 }.ConnectionString);
        await using var command = DataSource.CreateCommand($$"""
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE TABLE public.features (
                objectid bigint PRIMARY KEY, layer_id integer NOT NULL, geometry geometry, attributes jsonb);
            CREATE TABLE public.geo_wells (id bigint PRIMARY KEY, geom geometry(Point, {{Srid}}), name text);
            INSERT INTO public.geo_wells
                SELECT i, ST_SetSRID(ST_MakePoint(((i % 200) - 100) * 0.05, 45.0 + ((i / 200) - 100) * 0.05), {{Srid}}), 'well'
                FROM generate_series(1, 40000) AS i;
            INSERT INTO public.features
                SELECT id, {{LargeLayerId}}, geom, jsonb_build_object('name', name) FROM public.geo_wells;
            INSERT INTO public.features
                SELECT 100000 + i, {{SmallFarLayerId}},
                    ST_SetSRID(ST_MakePoint(120.0 + (i % 32) * 0.01, 45.0 + (i / 32) * 0.01), {{Srid}}),
                    jsonb_build_object('name', 'far')
                FROM generate_series(1, 1000) AS i;
            CREATE INDEX idx_features_layer_id ON public.features (layer_id);
            CREATE INDEX idx_features_geometry ON public.features USING gist (geometry);
            CREATE INDEX idx_features_geography ON public.features USING gist (((public.st_transform(geometry, 4326))::public.geography));
            CREATE INDEX idx_geo_wells_geom ON public.geo_wells USING gist (geom);
            ANALYZE public.features;
            ANALYZE public.geo_wells;
            """);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await _container.DisposeAsync();
    }

    public async Task<T> ReadAsync<T>(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
