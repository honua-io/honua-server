// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Npgsql;
using Testcontainers.PostgreSql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// PostgreSQL 17 and later keep a spatial index for a distance-then-key order, so only 16 can show its loss.
public sealed class Postgres16NearestNeighborFixture : IAsyncLifetime
{
    public const int LayerId = 7;
    public const int Srid = 32631;
    public const double OriginX = 500_000;
    public const double OriginY = 5_000_000;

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
            CREATE TABLE public.wells (id bigint PRIMARY KEY, geom geometry(Point, {{Srid}}), name text);
            INSERT INTO public.wells
                SELECT 100000 - (x * 300 + y), ST_SetSRID(ST_MakePoint({{OriginX}} + x * 10, {{OriginY}} + y * 10), {{Srid}}), 'well'
                FROM generate_series(-150, 149) x, generate_series(-150, 149) y;
            INSERT INTO public.features SELECT id, {{LayerId}}, geom, jsonb_build_object('name', name) FROM public.wells;
            CREATE INDEX idx_features_layer_id ON public.features (layer_id);
            CREATE INDEX idx_features_geometry ON public.features USING gist (geometry);
            CREATE INDEX idx_wells_geom ON public.wells USING gist (geom);
            ANALYZE public.features;
            ANALYZE public.wells;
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
